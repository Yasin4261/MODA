using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Payments;
using Npgsql;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
const string localPaymentsAdminKey = "local-payments-admin-gateway-key-please-rotate-0001";
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDataSource = NpgsqlDataSource.Create(connectionString);
    await PaymentsMigrations.Apply(migrationDataSource);
    return;
}

ModaTelemetry.Configure(builder, "moda-payments");

var serviceKey = ServiceSecrets.RequireWithDevelopmentDefault("ServiceKey", builder.Configuration["ServiceKey"],
    "local-payments-service-key", isDevelopment);
var paymentsAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("PaymentsAdminKey",
    builder.Configuration["PaymentsAdminKey"], localPaymentsAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var webhookSecret = builder.Configuration["PaymentWebhookSecret"]
    ?? throw new InvalidOperationException("PaymentWebhookSecret is required.");
webhookSecret = ServiceSecrets.Require("PaymentWebhookSecret", webhookSecret, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var checkoutUrl = builder.Configuration["CheckoutUrl"] ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutKey = ServiceSecrets.Require("CheckoutKey", builder.Configuration["CheckoutKey"], isDevelopment);
var fulfillmentKey = ServiceSecrets.Require("FulfillmentKey", builder.Configuration["FulfillmentKey"], isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment,
    ("StoreDatabasePassword", databasePassword), ("ServiceKey", serviceKey),
    ("PaymentsAdminKey", paymentsAdminKey),
    ("PaymentWebhookSecret", webhookSecret), ("CheckoutKey", checkoutKey), ("FulfillmentKey", fulfillmentKey));
var simulatorEnabled = builder.Configuration.GetValue("PaymentSimulatorEnabled", false);
if (simulatorEnabled && !isDevelopment)
    throw new InvalidOperationException("The local payment simulator may only be enabled in Development.");

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PaymentsStore>();
builder.Services.AddSingleton<AdminPaymentOrderTimelineApplication>();
builder.Services.AddSingleton<PaymentExceptionStore>();
builder.Services.AddSingleton<AdminPaymentExceptionsApplication>();
builder.Services.AddSingleton<IAdminAuditSearchPort>(serviceProvider => new AdminAuditSearchApplication(
    serviceProvider.GetRequiredService<NpgsqlDataSource>(), paymentsAdminKey));
builder.Services.AddSettlementSimulation(builder.Configuration);
builder.Services.AddHttpClient<ICheckoutPaymentsClient, CheckoutPaymentsClient>(client =>
{
    client.BaseAddress = new Uri(checkoutUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutKey);
});
builder.Services.AddSingleton(serviceProvider => new PaymentsApplication(
    serviceProvider.GetRequiredService<PaymentsStore>(),
    serviceProvider.GetRequiredService<ICheckoutPaymentsClient>(), webhookSecret));
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");

var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await PaymentsMigrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "payments_schema_versions");
var serviceKeyBytes = Encoding.UTF8.GetBytes(serviceKey);
var paymentsAdminKeyBytesForAuth = Encoding.UTF8.GetBytes(paymentsAdminKey);
app.Use(async (context, next) =>
{
    if ((context.Request.Path == "/health" || context.Request.Path == "/ready") &&
        HttpMethods.IsGet(context.Request.Method))
    {
        await next();
        return;
    }

    if (context.Request.Path.StartsWithSegments("/internal/v1/admin"))
    {
        var suppliedAdminKey = Encoding.UTF8.GetBytes(
            context.Request.Headers["X-Moda-Payments-Admin-Key"].ToString());
        if (paymentsAdminKeyBytesForAuth.Length != suppliedAdminKey.Length ||
            !CryptographicOperations.FixedTimeEquals(paymentsAdminKeyBytesForAuth, suppliedAdminKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }

    var provided = Encoding.UTF8.GetBytes(context.Request.Headers["X-Service-Key"].ToString());
    if (serviceKeyBytes.Length != provided.Length || !CryptographicOperations.FixedTimeEquals(serviceKeyBytes, provided))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Moda-Request"] != "1")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    try { await next(); }
    catch (PaymentsFailure failure)
    {
        context.Response.Clear();
        await PaymentsProblem.From(failure).ExecuteAsync(context);
    }
    catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
    {
        context.Response.Clear();
        await PaymentsProblem.From(new PaymentsFailure(409, "payment_attempt_in_progress",
            "The order already has an active or captured payment attempt.")).ExecuteAsync(context);
    }
    catch (Exception exception) when (exception is HttpRequestException or TimeoutException ||
        exception is TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogWarning("Payments dependency request failed ({ExceptionType}).", exception.GetType().Name);
        context.Response.Clear();
        await PaymentsProblem.From(new PaymentsFailure(503, "dependency_unavailable",
            "Payments is temporarily unavailable. Please retry the same event.")).ExecuteAsync(context);
    }
});

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
app.MapSettlementSimulationEndpoints();
app.MapPaymentExceptionEndpoints();
app.MapAdminOrderTimelineEndpoints();
app.MapAdminAuditSearchEndpoints();
contractRoutes.MapPost("/internal/v1/attempts", async (CreatePaymentAttemptRequest input, HttpContext context,
    PaymentsApplication payments, CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    var created = await payments.CreateAttemptAsync(input,
        context.Request.Headers["Idempotency-Key"].ToString(), cancellationToken);
    return created.Replayed ? Results.Ok(created.Attempt) : Results.Created($"/internal/v1/attempts/{created.Attempt.AttemptId:D}", created.Attempt);
});
contractRoutes.MapGet("/internal/v1/attempts/{attemptId:guid}", async (Guid attemptId, PaymentsStore store,
    CancellationToken cancellationToken) =>
{
    var attempt = await store.GetAttemptAsync(attemptId, cancellationToken);
    return attempt is null ? Results.NotFound(new { code = "payment_attempt_not_found" }) : Results.Ok(attempt);
});
contractRoutes.MapPost("/internal/v1/events", async (PaymentEventInput input, HttpContext context,
    PaymentsApplication payments, CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    var result = await payments.ReceiveEventAsync(input,
        context.Request.Headers["X-Moda-Payment-Signature"].ToString(), cancellationToken);
    return Results.Ok(result);
});
app.MapPost("/internal/v1/local-simulator/attempts/{attemptId:guid}/capture", async (
    Guid attemptId, LocalCaptureRequest input, PaymentsApplication payments, CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    return Results.Ok(await payments.SimulateCaptureAsync(input.OrderId, attemptId, cancellationToken));
});
app.MapPost("/internal/v1/local-simulator/attempts/{attemptId:guid}/fail", async (
    Guid attemptId, LocalCaptureRequest input, PaymentsApplication payments, CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    return Results.Ok(await payments.SimulateFailureAsync(input.OrderId, attemptId, cancellationToken));
});

static async Task RequireMigrationHistoryAsync(NpgsqlDataSource database, string historyTable)
{
    if (string.IsNullOrWhiteSpace(historyTable) ||
        historyTable.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')))
        throw new ArgumentException("The migration history table name must be a trusted SQL identifier.", nameof(historyTable));

    await using var connection = await database.OpenConnectionAsync();
    await using var existsCommand = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection);
    existsCommand.Parameters.AddWithValue(historyTable);
    if (await existsCommand.ExecuteScalarAsync() is not true)
        throw new InvalidOperationException($"Migration history table '{historyTable}' is missing. Run this service with --migrate before starting it in Staging or Production.");

    var appliedFiles = new HashSet<string>(StringComparer.Ordinal);
    await using (var historyCommand = new NpgsqlCommand($"SELECT file FROM {historyTable}", connection))
    await using (var reader = await historyCommand.ExecuteReaderAsync())
    {
        while (await reader.ReadAsync()) appliedFiles.Add(reader.GetString(0));
    }

    var migrationDirectory = Path.Combine(AppContext.BaseDirectory, "Migrations");
    var expectedFiles = Directory.GetFiles(migrationDirectory, "*.sql")
        .Select(path => Path.GetFileName(path)!)
        .OrderBy(file => file, StringComparer.Ordinal)
        .ToArray();
    if (expectedFiles.Length == 0)
        throw new InvalidOperationException($"No migration files were found in '{migrationDirectory}'.");

    var expectedFileSet = new HashSet<string>(expectedFiles, StringComparer.Ordinal);
    var missingFiles = expectedFiles.Where(file => !appliedFiles.Contains(file)).ToArray();
    var unexpectedFiles = appliedFiles.Where(file => !expectedFileSet.Contains(file))
        .OrderBy(file => file, StringComparer.Ordinal)
        .ToArray();
    if (missingFiles.Length > 0 || unexpectedFiles.Length > 0)
    {
        var differences = new List<string>();
        if (missingFiles.Length > 0)
            differences.Add($"Missing: {string.Join(", ", missingFiles)}");
        if (unexpectedFiles.Length > 0)
            differences.Add($"Unexpected: {string.Join(", ", unexpectedFiles)}");
        var guidance = unexpectedFiles.Length > 0
            ? "Review the database schema and migration history before starting this service in Staging or Production."
            : "Run this service with --migrate before starting it in Staging or Production.";
        throw new InvalidOperationException($"Database migration history does not exactly match the migration files shipped with this service. {string.Join(". ", differences)}. {guidance}");
    }
}

app.Run();

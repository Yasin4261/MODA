using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Fulfillment;
using Npgsql;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDataSource = NpgsqlDataSource.Create(connectionString);
    await FulfillmentMigrations.Apply(migrationDataSource);
    return;
}

ModaTelemetry.Configure(builder, "moda-fulfillment");

var serviceKey = ServiceSecrets.Require("ServiceKey", builder.Configuration["ServiceKey"], isDevelopment);
const string localFulfillmentAdminKey = "local-fulfillment-admin-key-please-rotate-0001";
var fulfillmentAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("FulfillmentAdminKey",
    builder.Configuration["FulfillmentAdminKey"], localFulfillmentAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var fulfillmentAdminKeyBytes = Encoding.UTF8.GetBytes(fulfillmentAdminKey);
var checkoutUrl = builder.Configuration["CheckoutUrl"]
    ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutKey = ServiceSecrets.Require("CheckoutKey", builder.Configuration["CheckoutKey"], isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment,
    ("StoreDatabasePassword", databasePassword), ("ServiceKey", serviceKey),
    ("FulfillmentAdminKey", fulfillmentAdminKey), ("CheckoutKey", checkoutKey));

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IFulfillmentStore, PostgresFulfillmentStore>();
builder.Services.AddSingleton<AdminOrderTimelineApplication>();
builder.Services.AddSingleton<IAdminAuditSearchPort>(serviceProvider => new AdminAuditSearchApplication(
    serviceProvider.GetRequiredService<NpgsqlDataSource>(), fulfillmentAdminKey));
builder.Services.AddHttpClient<ICheckoutOrderReader, HttpCheckoutOrderReader>(client =>
{
    client.BaseAddress = new Uri(checkoutUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutKey);
});
builder.Services.AddSingleton<FulfillmentApplication>();
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");

var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await FulfillmentMigrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "fulfillment_schema_versions");
var serviceKeyBytes = Encoding.UTF8.GetBytes(serviceKey);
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
        var providedAdminKey = Encoding.UTF8.GetBytes(
            context.Request.Headers["X-Moda-Fulfillment-Admin-Key"].ToString());
        if (fulfillmentAdminKeyBytes.Length != providedAdminKey.Length ||
            !CryptographicOperations.FixedTimeEquals(fulfillmentAdminKeyBytes, providedAdminKey))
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
    if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Moda-Request"] != "1" &&
        context.Request.Path != "/internal/v1/admin/return-requests/denied-read" &&
        !context.Request.Path.Value!.EndsWith("/timeline/denied-read", StringComparison.Ordinal))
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
    catch (FulfillmentFailure failure)
    {
        context.Response.Clear();
        await FulfillmentProblem.From(failure).ExecuteAsync(context);
    }
    catch (Exception exception) when (exception is HttpRequestException or TimeoutException ||
        exception is TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
    {
        int? upstreamStatusCode = exception is HttpRequestException { StatusCode: { } statusCode }
            ? (int)statusCode
            : null;
        app.Logger.LogWarning(
            "Fulfillment dependency request failed ({ExceptionType}, upstream HTTP status {UpstreamStatusCode}).",
            exception.GetType().Name, upstreamStatusCode);
        context.Response.Clear();
        await FulfillmentProblem.From(new FulfillmentFailure(503, "dependency_unavailable",
            "Fulfillment is temporarily unavailable. Please retry the same request.",
            app.Environment.IsDevelopment()
                ? upstreamStatusCode is { } status
                    ? $"Checkout returned HTTP {status}."
                    : "Checkout did not return an HTTP response."
                : null)).ExecuteAsync(context);
    }
    catch (PostgresException exception)
    {
        if (exception.SqlState == "23505")
        {
            context.Response.Clear();
            await FulfillmentProblem.From(new FulfillmentFailure(409, "fulfillment_conflict",
                "The fulfillment request conflicts with an existing shipment or request.")).ExecuteAsync(context);
            return;
        }
        app.Logger.LogError("Fulfillment database operation failed with SQL state {SqlState}.", exception.SqlState);
        context.Response.Clear();
        await FulfillmentProblem.From(new FulfillmentFailure(503, "fulfillment_store_unavailable",
            "Fulfillment is temporarily unavailable. Please retry the same request.")).ExecuteAsync(context);
    }
});

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
app.MapAdminAuditSearchEndpoints();

contractRoutes.MapGet("/internal/v1/admin/return-requests", async (
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var validQuery = TryReadAdminReturnQueueQuery(context.Request.Query, out var limit, out var cursor);
    var auditContext = ReadAdminReturnQueueContext(context);
    return Results.Ok(await fulfillment.ReadSyntheticReturnQueueAsync(limit, cursor, validQuery, auditContext,
        cancellationToken));
});

app.MapPost("/internal/v1/admin/return-requests/denied-read", async (
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    await fulfillment.RecordAdminReturnQueueDeniedReadAsync(ReadAdminReturnQueueContext(context), cancellationToken);
    return Results.NoContent();
});

contractRoutes.MapPost("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", async (
    Guid orderId,
    Guid sellerOrderId,
    CreateShipmentInput input,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var sellerId = RequireIdentity(context, "X-Moda-Seller-Id", 128, "seller_session_required");
    var shipment = await fulfillment.CreateShipmentAsync(sellerId, orderId, sellerOrderId,
        context.Request.Headers["Idempotency-Key"].ToString(), input,
        CorrelationId(context), cancellationToken);
    return Results.Ok(shipment);
});

contractRoutes.MapPost("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments/{shipmentId:guid}/delivered", async (
    Guid orderId,
    Guid sellerOrderId,
    Guid shipmentId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var sellerId = RequireIdentity(context, "X-Moda-Seller-Id", 128, "seller_session_required");
    var shipment = await fulfillment.MarkDeliveredAsync(sellerId, orderId, sellerOrderId, shipmentId,
        CorrelationId(context), cancellationToken);
    return Results.Ok(shipment);
});

contractRoutes.MapGet("/api/v1/orders/{orderId:guid}/shipments", async (
    Guid orderId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireIdentity(context, "X-Moda-Customer-Id", 450, "customer_session_required");
    return Results.Ok(await fulfillment.GetCustomerShipmentsAsync(customerId, orderId,
        CorrelationId(context), cancellationToken));
});

contractRoutes.MapGet("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", async (
    Guid orderId,
    Guid sellerOrderId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var sellerId = RequireIdentity(context, "X-Moda-Seller-Id", 128, "seller_session_required");
    return Results.Ok(await fulfillment.GetSellerShipmentsAsync(sellerId, orderId, sellerOrderId,
        CorrelationId(context), cancellationToken));
});

contractRoutes.MapGet("/internal/v1/orders/{orderId:guid}/return-review", async (
    Guid orderId,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var required = await fulfillment.HasReturnRequestAsync(orderId, cancellationToken);
    return Results.Ok(new { orderId, returnReviewRequired = required });
});

contractRoutes.MapGet("/internal/v1/admin/orders/{orderId:guid}/timeline", async (
    Guid orderId,
    HttpContext context,
    AdminOrderTimelineApplication timeline,
    CancellationToken cancellationToken) =>
{
    var result = await timeline.ReadAsync(orderId, ReadAdminTimelineContext(context), cancellationToken);
    return result is null ? Results.NotFound() : Results.Ok(result);
});

app.MapPost("/internal/v1/admin/orders/{orderId:guid}/timeline/denied-read", async (
    Guid orderId,
    HttpContext context,
    AdminOrderTimelineApplication timeline,
    CancellationToken cancellationToken) =>
{
    var request = ReadAdminTimelineContext(context);
    if (string.IsNullOrWhiteSpace(request.ActorId))
        throw new FulfillmentFailure(StatusCodes.Status401Unauthorized, "admin_session_required",
            "A verified actor is required to audit a denied order timeline read.");
    if (request.Capability != AdminOrderTimelineApplication.Capability)
        throw new FulfillmentFailure(StatusCodes.Status403Forbidden, "order_timeline_read_forbidden",
            "The order timeline capability is required to record this denial.");
    var reasonCode = request.ReasonCode is AdminOrderTimelineApplication.InvalidCaseContext or
        AdminOrderTimelineApplication.InvalidReasonCode or AdminOrderTimelineApplication.MissingRequestMarker or
        AdminOrderTimelineApplication.DeniedRoleOrGrant or AdminOrderTimelineApplication.MissingVerifiedOrderProvenance
        ? request.ReasonCode
        : AdminOrderTimelineApplication.InvalidReasonCode;
    await timeline.RecordDeniedReadAsync(orderId, request, reasonCode, cancellationToken);
    return Results.NoContent();
});

contractRoutes.MapPost("/api/v1/orders/{orderId:guid}/returns", async (
    Guid orderId,
    CreateReturnInput input,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireIdentity(context, "X-Moda-Customer-Id", 450, "customer_session_required");
    var result = await fulfillment.RequestReturnAsync(customerId, orderId,
        context.Request.Headers["Idempotency-Key"].ToString(), input,
        CorrelationId(context), cancellationToken);
    return Results.Created($"/api/v1/orders/{orderId:D}/returns/{result.ReturnRequestId:D}", result);
});

contractRoutes.MapGet("/api/v1/orders/{orderId:guid}/returns", async (
    Guid orderId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireIdentity(context, "X-Moda-Customer-Id", 450, "customer_session_required");
    return Results.Ok(await fulfillment.GetCustomerReturnRequestsAsync(customerId, orderId,
        CorrelationId(context), cancellationToken));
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

static AdminOrderTimelineRequestContext ReadAdminTimelineContext(HttpContext context) => new(
    context.Request.Headers["X-Moda-Request"] == "1",
    context.Request.Headers["X-Moda-Admin-Id"].ToString(),
    context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(),
    context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
    context.Request.Headers["X-Moda-Case-Reference"].ToString(),
    context.Request.Headers["X-Moda-Reason-Code"].ToString(),
    context.Request.Headers["X-Correlation-ID"].ToString(),
    context.Request.Headers["X-Moda-Checkout-Verified-Synthetic"] == "true");

static bool TryReadAdminReturnQueueQuery(IQueryCollection query, out int limit, out string? cursor)
{
    limit = FulfillmentApplication.DefaultAdminReturnQueueLimit;
    cursor = null;
    if (query.Keys.Any(key => key is not ("limit" or "cursor"))) return false;

    if (query.TryGetValue("limit", out var limitValues))
    {
        if (limitValues.Count != 1 || !int.TryParse(limitValues[0], NumberStyles.None,
                CultureInfo.InvariantCulture, out limit))
            return false;
    }

    if (query.TryGetValue("cursor", out var cursorValues))
    {
        if (cursorValues.Count != 1 || cursorValues[0] is not { Length: <= 512 }) return false;
        cursor = cursorValues[0];
    }

    return true;
}

static AdminReturnQueueRequestContext ReadAdminReturnQueueContext(HttpContext context) => new(
    context.Request.Headers["X-Moda-Request"] == "1",
    context.Request.Headers["X-Moda-Admin-Id"].ToString(),
    context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(),
    context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
    context.Request.Headers["X-Moda-Case-Reference"].ToString(),
    context.Request.Headers["X-Moda-Reason-Code"].ToString(),
    CorrelationId(context));

static string RequireIdentity(HttpContext context, string header, int maxLength, string failureCode)
{
    var value = context.Request.Headers[header].ToString();
    if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl))
        throw new FulfillmentFailure(StatusCodes.Status401Unauthorized, failureCode,
            "A validated marketplace session is required.");
    return value;
}

static string CorrelationId(HttpContext context)
{
    var value = context.Request.Headers["X-Correlation-ID"].ToString();
    return value.Length is > 0 and <= 128 && !value.Any(char.IsControl) ? value : Guid.NewGuid().ToString("N");
}

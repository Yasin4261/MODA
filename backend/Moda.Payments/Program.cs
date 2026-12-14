using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Payments;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
const string localPaymentsAdminKey = "local-payments-admin-gateway-key-please-rotate-0001";
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("ServiceKey must be set outside Development.");
    serviceKey = "local-payments-service-key";
}
var paymentsAdminKey = builder.Configuration["PaymentsAdminKey"];
if (string.IsNullOrWhiteSpace(paymentsAdminKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("PaymentsAdminKey must be set outside Development.");
    paymentsAdminKey = localPaymentsAdminKey;
}
if (!builder.Environment.IsDevelopment() && string.Equals(paymentsAdminKey, localPaymentsAdminKey, StringComparison.Ordinal))
    throw new InvalidOperationException("The local PaymentsAdminKey cannot be used outside Development.");
var serviceKeyBytesForAdminCheck = Encoding.UTF8.GetBytes(serviceKey);
var paymentsAdminKeyBytes = Encoding.UTF8.GetBytes(paymentsAdminKey);
if (paymentsAdminKeyBytes.Length < 32)
    throw new InvalidOperationException("PaymentsAdminKey must contain at least 32 UTF-8 bytes.");
if (serviceKeyBytesForAdminCheck.Length == paymentsAdminKeyBytes.Length &&
    CryptographicOperations.FixedTimeEquals(serviceKeyBytesForAdminCheck, paymentsAdminKeyBytes))
    throw new InvalidOperationException("PaymentsAdminKey must differ from ServiceKey.");
var webhookSecret = builder.Configuration["PaymentWebhookSecret"]
    ?? throw new InvalidOperationException("PaymentWebhookSecret is required.");
if (Encoding.UTF8.GetByteCount(webhookSecret) < 32)
    throw new InvalidOperationException("PaymentWebhookSecret must contain at least 32 UTF-8 bytes.");
var checkoutUrl = builder.Configuration["CheckoutUrl"] ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutKey = builder.Configuration["CheckoutKey"] ?? throw new InvalidOperationException("CheckoutKey is required.");
var simulatorEnabled = builder.Configuration.GetValue("PaymentSimulatorEnabled", false);
if (simulatorEnabled && !builder.Environment.IsDevelopment())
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
builder.Services.AddHealthChecks();

var app = builder.Build();
await PaymentsMigrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
var serviceKeyBytes = Encoding.UTF8.GetBytes(serviceKey);
var paymentsAdminKeyBytesForAuth = Encoding.UTF8.GetBytes(paymentsAdminKey);
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health" && HttpMethods.IsGet(context.Request.Method))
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

app.MapHealthChecks("/health");
app.MapSettlementSimulationEndpoints();
app.MapPaymentExceptionEndpoints();
app.MapAdminOrderTimelineEndpoints();
app.MapAdminAuditSearchEndpoints();
app.MapPost("/internal/v1/attempts", async (CreatePaymentAttemptRequest input, HttpContext context,
    PaymentsApplication payments, CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    var created = await payments.CreateAttemptAsync(input,
        context.Request.Headers["Idempotency-Key"].ToString(), cancellationToken);
    return created.Replayed ? Results.Ok(created.Attempt) : Results.Created($"/internal/v1/attempts/{created.Attempt.AttemptId:D}", created.Attempt);
});
app.MapGet("/internal/v1/attempts/{attemptId:guid}", async (Guid attemptId, PaymentsStore store,
    CancellationToken cancellationToken) =>
{
    var attempt = await store.GetAttemptAsync(attemptId, cancellationToken);
    return attempt is null ? Results.NotFound(new { code = "payment_attempt_not_found" }) : Results.Ok(attempt);
});
app.MapPost("/internal/v1/events", async (PaymentEventInput input, HttpContext context,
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

app.Run();

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Payments;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("ServiceKey must be set outside Development.");
    serviceKey = "local-payments-service-key";
}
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
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health" && HttpMethods.IsGet(context.Request.Method))
    {
        await next();
        return;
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

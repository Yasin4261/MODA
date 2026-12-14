using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Fulfillment;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"]
    ?? throw new InvalidOperationException("ServiceKey is required.");
var checkoutUrl = builder.Configuration["CheckoutUrl"]
    ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutKey = builder.Configuration["CheckoutKey"]
    ?? throw new InvalidOperationException("CheckoutKey is required.");

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IFulfillmentStore, PostgresFulfillmentStore>();
builder.Services.AddHttpClient<ICheckoutOrderReader, HttpCheckoutOrderReader>(client =>
{
    client.BaseAddress = new Uri(checkoutUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutKey);
});
builder.Services.AddSingleton<FulfillmentApplication>();
builder.Services.AddHealthChecks();

var app = builder.Build();
await FulfillmentMigrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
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

app.MapHealthChecks("/health");

app.MapPost("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", async (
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

app.MapPost("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments/{shipmentId:guid}/delivered", async (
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

app.MapGet("/api/v1/orders/{orderId:guid}/shipments", async (
    Guid orderId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireIdentity(context, "X-Moda-Customer-Id", 450, "customer_session_required");
    return Results.Ok(await fulfillment.GetCustomerShipmentsAsync(customerId, orderId,
        CorrelationId(context), cancellationToken));
});

app.MapGet("/api/v1/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", async (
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

app.MapGet("/internal/v1/orders/{orderId:guid}/return-review", async (
    Guid orderId,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var required = await fulfillment.HasReturnRequestAsync(orderId, cancellationToken);
    return Results.Ok(new { orderId, returnReviewRequired = required });
});

app.MapPost("/api/v1/orders/{orderId:guid}/returns", async (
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

app.MapGet("/api/v1/orders/{orderId:guid}/returns", async (
    Guid orderId,
    HttpContext context,
    FulfillmentApplication fulfillment,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireIdentity(context, "X-Moda-Customer-Id", 450, "customer_session_required");
    return Results.Ok(await fulfillment.GetCustomerReturnRequestsAsync(customerId, orderId,
        CorrelationId(context), cancellationToken));
});

app.Run();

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

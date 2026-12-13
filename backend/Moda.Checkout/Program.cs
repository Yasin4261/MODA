using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Moda.Checkout;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey))
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("ServiceKey must be set outside Development.");
    serviceKey = "local-checkout-service-key";
}
var inventoryUrl = builder.Configuration["InventoryUrl"] ?? throw new InvalidOperationException("InventoryUrl is required.");
var inventoryKey = builder.Configuration["InventoryKey"] ?? throw new InvalidOperationException("InventoryKey is required.");
var catalogUrl = builder.Configuration["CatalogUrl"] ?? throw new InvalidOperationException("CatalogUrl is required.");
var identityUrl = builder.Configuration["IdentityUrl"] ?? throw new InvalidOperationException("IdentityUrl is required.");
var identityKey = builder.Configuration["IdentityKey"] ?? throw new InvalidOperationException("IdentityKey is required.");
var options = CheckoutOptions.From(builder.Configuration);

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<PostgresCheckoutStore>();
builder.Services.AddSingleton<CheckoutApplication>();
builder.Services.AddHttpClient<IInventoryClient, InventoryClient>(client =>
{
    client.BaseAddress = new Uri(inventoryUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", inventoryKey);
});
builder.Services.AddHttpClient<ICatalogClient, CatalogClient>(client =>
{
    client.BaseAddress = new Uri(catalogUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", serviceKey);
});
builder.Services.AddHttpClient<IActiveSellerDirectory, IdentitySellerDirectory>(client =>
{
    client.BaseAddress = new Uri(identityUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", identityKey);
});
builder.Services.AddHealthChecks();
builder.Services.AddHostedService<ReservationWorker>();

var app = builder.Build();
await CheckoutMigrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());

app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health" && HttpMethods.IsGet(context.Request.Method))
    {
        await next();
        return;
    }

    if (!HasServiceKey(context.Request.Headers["X-Service-Key"].ToString(), serviceKey))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
        context.Request.Headers["X-Moda-Request"] != "1")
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
    catch (CheckoutFailure failure)
    {
        context.Response.Clear();
        await CheckoutProblem.From(failure).ExecuteAsync(context);
    }
    catch (Exception exception) when (exception is HttpRequestException or TimeoutException ||
        exception is TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogWarning("Checkout dependency request failed ({ExceptionType}).", exception.GetType().Name);
        context.Response.Clear();
        await CheckoutProblem.From(new CheckoutFailure(503, "dependency_unavailable",
            "Checkout is temporarily unavailable. Please try again.")).ExecuteAsync(context);
    }
});

app.MapHealthChecks("/health");

app.MapGet("/api/v1/cart", async (
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.GetCartAsync(customerId, lang, cancellationToken));
});

app.MapPut("/api/v1/cart/items/{offerId:guid}", async (
    Guid offerId,
    QuantityInput input,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.SetCartItemAsync(customerId, offerId, input.Quantity, lang, cancellationToken));
});

app.MapDelete("/api/v1/cart/items/{offerId:guid}", async (
    Guid offerId,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.RemoveCartItemAsync(customerId, offerId, lang, cancellationToken));
});

app.MapPost("/api/v1/checkout/quote", async (
    QuoteRequest input,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.CreateQuoteAsync(customerId, input.CartVersion, lang, cancellationToken));
});

app.MapPost("/api/v1/orders", async (
    JsonElement input,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    var quoteId = ReadQuoteId(input);
    var result = await checkout.PlaceOrderAsync(customerId,
        context.Request.Headers["Idempotency-Key"].ToString(), quoteId, cancellationToken);
    return Results.Json(result.Order, statusCode: result.Replayed ? StatusCodes.Status200OK : StatusCodes.Status202Accepted);
});

app.MapGet("/api/v1/orders/{orderId:guid}", async (
    Guid orderId,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    var order = await checkout.GetOrderAsync(customerId, orderId, cancellationToken);
    return order is null ? Results.NotFound() : Results.Ok(order);
});

app.Run();

static string RequireCustomer(HttpContext context)
{
    var customerId = context.Request.Headers["X-Moda-Customer-Id"].ToString();
    if (string.IsNullOrWhiteSpace(customerId) || customerId.Length > 450 || customerId.Any(char.IsControl))
        throw new CheckoutFailure(StatusCodes.Status401Unauthorized, "customer_session_required",
            "A validated customer session is required.");
    return customerId;
}

static Guid ReadQuoteId(JsonElement body)
{
    if (body.ValueKind != JsonValueKind.Object)
        throw new CheckoutFailure(StatusCodes.Status400BadRequest, "invalid_order_request", "Order requests must contain only a quoteId.");
    var properties = body.EnumerateObject().ToArray();
    if (properties.Length != 1 || properties[0].Name != "quoteId" ||
        properties[0].Value.ValueKind != JsonValueKind.String ||
        !Guid.TryParse(properties[0].Value.GetString(), out var quoteId) || quoteId == Guid.Empty)
        throw new CheckoutFailure(StatusCodes.Status400BadRequest, "invalid_order_request", "Order requests must contain only a valid quoteId.");
    return quoteId;
}

static bool HasServiceKey(string provided, string configured)
{
    var expectedBytes = Encoding.UTF8.GetBytes(configured);
    var providedBytes = Encoding.UTF8.GetBytes(provided);
    return expectedBytes.Length == providedBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
}

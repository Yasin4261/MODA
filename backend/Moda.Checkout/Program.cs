using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Moda.Checkout;
using Npgsql;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
const string localCheckoutAdminKey = "local-checkout-admin-gateway-key-please-rotate-0001";
const string localCheckoutServiceKey = "local-checkout-service-key";
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDataSource = NpgsqlDataSource.Create(connectionString);
    await CheckoutMigrations.Apply(migrationDataSource);
    return;
}

ModaTelemetry.Configure(builder, "moda-checkout", includeCheckoutWorker: true);

var serviceKey = ServiceSecrets.RequireWithDevelopmentDefault("ServiceKey", builder.Configuration["ServiceKey"],
    localCheckoutServiceKey, isDevelopment);
var checkoutAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("CheckoutAdminKey",
    builder.Configuration["CheckoutAdminKey"], localCheckoutAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var checkoutAdminKeyBytes = Encoding.UTF8.GetBytes(checkoutAdminKey);
var serviceKeyBytesForAdminCheck = Encoding.UTF8.GetBytes(serviceKey);
if (serviceKeyBytesForAdminCheck.Length == checkoutAdminKeyBytes.Length &&
    CryptographicOperations.FixedTimeEquals(serviceKeyBytesForAdminCheck, checkoutAdminKeyBytes))
    throw new InvalidOperationException("CheckoutAdminKey must differ from ServiceKey.");
var inventoryUrl = builder.Configuration["InventoryUrl"] ?? throw new InvalidOperationException("InventoryUrl is required.");
var inventoryKey = ServiceSecrets.Require("InventoryKey", builder.Configuration["InventoryKey"], isDevelopment);
var catalogUrl = builder.Configuration["CatalogUrl"] ?? throw new InvalidOperationException("CatalogUrl is required.");
var identityUrl = builder.Configuration["IdentityUrl"] ?? throw new InvalidOperationException("IdentityUrl is required.");
var identityKey = ServiceSecrets.Require("IdentityKey", builder.Configuration["IdentityKey"], isDevelopment);
var paymentsUrl = builder.Configuration["PaymentsUrl"] ?? throw new InvalidOperationException("PaymentsUrl is required.");
var paymentsKey = ServiceSecrets.Require("PaymentsKey", builder.Configuration["PaymentsKey"], isDevelopment);
var promotionsUrl = builder.Configuration["PromotionsUrl"] ?? throw new InvalidOperationException("PromotionsUrl is required.");
var promotionsKey = ServiceSecrets.Require("PromotionsKey", builder.Configuration["PromotionsKey"], isDevelopment);
const string localCheckoutPromotionsKey = "local-checkout-promotions-read-key-please-rotate-0001";
var checkoutPromotionsKey = ServiceSecrets.RequireWithDevelopmentDefault("CheckoutPromotionsKey",
    builder.Configuration["CheckoutPromotionsKey"], localCheckoutPromotionsKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var checkoutPromotionsKeyBytes = Encoding.UTF8.GetBytes(checkoutPromotionsKey);
ServiceSecrets.RequireDistinct(isDevelopment,
    ("StoreDatabasePassword", databasePassword),
    ("ServiceKey", serviceKey), ("CheckoutAdminKey", checkoutAdminKey),
    ("InventoryKey", inventoryKey), ("IdentityKey", identityKey), ("PaymentsKey", paymentsKey),
    ("PromotionsKey", promotionsKey), ("CheckoutPromotionsKey", checkoutPromotionsKey));
var simulatorEnabled = builder.Configuration.GetValue("PaymentSimulatorEnabled", false);
if (simulatorEnabled && !isDevelopment)
    throw new InvalidOperationException("The local payment simulator may only be enabled in Development.");
var options = CheckoutOptions.From(builder.Configuration);
if (options.SyntheticShippingEnabled && !isDevelopment)
    throw new InvalidOperationException("Synthetic delivery fees may only be enabled in Development.");

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<PostgresCheckoutStore>();
builder.Services.AddSingleton<CheckoutApplication>();
builder.Services.AddSingleton<CheckoutAdminOrderTimelineApplication>();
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
builder.Services.AddHttpClient<ICustomerAddressDirectory, IdentityCustomerAddressDirectory>(client =>
{
    client.BaseAddress = new Uri(identityUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", identityKey);
});
builder.Services.AddHttpClient<IPaymentsClient, PaymentsClient>(client =>
{
    client.BaseAddress = new Uri(paymentsUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", paymentsKey);
});
builder.Services.AddHttpClient<ICampaignAttributionValidator, CampaignAttributionValidator>(client =>
{
    client.BaseAddress = new Uri(promotionsUrl);
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.Add("X-Service-Key", promotionsKey);
});
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
builder.Services.AddHostedService<ReservationWorker>();

var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await CheckoutMigrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "checkout_schema_versions");
var checkoutAdminKeyBytesForAuth = Encoding.UTF8.GetBytes(checkoutAdminKey);

app.Use(async (context, next) =>
{
    if ((context.Request.Path == "/health" || context.Request.Path == "/ready") &&
        HttpMethods.IsGet(context.Request.Method))
    {
        await next();
        return;
    }

    if (context.Request.Path.StartsWithSegments("/internal/v1/admin/orders"))
    {
        var providedAdminKey = Encoding.UTF8.GetBytes(context.Request.Headers["X-Moda-Checkout-Admin-Key"].ToString());
        if (checkoutAdminKeyBytesForAuth.Length != providedAdminKey.Length ||
            !CryptographicOperations.FixedTimeEquals(checkoutAdminKeyBytesForAuth, providedAdminKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }

    if (context.Request.Path == "/internal/v1/campaign-conversions")
    {
        var providedPromotionsKey = Encoding.UTF8.GetBytes(context.Request.Headers["X-Moda-Checkout-Promotions-Key"].ToString());
        if (checkoutPromotionsKeyBytes.Length != providedPromotionsKey.Length ||
            !CryptographicOperations.FixedTimeEquals(checkoutPromotionsKeyBytes, providedPromotionsKey))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }
    else if (!HasServiceKey(context.Request.Headers["X-Service-Key"].ToString(), serviceKey))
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

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");

contractRoutes.MapGet("/api/v1/cart", async (
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.GetCartAsync(customerId, lang, cancellationToken));
});

contractRoutes.MapPut("/api/v1/cart/items/{offerId:guid}", async (
    Guid offerId,
    QuantityInput input,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.SetCartItemAsync(customerId, offerId, input.Quantity,
        input.CampaignCode, lang, cancellationToken));
});

contractRoutes.MapDelete("/api/v1/cart/items/{offerId:guid}", async (
    Guid offerId,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.RemoveCartItemAsync(customerId, offerId, lang, cancellationToken));
});

contractRoutes.MapPost("/api/v1/checkout/quote", async (
    QuoteRequest input,
    string? lang,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.CreateQuoteAsync(customerId, input.CartVersion, input.AddressId,
        context.Request.Headers["Idempotency-Key"].ToString(), lang, cancellationToken));
});

contractRoutes.MapPost("/api/v1/orders", async (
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

contractRoutes.MapGet("/api/v1/orders/{orderId:guid}", async (
    Guid orderId,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var customerId = RequireCustomer(context);
    var order = await checkout.GetOrderAsync(customerId, orderId, cancellationToken);
    return order is null ? Results.NotFound() : Results.Ok(order);
});

contractRoutes.MapGet("/internal/v1/review-eligibility/{orderItemId:guid}", async (
    Guid orderItemId, HttpContext context, CheckoutApplication checkout, CancellationToken ct) =>
{
    var variant = await checkout.ReviewVariantAsync(RequireCustomer(context), orderItemId, ct);
    return variant is null ? Results.NotFound() : Results.Ok(new { variantId = variant });
});
contractRoutes.MapGet("/api/v1/seller/orders", async (
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    var sellerId = RequireSeller(context);
    return Results.Ok(new { items = await checkout.GetSellerOrdersAsync(sellerId, cancellationToken) });
});

contractRoutes.MapPost("/api/v1/orders/{orderId:guid}/payment-attempts", async (
    Guid orderId,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.Problem(statusCode: StatusCodes.Status404NotFound,
        title: "Local payment simulation is unavailable.",
        extensions: new Dictionary<string, object?> { ["code"] = "payment_simulator_unavailable" });
    var customerId = RequireCustomer(context);
    var attempt = await checkout.CreatePaymentAttemptAsync(customerId, orderId,
        context.Request.Headers["Idempotency-Key"].ToString(), cancellationToken);
    return Results.Ok(attempt);
});

app.MapPost("/api/v1/orders/{orderId:guid}/payment-attempts/{attemptId:guid}/simulate", async (
    Guid orderId,
    Guid attemptId,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.SimulatePaymentAsync(customerId, orderId, attemptId, cancellationToken));
});

app.MapPost("/api/v1/orders/{orderId:guid}/payment-attempts/{attemptId:guid}/simulate-failure", async (
    Guid orderId,
    Guid attemptId,
    HttpContext context,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    if (!simulatorEnabled) return Results.NotFound();
    var customerId = RequireCustomer(context);
    return Results.Ok(await checkout.SimulatePaymentFailureAsync(customerId, orderId, attemptId, cancellationToken));
});

contractRoutes.MapPost("/internal/v1/payment-confirmations/{orderId:guid}", async (
    Guid orderId,
    CapturePaymentCommand input,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
    Results.Ok(await checkout.CapturePaymentAsync(orderId, input, cancellationToken)));

contractRoutes.MapPost("/internal/v1/campaign-conversions", async (CampaignConversionQuery input,
    PostgresCheckoutStore store, CancellationToken cancellationToken) =>
{
    if (input.CampaignIds is not { Length: <= 500 } || input.CampaignIds.Any(id => id == Guid.Empty) ||
        input.CampaignIds.Distinct().Count() != input.CampaignIds.Length)
        return Results.BadRequest(new { code = "invalid_campaign_ids" });
    return Results.Ok(new CampaignConversionResponse(await store.ReadConfirmedCampaignConversionsAsync(input.CampaignIds, cancellationToken)));
});

contractRoutes.MapGet("/internal/v1/orders/{orderId:guid}/fulfillment", async (
    Guid orderId,
    string? sellerId,
    CheckoutApplication checkout,
    CancellationToken cancellationToken) =>
{
    if (orderId == Guid.Empty) return Results.BadRequest(new { code = "invalid_order_id" });
    if (sellerId is not null && (string.IsNullOrWhiteSpace(sellerId) || sellerId.Length > 64 || sellerId.Any(char.IsControl)))
        return Results.BadRequest(new { code = "invalid_seller_id" });
    var order = await checkout.GetFulfillmentOrderAsync(orderId, sellerId, cancellationToken);
    if (order is null) return Results.NotFound(new { code = "order_not_found" });
    if (sellerId is not null && order.SellerOrders.Count == 0)
        return Results.NotFound(new { code = "order_not_found" });
    return order.Status == "confirmed"
        ? Results.Ok(order)
        : Results.Conflict(new { code = "order_not_fulfillable" });
});

contractRoutes.MapGet("/internal/v1/admin/orders/{orderId:guid}/timeline", async (
    Guid orderId,
    HttpContext context,
    CheckoutAdminOrderTimelineApplication timeline,
    CancellationToken cancellationToken) =>
{
    var order = await timeline.ReadAsync(orderId, ReadAdminOrderTimelineContext(context), cancellationToken);
    return order is null ? Results.NotFound(new { code = "order_not_found" }) : Results.Ok(order);
});

app.MapPost("/internal/v1/admin/orders/{orderId:guid}/timeline/denied-read", async (
    Guid orderId,
    HttpContext context,
    CheckoutAdminOrderTimelineApplication timeline,
    CancellationToken cancellationToken) =>
{
    var request = ReadAdminOrderTimelineContext(context);
    var reasonCode = request.ReasonCode is CheckoutAdminOrderTimelineApplication.InvalidCaseContext or
        CheckoutAdminOrderTimelineApplication.InvalidReasonCode or
        CheckoutAdminOrderTimelineApplication.MissingRequestMarker or
        CheckoutAdminOrderTimelineApplication.DeniedRoleOrGrant
        ? request.ReasonCode
        : CheckoutAdminOrderTimelineApplication.InvalidReasonCode;
    await timeline.RecordDeniedReadAsync(orderId, request, reasonCode, cancellationToken);
    return Results.NoContent();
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

static string RequireCustomer(HttpContext context)
{
    var customerId = context.Request.Headers["X-Moda-Customer-Id"].ToString();
    if (string.IsNullOrWhiteSpace(customerId) || customerId.Length > 450 || customerId.Any(char.IsControl))
        throw new CheckoutFailure(StatusCodes.Status401Unauthorized, "customer_session_required",
            "A validated customer session is required.");
    return customerId;
}

static string RequireSeller(HttpContext context)
{
    var sellerId = context.Request.Headers["X-Moda-Seller-Id"].ToString();
    if (string.IsNullOrWhiteSpace(sellerId) || sellerId.Length > 128 || sellerId.Any(char.IsControl))
        throw new CheckoutFailure(StatusCodes.Status401Unauthorized, "seller_session_required",
            "A validated seller session is required.");
    return sellerId;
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

static AdminOrderTimelineRequestContext ReadAdminOrderTimelineContext(HttpContext context) => new(
    context.Request.Headers["X-Moda-Request"] == "1",
    context.Request.Headers["X-Moda-Admin-Id"].ToString(),
    context.Request.Headers["X-Moda-Admin-Actor-Type"].ToString(),
    context.Request.Headers["X-Moda-Admin-Capability"].ToString(),
    context.Request.Headers["X-Moda-Case-Reference"].ToString(),
    context.Request.Headers["X-Moda-Reason-Code"].ToString(),
    context.Request.Headers["X-Correlation-ID"].ToString());

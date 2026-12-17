using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;
using System.Threading.RateLimiting;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: true);
var isDevelopment = builder.Environment.IsDevelopment();
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDataSource = NpgsqlDataSource.Create(connectionString);
    await Migrations.Apply(migrationDataSource);
    return;
}

ModaTelemetry.Configure(builder, "moda-api");
var adminServiceAuditRateLimit = builder.Configuration.GetValue("AdminServiceAuditRateLimit", 10);
if (adminServiceAuditRateLimit is < 1 or > 100)
    throw new InvalidOperationException("AdminServiceAuditRateLimit must be between 1 and 100.");


const string localCheckoutAdminKey = "local-checkout-admin-gateway-key-please-rotate-0001";
const string localPaymentsAdminKey = "local-payments-admin-gateway-key-please-rotate-0001";
const string localFulfillmentAdminKey = "local-fulfillment-admin-key-please-rotate-0001";
var checkoutAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("CheckoutAdminKey",
    builder.Configuration["CheckoutAdminKey"], localCheckoutAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var checkoutServiceKey = ServiceSecrets.Require("CheckoutKey", builder.Configuration["CheckoutKey"], isDevelopment);
var engagementServiceKey = ServiceSecrets.Require("EngagementKey", builder.Configuration["EngagementKey"], isDevelopment);
var promotionsServiceKey = ServiceSecrets.Require("PromotionsKey", builder.Configuration["PromotionsKey"], isDevelopment);
var paymentsAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("PaymentsAdminKey",
    builder.Configuration["PaymentsAdminKey"], localPaymentsAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var paymentsServiceKey = ServiceSecrets.Require("PaymentsKey", builder.Configuration["PaymentsKey"], isDevelopment);
var fulfillmentServiceKey = ServiceSecrets.Require("FulfillmentKey", builder.Configuration["FulfillmentKey"], isDevelopment);
var fulfillmentAdminKey = ServiceSecrets.RequireWithDevelopmentDefault("FulfillmentAdminKey",
    builder.Configuration["FulfillmentAdminKey"], localFulfillmentAdminKey, isDevelopment,
    requireMinimumLengthInDevelopment: true);
var inventoryServiceKey = ServiceSecrets.Require("InventoryKey", builder.Configuration["InventoryKey"], isDevelopment);
var identityServiceKey = ServiceSecrets.Require("IdentityKey", builder.Configuration["IdentityKey"], isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment,
    ("StoreDatabasePassword", databasePassword),
    ("CheckoutAdminKey", checkoutAdminKey), ("CheckoutKey", checkoutServiceKey),
    ("PromotionsKey", promotionsServiceKey), ("EngagementKey", engagementServiceKey), ("PaymentsAdminKey", paymentsAdminKey),
    ("PaymentsKey", paymentsServiceKey), ("FulfillmentKey", fulfillmentServiceKey),
    ("FulfillmentAdminKey", fulfillmentAdminKey), ("InventoryKey", inventoryServiceKey),
    ("IdentityKey", identityServiceKey));
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<ICatalog, PostgresCatalog>();
builder.Services.AddSingleton<ISellerCatalogRequests>(services => (PostgresCatalog)services.GetRequiredService<ICatalog>());
builder.Services.AddSingleton<IAdminGrantAuthorization, ClaimsAdminGrantAuthorization>();
builder.Services.AddHttpClient<IInventory, InventoryClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["InventoryUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.Add("X-Service-Key", inventoryServiceKey);
});
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
builder.Services.AddHttpClient<IdentityGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["IdentityUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.Add("X-Service-Key", identityServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<CheckoutGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["CheckoutUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("review-checkout", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["CheckoutUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<ReviewsGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["EngagementUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", engagementServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<FavoritesGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["EngagementUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", engagementServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<PromotionsGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["PromotionsUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", promotionsServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("admin-order-timeline-checkout", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["CheckoutUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", checkoutServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Checkout-Admin-Key", checkoutAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("admin-order-timeline-payments", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["PaymentsUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", paymentsServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Payments-Admin-Key", paymentsAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("admin-order-timeline-fulfillment", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FulfillmentUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", fulfillmentServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Fulfillment-Admin-Key", fulfillmentAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddTransient<AdminOrderTimelineGateway>();
builder.Services.AddHttpClient<FulfillmentGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FulfillmentUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", fulfillmentServiceKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<AdminReturnRequestsGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FulfillmentUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", fulfillmentServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Fulfillment-Admin-Key", fulfillmentAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<SettlementSimulationGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["PaymentsUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.Add("X-Service-Key", paymentsServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Payments-Admin-Key", paymentsAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<PaymentExceptionsGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["PaymentsUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", paymentsServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Payments-Admin-Key", paymentsAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("admin-audit-payments", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["PaymentsUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", paymentsServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Payments-Admin-Key", paymentsAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient("admin-audit-fulfillment", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["FulfillmentUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", fulfillmentServiceKey);
    client.DefaultRequestHeaders.Add("X-Moda-Fulfillment-Admin-Key", fulfillmentAdminKey);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddTransient<AdminServiceAuditGateway>();
builder.Services.AddTransient<IActiveSellerDirectory>(services => services.GetRequiredService<IdentityGateway>());
builder.Services.AddAuthentication("Identity")
    .AddScheme<AuthenticationSchemeOptions, IdentityAuthenticationHandler>("Identity", _ => { });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("payment-exceptions-admin", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } actorId
                ? actorId : "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy("admin-return-requests", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } actorId
                ? actorId : "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy("admin-order-timeline", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } actorId
                ? actorId : "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy("admin-service-audit-search", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } actorId
                ? actorId : "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = adminServiceAuditRateLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
});
var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));
var publicContractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("public"));
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await Migrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "schema_versions");
app.Use(async (context, next) =>
{
    context.Items[RequestCorrelation.ItemKey] = Guid.NewGuid().ToString("N");
    context.Response.Headers[RequestCorrelation.HeaderName] = RequestCorrelation.Get(context);
    await next();
});
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1/admin/return-requests", StringComparison.OrdinalIgnoreCase))
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    if (context.Request.Path.StartsWithSegments("/api/v1/admin/payments/audit-events", StringComparison.OrdinalIgnoreCase) ||
        context.Request.Path.StartsWithSegments("/api/v1/admin/fulfillment/audit-events", StringComparison.OrdinalIgnoreCase))
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    if (context.Request.Path.StartsWithSegments("/api/v1/admin/orders", StringComparison.OrdinalIgnoreCase))
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
    await next();
});
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/internal/v1/catalog/variants" && HttpMethods.IsPost(context.Request.Method))
    {
        if (!CheckoutGateway.IsTrusted(context.Request, app.Configuration))
        {
            context.Response.StatusCode = 401;
            return;
        }
    }
    else if (context.Request.Path == "/internal/v1/promotions/targets" && HttpMethods.IsPost(context.Request.Method))
    {
        var expected = Encoding.UTF8.GetBytes(promotionsServiceKey);
        var provided = Encoding.UTF8.GetBytes(context.Request.Headers["X-Service-Key"].ToString());
        if (expected.Length != provided.Length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, provided))
        {
            context.Response.StatusCode = 401;
            return;
        }
    }
    // A cross-origin form cannot supply this header. No CORS access is granted.
    else if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Moda-Request"] != "1")
    {
        context.Response.StatusCode = 403;
        return;
    }
    try { await next(); }
    catch (Exception ex) when (ex is HttpRequestException or TimeoutException || ex is TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = 503;
    }
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
publicContractRoutes.MapSellerCatalogRequestEndpoints();
publicContractRoutes.MapGet("/api/v1/admin/orders/{orderId:guid}/timeline", (Guid orderId, HttpContext context,
    ClaimsPrincipal user, AdminOrderTimelineGateway gateway, IAdminGrantAuthorization authorization) =>
    gateway.ReadAsync(orderId, context, user, authorization))
    // Keep the endpoint handler reachable for an audited role/grant denial; the handler
    // authenticates the verified principal before it calls any service-owned audit port.
    .RequireRateLimiting("admin-order-timeline").RequireAuthorization().AllowAnonymous();

var identityRoutes = app.MapGroup("/api/v1").WithMetadata(new Moda.Infrastructure.ContractAudience("public"));
static Task RelayIdentity(HttpContext context, IdentityGateway identity) => identity.Relay(context);
identityRoutes.MapMethods("/session", ["GET", "POST", "DELETE"], RelayIdentity);
identityRoutes.MapGet("/auth/session", RelayIdentity);
identityRoutes.MapPost("/auth/customers/register", RelayIdentity);
identityRoutes.MapPost("/auth/sellers/register", RelayIdentity);
identityRoutes.MapPost("/auth/login", RelayIdentity);
identityRoutes.MapMethods("/auth/mfa/enrollment", ["POST", "PUT"], RelayIdentity);
identityRoutes.MapPost("/auth/mfa/challenge", RelayIdentity);
identityRoutes.MapPost("/auth/mfa/change", RelayIdentity);
identityRoutes.MapPost("/auth/logout", RelayIdentity);
identityRoutes.MapPost("/auth/email/verify", RelayIdentity);
identityRoutes.MapPost("/auth/email/resend", RelayIdentity);
identityRoutes.MapPost("/auth/password/forgot", RelayIdentity);
identityRoutes.MapPost("/auth/password/reset", RelayIdentity);
identityRoutes.MapGet("/sellers", RelayIdentity);
identityRoutes.MapGet("/sellers/{slug}", RelayIdentity);
identityRoutes.MapGet("/admin/seller-applications", RelayIdentity);
identityRoutes.MapGet("/admin/seller-applications/{id:guid}", RelayIdentity);
identityRoutes.MapGet("/admin/sellers/{id}", RelayIdentity);
identityRoutes.MapGet("/admin/customers", RelayIdentity);
identityRoutes.MapGet("/admin/customers/{id}", RelayIdentity);
identityRoutes.MapPost("/admin/customers/{id}/status-transitions", RelayIdentity);
identityRoutes.MapPost("/admin/seller-applications/{id}/decisions", RelayIdentity);
identityRoutes.MapPost("/admin/sellers/{id}/suspension", RelayIdentity);
identityRoutes.MapPost("/admin/sellers/{id}/reactivation", RelayIdentity);
identityRoutes.MapGet("/admin/accounts/{id}/grants", RelayIdentity);
identityRoutes.MapPut("/admin/accounts/{id}/grants", RelayIdentity);
identityRoutes.MapPost("/admin/accounts/{id}/mfa-recovery", RelayIdentity);
identityRoutes.MapPost("/admin/accounts/{id}/mfa-recovery/{requestId:guid}/complete", RelayIdentity);
identityRoutes.MapGet("/admin/audit-events", RelayIdentity);

var reviewPublic = app.MapGroup("/api/v1").WithMetadata(new ContractAudience("public"));
reviewPublic.MapGet("/products/{id:guid}/reviews", (Guid id, Guid? cursor, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Public(id, cursor, ct));
var reviewCustomer = app.MapGroup("/api/v1").RequireAuthorization(p => p.RequireRole("Customer"))
    .WithMetadata(new ContractAudience("public"))
    .AddEndpointFilter(async (context, next) =>
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    });
reviewCustomer.MapGet("/me/reviews/by-order-item/{id:guid}", (ClaimsPrincipal user, Guid id, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.ByOrderItem(user, id, ct));
reviewCustomer.MapPost("/order-items/{id:guid}/review", (ClaimsPrincipal user, Guid id, ReviewInput input, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Create(user, id, input, ct));
reviewCustomer.MapPut("/me/reviews/{id:guid}", (ClaimsPrincipal user, Guid id, ReviewInput input, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Edit(user, id, input, ct));
reviewCustomer.MapDelete("/me/reviews/{id:guid}", (ClaimsPrincipal user, Guid id, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Delete(user, id, ct));
var reviewAdmin = app.MapGroup("/api/v1/admin/reviews").RequireAuthorization(p => p.RequireRole("Admin"))
    .WithMetadata(new ContractAudience("public"))
    .AddEndpointFilter(async (context, next) =>
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    });
reviewAdmin.MapGet("", (ClaimsPrincipal user, Guid? cursor, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Pending(user, cursor, ct));
reviewAdmin.MapPost("/{id:guid}/decisions", (ClaimsPrincipal user, Guid id, ReviewDecisionInput input, ReviewsGateway reviews, CancellationToken ct) =>
    reviews.Decide(user, id, input, ct));

var favoriteRoutes = app.MapGroup("/api/v1/me/favorites").RequireAuthorization(p => p.RequireRole("Customer"))
    .WithMetadata(new ContractAudience("public"))
    .AddEndpointFilter(async (context, next) =>
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(context);
    });
favoriteRoutes.MapGet("", (ClaimsPrincipal user, Guid? cursor, string? lang, FavoritesGateway gateway, CancellationToken ct) =>
    gateway.List(user, cursor, lang, ct));
favoriteRoutes.MapGet("/{id:guid}", (ClaimsPrincipal user, Guid id, FavoritesGateway gateway, CancellationToken ct) =>
    gateway.Status(user, id, ct));
favoriteRoutes.MapPut("/{id:guid}", (ClaimsPrincipal user, Guid id, FavoritesGateway gateway, CancellationToken ct) =>
    gateway.Set(user, id, true, ct));
favoriteRoutes.MapDelete("/{id:guid}", (ClaimsPrincipal user, Guid id, FavoritesGateway gateway, CancellationToken ct) =>
    gateway.Set(user, id, false, ct));

var checkoutRoutes = app.MapGroup("/api/v1").RequireAuthorization(p => p.RequireRole("Customer")).WithMetadata(new Moda.Infrastructure.ContractAudience("public"));
static Task RelayCheckout(HttpContext context, CheckoutGateway checkout) => checkout.Relay(context);
checkoutRoutes.MapGet("/cart", RelayCheckout);
checkoutRoutes.MapMethods("/cart/items/{offerId:guid}", ["PUT", "DELETE"], RelayCheckout);
checkoutRoutes.MapPost("/checkout/quote", RelayCheckout);
checkoutRoutes.MapPost("/orders", RelayCheckout);
checkoutRoutes.MapGet("/orders/{id:guid}", RelayCheckout);
checkoutRoutes.MapGet("/customer/addresses", RelayIdentity);
checkoutRoutes.MapPost("/customer/addresses", RelayIdentity);
checkoutRoutes.MapPut("/customer/addresses/{id:guid}", RelayIdentity);
checkoutRoutes.MapDelete("/customer/addresses/{id:guid}", RelayIdentity);
checkoutRoutes.MapPost("/orders/{id:guid}/payment-attempts", RelayCheckout);
checkoutRoutes.MapPost("/orders/{id:guid}/payment-attempts/{attemptId:guid}/simulate", RelayCheckout).WithMetadata(new Moda.Infrastructure.ContractAudience("excluded"));
checkoutRoutes.MapPost("/orders/{id:guid}/payment-attempts/{attemptId:guid}/simulate-failure", RelayCheckout).WithMetadata(new Moda.Infrastructure.ContractAudience("excluded"));

var sellerOrderRoutes = app.MapGroup("/api/v1").RequireAuthorization(p => p.RequireRole("Seller")).WithMetadata(new Moda.Infrastructure.ContractAudience("public"));
sellerOrderRoutes.MapGet("/seller/orders", RelayCheckout);
static Task RelayFulfillment(HttpContext context, FulfillmentGateway fulfillment) => fulfillment.Relay(context);
sellerOrderRoutes.MapPost("/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", RelayFulfillment);
sellerOrderRoutes.MapGet("/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments", RelayFulfillment);
sellerOrderRoutes.MapPost("/seller/orders/{orderId:guid}/{sellerOrderId:guid}/shipments/{shipmentId:guid}/delivered", RelayFulfillment);

var customerFulfillmentRoutes = app.MapGroup("/api/v1").RequireAuthorization(p => p.RequireRole("Customer")).WithMetadata(new Moda.Infrastructure.ContractAudience("public"));
customerFulfillmentRoutes.MapGet("/orders/{orderId:guid}/shipments", RelayFulfillment);
customerFulfillmentRoutes.MapGet("/orders/{orderId:guid}/returns", RelayFulfillment);
customerFulfillmentRoutes.MapPost("/orders/{orderId:guid}/returns", RelayFulfillment);

var settlementRoutes = app.MapGroup("/api/v1/admin/settlement-simulation")
    .RequireAuthorization(p => p.RequireRole("Admin"));
settlementRoutes.MapPost("/runs", async (HttpContext context, ClaimsPrincipal user,
    SettlementSimulationGateway gateway, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.HasGlobal(user, "payments.settlements.simulate"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await gateway.Relay(context, user, "internal/v1/admin/settlement-simulation/runs");
});
settlementRoutes.MapGet("/runs/{startDate}/{endDate}", async (string startDate, string endDate,
    HttpContext context, ClaimsPrincipal user, SettlementSimulationGateway gateway,
    IAdminGrantAuthorization authorization) =>
{
    if (!authorization.HasGlobal(user, "payments.settlements.simulate"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    var target = "internal/v1/admin/settlement-simulation/runs/" + Uri.EscapeDataString(startDate) + "/" +
        Uri.EscapeDataString(endDate);
    await gateway.Relay(context, user, target);
});
publicContractRoutes.MapGet("/api/v1/admin/payment-exceptions", async (HttpContext context, ClaimsPrincipal user,
    PaymentExceptionsGateway gateway, IAdminGrantAuthorization authorization) =>
{
    // This endpoint intentionally authenticates without letting the authorization
    // middleware short-circuit its audited role/grant denials below.
    if (user.Identity?.IsAuthenticated != true)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
    if (!PaymentExceptionsGateway.IsValidCaseReference(caseReference))
    {
        await gateway.RecordDeniedRead(context, user, PaymentExceptionsGateway.InvalidCaseContext, "missing-case");
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    var reasonCode = context.Request.Headers["X-Moda-Reason-Code"].ToString();
    if (!PaymentExceptionsGateway.IsSuccessfulReasonCode(reasonCode))
    {
        await gateway.RecordDeniedRead(context, user, PaymentExceptionsGateway.InvalidReasonCode, caseReference);
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    var validQuery = context.Request.Query.Keys.All(key => key is "limit" or "cursor");
    if (!validQuery)
    {
        await gateway.RecordDeniedRead(context, user, PaymentExceptionsGateway.InvalidPagination, caseReference);
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    if (context.Request.Headers["X-Moda-Request"] != "1")
    {
        await gateway.RecordDeniedRead(context, user, PaymentExceptionsGateway.MissingRequestMarker, caseReference);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!user.IsInRole("Admin") || !authorization.HasGlobal(user, "payments.reconciliation.read"))
    {
        await gateway.RecordDeniedRead(context, user, PaymentExceptionsGateway.DeniedRoleOrGrant, caseReference);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await gateway.RelayRead(context, user, reasonCode);
}).RequireRateLimiting("payment-exceptions-admin").RequireAuthorization().AllowAnonymous();
publicContractRoutes.MapGet("/api/v1/admin/payments/audit-events", async (HttpContext context, ClaimsPrincipal user,
    AdminServiceAuditGateway gateway, IAdminGrantAuthorization authorization) =>
    await gateway.ReadAsync("payments", context, user, authorization))
    .RequireRateLimiting("admin-service-audit-search").RequireAuthorization().AllowAnonymous();
publicContractRoutes.MapGet("/api/v1/admin/fulfillment/audit-events", async (HttpContext context, ClaimsPrincipal user,
    AdminServiceAuditGateway gateway, IAdminGrantAuthorization authorization) =>
    await gateway.ReadAsync("fulfillment", context, user, authorization))
    .RequireRateLimiting("admin-service-audit-search").RequireAuthorization().AllowAnonymous();
publicContractRoutes.MapGet("/api/v1/admin/return-requests", async (HttpContext context, ClaimsPrincipal user,
    AdminReturnRequestsGateway gateway, IAdminGrantAuthorization authorization) =>
{
    if (user.Identity?.IsAuthenticated != true)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    var caseReference = context.Request.Headers["X-Moda-Case-Reference"].ToString();
    if (!AdminReturnRequestsGateway.IsValidCaseReference(caseReference))
    {
        await gateway.RecordDeniedRead(context, user, AdminReturnRequestsGateway.InvalidCaseContext, "missing-case");
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var reasonCode = context.Request.Headers["X-Moda-Reason-Code"].ToString();
    if (!string.Equals(reasonCode, AdminReturnRequestsGateway.SyntheticReturnReview, StringComparison.Ordinal))
    {
        await gateway.RecordDeniedRead(context, user, AdminReturnRequestsGateway.InvalidReasonCode, caseReference);
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (!AdminReturnRequestsGateway.TryParsePagination(context.Request.Query, out var limit, out var cursor))
    {
        await gateway.RecordDeniedRead(context, user, AdminReturnRequestsGateway.InvalidPagination, caseReference);
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (context.Request.Headers["X-Moda-Request"] != "1")
    {
        await gateway.RecordDeniedRead(context, user, AdminReturnRequestsGateway.MissingRequestMarker, caseReference);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (!user.IsInRole("Admin") || !authorization.HasGlobal(user, AdminReturnRequestsGateway.Capability))
    {
        await gateway.RecordDeniedRead(context, user, AdminReturnRequestsGateway.DeniedRoleOrGrant, caseReference);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await gateway.RelayRead(context, user, limit, cursor, caseReference);
}).RequireRateLimiting("admin-return-requests").RequireAuthorization().AllowAnonymous();
contractRoutes.MapPost("/internal/v1/catalog/variants", CheckoutCatalog.ReadVariants);
contractRoutes.MapPost("/internal/v1/promotions/targets", CatalogShareTargets.Read);

publicContractRoutes.MapPost("/api/v1/admin/products", async (PublishProduct input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.HasGlobal(user, "catalog.products.create"))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.create", "direct-publish", "product", null, "global", null);
    if (!authorization.HasGlobal(user, "catalog.products.publish"))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.publish", "direct-publish", "product", null, "global", null);
    if (!CatalogRules.CanPublish(input) || !CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.publish", "direct-publish", "product",
        input.Slug, "global", null, input.Reason);
    try
    {
        return Results.Created($"/api/catalog/products/{input.Slug}", new { id = await catalog.Publish(input, audit) });
    }
    catch (PostgresException ex) when (ex.SqlState == "23505")
    {
        await AuditCatalogFailure(catalog, audit, "conflict");
        return Results.Conflict();
    }
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapGet("/api/v1/admin/products", async (ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    var global = authorization.HasGlobal(user, "catalog.products.read");
    var productScopes = authorization.ScopedIds(user, "catalog.products.read", "product");
    if (!global && productScopes.Count == 0)
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.read", "product-list-read", "product-list", null, "global", null);
    var scopedIds = global ? null : productScopes.Select(Guid.Parse).ToArray();
    var audit = CatalogAdminAudit(context, user, "catalog.products.read", "product-list-read", "product-list",
        null, global ? "global" : "product", global ? null : productScopes.First(), null);
    var items = await catalog.AdminProducts(audit, scopedIds);
    return Results.Ok(new { items });
})
    .RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPut("/api/v1/admin/products/{id:guid}", async (Guid id, UpdateProductTranslations input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.Has(user, "catalog.products.edit", "product", id.ToString("D")))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.edit", "translations-edit", "product", id.ToString("D"), "product", id.ToString("D"));
    if (!CatalogRules.CanUpdateTranslations(input) || !CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.edit", "translations-edit", "product", id.ToString("D"), "product", id.ToString("D"), input.Reason);
    if (await catalog.UpdateTranslations(id, input.Translations!, audit)) return Results.NoContent();
    await AuditCatalogFailure(catalog, audit, "not-found");
    return Results.NotFound();
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPost("/api/v1/admin/products/drafts", async (ProductDraftInput input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.HasGlobal(user, "catalog.products.create"))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.create", "draft-create", "product", null, "global", null);
    if (!CatalogRules.CanSaveDraft(input) || !CatalogRules.IsValidReason(input.Reason) || input.Variants!.Any(variant => variant.Id is not null) ||
        input.Images?.Any(image => image.Id is not null) == true)
        return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.create", "draft-create", "product",
        input.Slug, "global", null, input.Reason);
    try
    {
        var id = await catalog.CreateDraft(input, audit);
        return Results.Created($"/api/v1/admin/products/{id}/preview", new { id });
    }
    catch (PostgresException ex) when (ex.SqlState == "23505")
    {
        await AuditCatalogFailure(catalog, audit, "conflict");
        return Results.Conflict();
    }
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPut("/api/v1/admin/products/{id:guid}/draft", async (Guid id, ProductDraftInput input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.Has(user, "catalog.products.edit", "product", id.ToString("D")))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.edit", "draft-save", "product", id.ToString("D"), "product", id.ToString("D"));
    if (!CatalogRules.CanSaveDraft(input) || !CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.edit", "draft-save", "product", id.ToString("D"), "product", id.ToString("D"), input.Reason);
    var result = await catalog.SaveDraft(id, input, audit);
    switch (result)
    {
        case ProductDraftSaveResult.ProductMissing:
            await AuditCatalogFailure(catalog, audit, "not-found");
            return Results.NotFound();
        case ProductDraftSaveResult.InvalidReference:
            await AuditCatalogFailure(catalog, audit, "invalid-reference");
            return Results.BadRequest();
        default:
            return Results.NoContent();
    }
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapGet("/api/v1/admin/products/{id:guid}/preview", async (Guid id, string? lang, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.Has(user, "catalog.products.read", "product", id.ToString("D")))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.read", "draft-preview", "product", id.ToString("D"), "product", id.ToString("D"));
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    var audit = CatalogAdminAudit(context, user, "catalog.products.read", "draft-preview", "product", id.ToString("D"), "product", id.ToString("D"), null);
    var preview = await catalog.PreviewDraft(id, language, audit);
    if (!preview.Exists)
    {
        await AuditCatalogFailure(catalog, audit, "not-found");
        return Results.NotFound();
    }
    if (preview.Product is null)
    {
        await AuditCatalogFailure(catalog, audit, "conflict");
        return Results.Conflict();
    }
    return Results.Ok(CatalogQueries.Preview(preview.Product));
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPost("/api/v1/admin/products/{id:guid}/publish", async (Guid id, AdminActionReason input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.Has(user, "catalog.products.publish", "product", id.ToString("D")))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.publish", "draft-publish", "product", id.ToString("D"), "product", id.ToString("D"));
    if (!CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.publish", "draft-publish", "product", id.ToString("D"), "product", id.ToString("D"), input.Reason);
    try
    {
        var result = await catalog.PublishDraft(id, audit);
        switch (result)
        {
            case ProductDraftPublishResult.ProductMissing:
                await AuditCatalogFailure(catalog, audit, "not-found");
                return Results.NotFound();
            case ProductDraftPublishResult.DraftMissing:
                await AuditCatalogFailure(catalog, audit, "conflict");
                return Results.Conflict();
            default:
                return Results.NoContent();
        }
    }
    catch (PostgresException ex) when (ex.SqlState == "23505")
    {
        await AuditCatalogFailure(catalog, audit, "conflict");
        return Results.Conflict();
    }
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPost("/api/v1/admin/products/{id:guid}/archive", async (Guid id, AdminActionReason input, ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    if (!authorization.Has(user, "catalog.products.publish", "product", id.ToString("D")))
        return await DenyCatalogAdmin(context, user, catalog, "catalog.products.publish", "archive", "product", id.ToString("D"), "product", id.ToString("D"));
    if (!CatalogRules.IsValidReason(input.Reason)) return Results.BadRequest();
    var audit = CatalogAdminAudit(context, user, "catalog.products.publish", "archive", "product", id.ToString("D"), "product", id.ToString("D"), input.Reason);
    if (await catalog.Archive(id, audit)) return Results.NoContent();
    await AuditCatalogFailure(catalog, audit, "not-found");
    return Results.NotFound();
})
    .RequireAuthorization(p => p.RequireRole("Admin"));

publicContractRoutes.MapGet("/api/v1/admin/catalog/audit-events", async (
    string? actorUserId, string? action, string? targetType, string? targetId, string? outcome,
    string? correlationId, DateTimeOffset? from, DateTimeOffset? until, string? cursor, int? limit,
    ClaimsPrincipal user, HttpContext context, ICatalog catalog, IAdminGrantAuthorization authorization) =>
{
    var global = authorization.HasGlobal(user, "catalog.audit.read");
    var productScopes = authorization.ScopedIds(user, "catalog.audit.read", "product");
    if (!global && productScopes.Count == 0)
        return await DenyCatalogAdmin(context, user, catalog, "catalog.audit.read", "audit-search", "audit-search", null, "global", null);
    if ((from is not null && from.Value.Offset != TimeSpan.Zero) || (until is not null && until.Value.Offset != TimeSpan.Zero) ||
        (from is not null && until is not null && from >= until) || limit is < 1 or > 100 ||
        !TryDecodeCatalogAuditCursor(cursor, out var before)) return Results.BadRequest();
    var scopedIds = global ? null : productScopes.Select(Guid.Parse).ToArray();
    var audit = CatalogAdminAudit(context, user, "catalog.audit.read", "audit-search", "audit-search", null,
        global ? "global" : "product", global ? null : productScopes.First(), null);
    var query = new AdminAuditQuery(actorUserId, action, targetType, targetId, outcome, correlationId,
        from, until, limit ?? 50, before, scopedIds);
    AdminAuditPage result;
    try { result = await catalog.QueryAdminAudit(query, audit); }
    catch (ArgumentException) { return Results.BadRequest(); }
    return Results.Ok(new { service = "catalog", items = result.Items, nextCursor = EncodeCatalogAuditCursor(result.NextCursor) });
}).RequireAuthorization(p => p.RequireRole("Admin"));
publicContractRoutes.MapPost("/api/v1/seller/offers", async (NewOffer input, ClaimsPrincipal user, ICatalog catalog, IInventory inventory) =>
{
    if (!await catalog.HasVariant(input.VariantId)) return Results.NotFound();
    return await inventory.Create(input, user.FindFirstValue("moda:seller-id")!, user.Identity!.Name!);
}).RequireAuthorization(p => p.RequireRole("Seller"));
publicContractRoutes.MapPut("/api/v1/seller/offers/{id:guid}", (Guid id, OfferChange input, ClaimsPrincipal user, IInventory inventory) =>
    inventory.Edit(id, input, user.FindFirstValue("moda:seller-id")!)).RequireAuthorization(p => p.RequireRole("Seller"));

publicContractRoutes.MapGet("/api/v1/seller/share-links", (HttpContext context, ClaimsPrincipal user, PromotionsGateway promotions) =>
    promotions.RelaySeller(context, user)).RequireAuthorization(p => p.RequireRole("Seller"));
publicContractRoutes.MapPost("/api/v1/seller/share-links", (HttpContext context, ClaimsPrincipal user,
    ShareLinkCreateRequest input, PromotionsGateway promotions) => promotions.Create(context, user, input))
    .RequireAuthorization(p => p.RequireRole("Seller"));
publicContractRoutes.MapPost("/api/v1/seller/share-links/{id:guid}/revoke", (Guid id, HttpContext context,
    ClaimsPrincipal user, PromotionsGateway promotions) => promotions.Revoke(context, user, id))
    .RequireAuthorization(p => p.RequireRole("Seller"));
publicContractRoutes.MapPost("/api/v1/share-links/views", (ShareLinkViewRequest input, HttpContext context, PromotionsGateway promotions) =>
    promotions.RelayView(context, input)).AllowAnonymous();
publicContractRoutes.MapPost("/api/v1/share-links/interactions/size-selection", (CampaignInteractionRequest input,
    HttpContext context, PromotionsGateway promotions) => promotions.RelayInteraction(context, input, "size-selection")).AllowAnonymous();
publicContractRoutes.MapPost("/api/v1/share-links/interactions/measurement-guide-open", (CampaignInteractionRequest input,
    HttpContext context, PromotionsGateway promotions) => promotions.RelayInteraction(context, input, "measurement-guide-open")).AllowAnonymous();

publicContractRoutes.MapGet("/api/v1/products/{id:guid}/related", async (Guid id, string? lang, ICatalog catalog, CancellationToken ct) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { code = "invalid_language" });
    var products = await catalog.Related(id, language, ct);
    return products is null ? Results.NotFound() : Results.Ok(new { items = products });
});
publicContractRoutes.MapGet("/api/v1/products", async (string? q, string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(new { items = await CatalogQueries.Browse(catalog, inventory, sellers, q?.Trim() ?? "", language, cancellationToken) });
});
publicContractRoutes.MapGet("/api/catalog/products", async (string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(await CatalogQueries.Browse(catalog, inventory, sellers, "", language, cancellationToken));
});
publicContractRoutes.MapGet("/api/v1/seller/products", async (string? q, string? lang, ClaimsPrincipal user, ICatalog catalog,
    IInventory inventory, IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(new { items = await CatalogQueries.Browse(catalog, inventory, sellers, q?.Trim() ?? "", language,
        cancellationToken, sellerId: user.FindFirstValue("moda:seller-id")) });
}).RequireAuthorization(p => p.RequireRole("Seller"));
publicContractRoutes.MapGet("/api/catalog/products/{slug}", async (string slug, string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    var product = await CatalogQueries.BySlug(catalog, inventory, sellers, slug, language, cancellationToken);
    return product is null ? Results.NotFound() : Results.Ok(product);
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

static AdminAuditContext CatalogAdminAudit(
    HttpContext context,
    ClaimsPrincipal user,
    string permission,
    string action,
    string targetType,
    string? targetId,
    string scopeType,
    string? scopeId,
    string? reason,
    string outcome = "succeeded") => new(
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Authenticated Admin has no subject ID."),
        permission, action, targetType, targetId, scopeType, scopeId, reason, outcome, RequestCorrelation.Get(context));

static async Task<IResult> DenyCatalogAdmin(
    HttpContext context,
    ClaimsPrincipal user,
    ICatalog catalog,
    string permission,
    string action,
    string targetType,
    string? targetId,
    string scopeType,
    string? scopeId)
{
    var audit = CatalogAdminAudit(context, user, permission, action, targetType, targetId, scopeType, scopeId,
        "Missing required Admin grant or scope.", "denied");
    await catalog.RecordAdminAudit(audit);
    return Results.Forbid();
}

static Task AuditCatalogFailure(ICatalog catalog, AdminAuditContext audit, string outcome) =>
    catalog.RecordAdminAudit(audit with { Outcome = outcome });

static bool TryDecodeCatalogAuditCursor(string? value, out AdminAuditCursor? cursor)
{
    cursor = null;
    if (string.IsNullOrWhiteSpace(value)) return true;
    if (value.Length > 1024) return false;
    try
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        cursor = JsonSerializer.Deserialize<AdminAuditCursor>(Convert.FromBase64String(base64));
        return cursor is not null && cursor.EventId != Guid.Empty && cursor.OccurredAt.Offset == TimeSpan.Zero;
    }
    catch (Exception exception) when (exception is FormatException or JsonException)
    {
        cursor = null;
        return false;
    }
}

static string? EncodeCatalogAuditCursor(AdminAuditCursor? cursor) => cursor is null
    ? null
    : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

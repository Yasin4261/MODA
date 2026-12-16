using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Promotions;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
var serviceKey = ServiceSecrets.RequireWithDevelopmentDefault("ServiceKey", builder.Configuration["ServiceKey"],
    "local-promotions-key", isDevelopment);
var inventoryUrl = builder.Configuration["InventoryUrl"] ?? throw new InvalidOperationException("InventoryUrl is required.");
var inventoryKey = ServiceSecrets.Require("InventoryKey", builder.Configuration["InventoryKey"], isDevelopment);
var catalogUrl = builder.Configuration["CatalogUrl"] ?? throw new InvalidOperationException("CatalogUrl is required.");
var catalogKey = ServiceSecrets.Require("PromotionsKey", builder.Configuration["PromotionsKey"], isDevelopment);
if (!StringComparer.Ordinal.Equals(catalogKey, serviceKey))
    throw new InvalidOperationException("PromotionsKey must match ServiceKey.");
var checkoutUrl = builder.Configuration["CheckoutUrl"] ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutPromotionsKey = ServiceSecrets.Require("CheckoutPromotionsKey",
    builder.Configuration["CheckoutPromotionsKey"], isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment,
    ("StoreDatabasePassword", databasePassword), ("ServiceKey", serviceKey),
    ("InventoryKey", inventoryKey), ("CheckoutPromotionsKey", checkoutPromotionsKey));

builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.PropertyNameCaseInsensitive = true);
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PromotionStore>();
builder.Services.AddSingleton<PromotionApplication>();
builder.Services.AddHttpClient<IOfferEligibilityReader, InventoryOfferReader>(client =>
{
    client.BaseAddress = new Uri(inventoryUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", inventoryKey);
});
builder.Services.AddHttpClient<ICatalogShareTargetReader, CatalogShareTargetReader>(client =>
{
    client.BaseAddress = new Uri(catalogUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Service-Key", catalogKey);
});
builder.Services.AddHttpClient<ICheckoutCampaignReader, CheckoutCampaignReader>(client =>
{
    client.BaseAddress = new Uri(checkoutUrl);
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.Add("X-Moda-Checkout-Promotions-Key", checkoutPromotionsKey);
});
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
var serviceKeyBytes = Encoding.UTF8.GetBytes(serviceKey);
var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));

await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
app.Use(async (context, next) =>
{
    if ((context.Request.Path == "/health" || context.Request.Path == "/ready") &&
        HttpMethods.IsGet(context.Request.Method))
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
    catch (HttpRequestException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
});
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
contractRoutes.MapPost("/internal/v1/sellers/{sellerId}/share-links", async (string sellerId, ShareLinkCreateRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
{
    var created = await promotions.CreateAsync(sellerId, input, cancellationToken);
    return created is null ? Results.NotFound(new { code = "share_offer_unavailable" }) : Results.Created($"/internal/v1/sellers/{sellerId}/share-links/{created.Id:D}", created);
});
contractRoutes.MapGet("/internal/v1/sellers/{sellerId}/share-links", async (string sellerId, string? cursor,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    !PromotionStore.IsValidCursor(cursor)
        ? Results.BadRequest(new { code = "invalid_cursor" })
        : Results.Ok(await promotions.ReadSellerAsync(sellerId, cursor, cancellationToken)));
contractRoutes.MapPost("/internal/v1/sellers/{sellerId}/share-links/{id:guid}/revoke", async (string sellerId, Guid id,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    await promotions.RevokeAsync(sellerId, id, cancellationToken) ? Results.NoContent() : Results.NotFound());
contractRoutes.MapPost("/internal/v1/share-links/views", async (ShareLinkViewRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordPageLoadAsync(input, cancellationToken) }));
contractRoutes.MapPost("/internal/v1/share-links/resolve", async (ShareLinkResolveRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(await promotions.ResolveAsync(input, cancellationToken)));
contractRoutes.MapPost("/internal/v1/share-links/interactions/size-selection", async (CampaignInteractionRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordInteractionAsync(input, "size-selection", cancellationToken) }));
contractRoutes.MapPost("/internal/v1/share-links/interactions/measurement-guide-open", async (CampaignInteractionRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordInteractionAsync(input, "measurement-guide-open", cancellationToken) }));
app.Run();

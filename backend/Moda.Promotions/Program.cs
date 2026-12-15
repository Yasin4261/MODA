using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Json;
using Moda.Promotions;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var serviceKey = builder.Configuration["ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey))
{
    if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("ServiceKey must be set outside Development.");
    serviceKey = "local-promotions-key";
}
const string localPromotionsKey = "local-promotions-key";
if (!builder.Environment.IsDevelopment() &&
    (string.Equals(serviceKey, localPromotionsKey, StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(serviceKey) < 32))
    throw new InvalidOperationException("ServiceKey must be a non-local secret of at least 32 bytes outside Development.");
var inventoryUrl = builder.Configuration["InventoryUrl"] ?? throw new InvalidOperationException("InventoryUrl is required.");
var inventoryKey = builder.Configuration["InventoryKey"] ?? throw new InvalidOperationException("InventoryKey is required.");
var catalogUrl = builder.Configuration["CatalogUrl"] ?? throw new InvalidOperationException("CatalogUrl is required.");
var catalogKey = builder.Configuration["PromotionsKey"] ?? throw new InvalidOperationException("PromotionsKey is required.");
if (!builder.Environment.IsDevelopment() &&
    (string.Equals(catalogKey, localPromotionsKey, StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(catalogKey) < 32))
    throw new InvalidOperationException("PromotionsKey must be a non-local secret of at least 32 bytes outside Development.");
var checkoutUrl = builder.Configuration["CheckoutUrl"] ?? throw new InvalidOperationException("CheckoutUrl is required.");
var checkoutPromotionsKey = builder.Configuration["CheckoutPromotionsKey"]
    ?? throw new InvalidOperationException("CheckoutPromotionsKey is required.");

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
builder.Services.AddHealthChecks();
var serviceKeyBytes = Encoding.UTF8.GetBytes(serviceKey);
var app = builder.Build();
await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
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
    catch (HttpRequestException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    }
});
app.MapHealthChecks("/health");
app.MapPost("/internal/v1/sellers/{sellerId}/share-links", async (string sellerId, ShareLinkCreateRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
{
    var created = await promotions.CreateAsync(sellerId, input, cancellationToken);
    return created is null ? Results.NotFound(new { code = "share_offer_unavailable" }) : Results.Created($"/internal/v1/sellers/{sellerId}/share-links/{created.Id:D}", created);
});
app.MapGet("/internal/v1/sellers/{sellerId}/share-links", async (string sellerId, string? cursor,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    !PromotionStore.IsValidCursor(cursor)
        ? Results.BadRequest(new { code = "invalid_cursor" })
        : Results.Ok(await promotions.ReadSellerAsync(sellerId, cursor, cancellationToken)));
app.MapPost("/internal/v1/sellers/{sellerId}/share-links/{id:guid}/revoke", async (string sellerId, Guid id,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    await promotions.RevokeAsync(sellerId, id, cancellationToken) ? Results.NoContent() : Results.NotFound());
app.MapPost("/internal/v1/share-links/views", async (ShareLinkViewRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordPageLoadAsync(input, cancellationToken) }));
app.MapPost("/internal/v1/share-links/resolve", async (ShareLinkResolveRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(await promotions.ResolveAsync(input, cancellationToken)));
app.MapPost("/internal/v1/share-links/interactions/size-selection", async (CampaignInteractionRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordInteractionAsync(input, "size-selection", cancellationToken) }));
app.MapPost("/internal/v1/share-links/interactions/measurement-guide-open", async (CampaignInteractionRequest input,
    PromotionApplication promotions, CancellationToken cancellationToken) =>
    Results.Ok(new { counted = await promotions.RecordInteractionAsync(input, "measurement-guide-open", cancellationToken) }));
app.Run();

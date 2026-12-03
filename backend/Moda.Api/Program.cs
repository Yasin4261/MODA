using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Store")!));
builder.Services.AddSingleton<ICatalog, PostgresCatalog>();
builder.Services.AddHttpClient<IInventory, InventoryClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["InventoryUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.Add("X-Service-Key", builder.Configuration["InventoryKey"]);
});
builder.Services.AddHealthChecks();
builder.Services.AddHttpClient<IdentityGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["IdentityUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(5);
    client.DefaultRequestHeaders.Add("X-Service-Key", builder.Configuration["IdentityKey"]);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<CheckoutGateway>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["CheckoutUrl"]!);
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.Add("X-Service-Key", builder.Configuration["CheckoutKey"]);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
builder.Services.AddTransient<IActiveSellerDirectory>(services => services.GetRequiredService<IdentityGateway>());
builder.Services.AddAuthentication("Identity")
    .AddScheme<AuthenticationSchemeOptions, IdentityAuthenticationHandler>("Identity", _ => { });
builder.Services.AddAuthorization();
var app = builder.Build();
await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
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
app.UseAuthorization();
app.MapHealthChecks("/health");

var identityRoutes = app.MapGroup("/api/v1");
static Task RelayIdentity(HttpContext context, IdentityGateway identity) => identity.Relay(context);
identityRoutes.MapMethods("/session", ["GET", "POST", "DELETE"], RelayIdentity);
identityRoutes.MapGet("/auth/session", RelayIdentity);
identityRoutes.MapPost("/auth/customers/register", RelayIdentity);
identityRoutes.MapPost("/auth/sellers/register", RelayIdentity);
identityRoutes.MapPost("/auth/login", RelayIdentity);
identityRoutes.MapPost("/auth/logout", RelayIdentity);
identityRoutes.MapPost("/auth/email/verify", RelayIdentity);
identityRoutes.MapPost("/auth/email/resend", RelayIdentity);
identityRoutes.MapPost("/auth/password/forgot", RelayIdentity);
identityRoutes.MapPost("/auth/password/reset", RelayIdentity);
identityRoutes.MapGet("/sellers", RelayIdentity);
identityRoutes.MapGet("/sellers/{slug}", RelayIdentity);
identityRoutes.MapGet("/admin/seller-applications", RelayIdentity);
identityRoutes.MapPost("/admin/seller-applications/{id}/decisions", RelayIdentity);
identityRoutes.MapPost("/admin/sellers/{id}/suspension", RelayIdentity);
identityRoutes.MapPost("/admin/sellers/{id}/reactivation", RelayIdentity);

var checkoutRoutes = app.MapGroup("/api/v1").RequireAuthorization(p => p.RequireRole("Customer"));
static Task RelayCheckout(HttpContext context, CheckoutGateway checkout) => checkout.Relay(context);
checkoutRoutes.MapGet("/cart", RelayCheckout);
checkoutRoutes.MapMethods("/cart/items/{offerId:guid}", ["PUT", "DELETE"], RelayCheckout);
checkoutRoutes.MapPost("/checkout/quote", RelayCheckout);
checkoutRoutes.MapPost("/orders", RelayCheckout);
checkoutRoutes.MapGet("/orders/{id:guid}", RelayCheckout);
app.MapPost("/internal/v1/catalog/variants", CheckoutCatalog.ReadVariants);

app.MapPost("/api/v1/admin/products", async (PublishProduct input, ICatalog catalog) =>
{
    if (!CatalogRules.CanPublish(input)) return Results.BadRequest();
    try { return Results.Created($"/api/catalog/products/{input.Slug}", new { id = await catalog.Publish(input) }); }
    catch (PostgresException ex) when (ex.SqlState == "23505") { return Results.Conflict(); }
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapGet("/api/v1/admin/products", async (ICatalog catalog) =>
    Results.Ok(new { items = await catalog.AdminProducts() }))
    .RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPut("/api/v1/admin/products/{id:guid}", async (Guid id, UpdateProductTranslations input, ICatalog catalog) =>
{
    if (!CatalogRules.CanUpdateTranslations(input)) return Results.BadRequest();
    return await catalog.UpdateTranslations(id, input.Translations!) ? Results.NoContent() : Results.NotFound();
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPost("/api/v1/admin/products/drafts", async (ProductDraftInput input, ICatalog catalog) =>
{
    if (!CatalogRules.CanSaveDraft(input) || input.Variants!.Any(variant => variant.Id is not null) ||
        input.Images?.Any(image => image.Id is not null) == true)
        return Results.BadRequest();
    try { return Results.Created($"/api/v1/admin/products/drafts", new { id = await catalog.CreateDraft(input) }); }
    catch (PostgresException ex) when (ex.SqlState == "23505") { return Results.Conflict(); }
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPut("/api/v1/admin/products/{id:guid}/draft", async (Guid id, ProductDraftInput input, ICatalog catalog) =>
{
    if (!CatalogRules.CanSaveDraft(input)) return Results.BadRequest();
    var result = await catalog.SaveDraft(id, input);
    return result switch
    {
        ProductDraftSaveResult.ProductMissing => Results.NotFound(),
        ProductDraftSaveResult.InvalidReference => Results.BadRequest(),
        _ => Results.NoContent()
    };
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapGet("/api/v1/admin/products/{id:guid}/preview", async (Guid id, string? lang, ICatalog catalog) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    var preview = await catalog.PreviewDraft(id, language);
    if (!preview.Exists) return Results.NotFound();
    return preview.Product is null ? Results.Conflict() : Results.Ok(CatalogQueries.Preview(preview.Product));
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPost("/api/v1/admin/products/{id:guid}/publish", async (Guid id, ICatalog catalog) =>
{
    try
    {
        var result = await catalog.PublishDraft(id);
        return result switch
        {
            ProductDraftPublishResult.ProductMissing => Results.NotFound(),
            ProductDraftPublishResult.DraftMissing => Results.Conflict(),
            _ => Results.NoContent()
        };
    }
    catch (PostgresException ex) when (ex.SqlState == "23505") { return Results.Conflict(); }
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPost("/api/v1/admin/products/{id:guid}/archive", async (Guid id, ICatalog catalog) =>
    await catalog.Archive(id) ? Results.NoContent() : Results.NotFound())
    .RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPost("/api/v1/seller/offers", async (NewOffer input, ClaimsPrincipal user, ICatalog catalog, IInventory inventory) =>
{
    if (!await catalog.HasVariant(input.VariantId)) return Results.NotFound();
    return await inventory.Create(input, user.FindFirstValue("moda:seller-id")!, user.Identity!.Name!);
}).RequireAuthorization(p => p.RequireRole("Seller"));
app.MapPut("/api/v1/seller/offers/{id:guid}", (Guid id, OfferChange input, ClaimsPrincipal user, IInventory inventory) =>
    inventory.Edit(id, input, user.FindFirstValue("moda:seller-id")!)).RequireAuthorization(p => p.RequireRole("Seller"));

app.MapGet("/api/v1/products", async (string? q, string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(new { items = await CatalogQueries.Browse(catalog, inventory, sellers, q?.Trim() ?? "", language, cancellationToken) });
});
app.MapGet("/api/catalog/products", async (string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(await CatalogQueries.Browse(catalog, inventory, sellers, "", language, cancellationToken));
});
app.MapGet("/api/v1/seller/products", async (string? q, string? lang, ClaimsPrincipal user, ICatalog catalog,
    IInventory inventory, IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    return Results.Ok(new { items = await CatalogQueries.Browse(catalog, inventory, sellers, q?.Trim() ?? "", language,
        cancellationToken, sellerId: user.FindFirstValue("moda:seller-id")) });
}).RequireAuthorization(p => p.RequireRole("Seller"));
app.MapGet("/api/catalog/products/{slug}", async (string slug, string? lang, ICatalog catalog, IInventory inventory,
    IActiveSellerDirectory sellers, CancellationToken cancellationToken) =>
{
    if (!CatalogRules.TryNormalizeLanguage(lang, out var language))
        return Results.BadRequest(new { error = "lang must be 'tr' or 'en'." });
    var product = await CatalogQueries.BySlug(catalog, inventory, sellers, slug, language, cancellationToken);
    return product is null ? Results.NotFound() : Results.Ok(product);
});
app.Run();

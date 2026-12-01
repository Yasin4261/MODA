using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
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
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "moda.session";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromHours(2);
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
var app = builder.Build();
await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
app.Use(async (context, next) =>
{
    // A cross-origin form cannot supply this header. No CORS access is granted.
    if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Moda-Request"] != "1")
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

var accounts = new Dictionary<string, (string Role, string Name)> {
    ["admin"] = ("Admin", "MODA Admin"), ["deniz"] = ("Seller", "Atelier Deniz"),
    ["kiyi"] = ("Seller", "Kıyı Studio"), ["adim"] = ("Seller", "Adım Workshop")
};
if (app.Environment.IsDevelopment())
{
    app.MapPost("/api/v1/session", async (Login input, HttpContext context) =>
    {
        if (input.Account is null || !accounts.TryGetValue(input.Account, out var account) ||
            string.IsNullOrEmpty(input.Password) || input.Password != builder.Configuration[$"DemoPasswords:{input.Account}"])
            return Results.Unauthorized();
        var identity = new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.NameIdentifier, input.Account), new Claim(ClaimTypes.Name, account.Name),
            new Claim(ClaimTypes.Role, account.Role)
        }, CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(new ClaimsPrincipal(identity));
        return Results.Ok(new { id = input.Account, account.Name, account.Role });
    });
}
app.MapGet("/api/v1/session", (ClaimsPrincipal user) => Results.Ok(new {
    id = user.FindFirstValue(ClaimTypes.NameIdentifier), name = user.Identity?.Name, role = user.FindFirstValue(ClaimTypes.Role)
}));
app.MapDelete("/api/v1/session", async (HttpContext context) => { await context.SignOutAsync(); return Results.NoContent(); });

app.MapPost("/api/v1/admin/products", async (PublishProduct input, ICatalog catalog) =>
{
    if (!CatalogRules.CanPublish(input)) return Results.BadRequest();
    try { return Results.Created($"/api/catalog/products/{input.Slug}", new { id = await catalog.Publish(input) }); }
    catch (PostgresException ex) when (ex.SqlState == "23505") { return Results.Conflict(); }
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapPost("/api/v1/seller/offers", async (NewOffer input, ClaimsPrincipal user, ICatalog catalog, IInventory inventory) =>
{
    if (!await catalog.HasVariant(input.VariantId)) return Results.NotFound();
    return await inventory.Create(input, user.FindFirstValue(ClaimTypes.NameIdentifier)!, user.Identity!.Name!);
}).RequireAuthorization(p => p.RequireRole("Seller"));
app.MapPut("/api/v1/seller/offers/{id:guid}", (Guid id, OfferChange input, ClaimsPrincipal user, IInventory inventory) =>
    inventory.Edit(id, input, user.FindFirstValue(ClaimTypes.NameIdentifier)!)).RequireAuthorization(p => p.RequireRole("Seller"));

app.MapGet("/api/v1/products", async (string? q, ICatalog catalog, IInventory inventory) =>
    Results.Ok(new { items = await CatalogQueries.Browse(catalog, inventory, q?.Trim() ?? "") }));
app.MapGet("/api/catalog/products", async (ICatalog catalog, IInventory inventory) => await CatalogQueries.Browse(catalog, inventory, ""));
app.MapGet("/api/catalog/products/{slug}", async (string slug, ICatalog catalog, IInventory inventory) =>
{
    var product = (await CatalogQueries.Browse(catalog, inventory, "")).SingleOrDefault(p => p.Slug == slug);
    return product is null ? Results.NotFound() : Results.Ok(product);
});
app.Run();

record Login(string? Account, string? Password);

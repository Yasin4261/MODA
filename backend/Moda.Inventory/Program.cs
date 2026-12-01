using System.Security.Cryptography;
using System.Text;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Store")!));
builder.Services.AddSingleton<IOffers, PostgresOffers>();
var secret = Encoding.UTF8.GetBytes(builder.Configuration["InventoryKey"] ?? throw new InvalidOperationException("Missing InventoryKey"));
var app = builder.Build();
await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
app.Use(async (context, next) =>
{
    if (!CryptographicOperations.FixedTimeEquals(secret, Encoding.UTF8.GetBytes(context.Request.Headers["X-Service-Key"].ToString())))
    {
        context.Response.StatusCode = 401;
        return;
    }
    await next();
});
app.MapPost("/offers/query", (Guid[] variants, IOffers offers) => offers.Read(variants));
app.MapPost("/offers", async (CreateOffer input, IOffers offers) =>
{
    if (input.Terms is not { PriceMinor: > 0, Stock: >= 0 }) return Results.BadRequest();
    try { return Results.Ok(await offers.Create(input)); }
    catch (PostgresException ex) when (ex.SqlState == "23505") { return Results.Conflict(); }
});
app.MapPut("/offers/{id:guid}", async (Guid id, EditOffer input, IOffers offers) =>
{
    if (input.Terms is not { PriceMinor: > 0, Stock: >= 0 }) return Results.BadRequest();
    return await offers.Update(id, input) ? Results.NoContent() : Results.Conflict();
});
app.Run();

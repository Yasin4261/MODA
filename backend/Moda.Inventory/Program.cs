using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
var isDevelopment = builder.Environment.IsDevelopment();
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var databasePassword = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
var inventoryKey = ServiceSecrets.Require("InventoryKey", builder.Configuration["InventoryKey"], isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment, ("StoreDatabasePassword", databasePassword), ("InventoryKey", inventoryKey));
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IOffers, PostgresOffers>();
builder.Services.AddSingleton(ReservationOptions.From(builder.Configuration));
builder.Services.AddSingleton<IReservations, PostgresReservations>();
builder.Services.AddHostedService<ReservationExpiryWorker>();
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
var secret = Encoding.UTF8.GetBytes(inventoryKey);
var app = builder.Build();
Moda.Infrastructure.ContractOpenApi.Map(app);
var contractRoutes = app.MapGroup("").WithMetadata(new Moda.Infrastructure.ContractAudience("internal"));

await Migrations.Apply(app.Services.GetRequiredService<NpgsqlDataSource>());
app.Use(async (context, next) =>
{
    var isHealthProbe = context.Request.Method == HttpMethods.Get &&
        (context.Request.Path == "/health" || context.Request.Path == "/ready");
    if (!isHealthProbe &&
        !CryptographicOperations.FixedTimeEquals(secret, Encoding.UTF8.GetBytes(context.Request.Headers["X-Service-Key"].ToString())))
    {
        context.Response.StatusCode = 401;
        return;
    }
    await next();
});
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
app.MapPost("/offers/query", (Guid[] variants, IOffers offers) => offers.Read(variants));
contractRoutes.MapPost("/internal/v1/offers/lookup", async (OfferLookupRequest input, IReservations reservations) =>
{
    if (input.OfferIds is null || input.OfferIds.Length > 100 || input.OfferIds.Any(id => id == Guid.Empty))
        return Results.BadRequest(new { code = "invalid_offer_ids" });
    return Results.Ok(await reservations.Lookup(input.OfferIds));
});
contractRoutes.MapPost("/internal/v1/reservations", async (ReservationCommand input, IReservations reservations) =>
{
    try
    {
        var result = await reservations.Reserve(input);
        return result.Status == "rejected" || result.Code == "idempotency_key_reused"
            ? Results.Conflict(result)
            : Results.Ok(result);
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { code = "invalid_reservation", detail = exception.Message });
    }
    catch (PostgresException exception) when (exception.SqlState == "23505")
    {
        return Results.Conflict(new { code = "reservation_conflict", orderId = input.OrderId });
    }
});
contractRoutes.MapGet("/internal/v1/reservations/by-order/{orderId:guid}", async (Guid orderId, IReservations reservations) =>
{
    if (orderId == Guid.Empty) return Results.BadRequest(new { code = "invalid_order_id" });
    var reservation = await reservations.GetByOrder(orderId);
    return reservation is null ? Results.NotFound(new { code = "reservation_not_found", orderId }) : Results.Ok(reservation);
});
contractRoutes.MapPost("/internal/v1/reservations/by-order/{orderId:guid}/consume", async (Guid orderId, ConsumeReservationCommand input, IReservations reservations) =>
{
    try
    {
        var result = await reservations.Consume(orderId, input);
        return result.Status == "consumed" ? Results.Ok(result) : Results.Conflict(result);
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(new { code = "invalid_reservation_consumption", detail = exception.Message });
    }
    catch (PostgresException exception) when (exception.SqlState == "23505")
    {
        return Results.Conflict(new { code = "payment_event_already_used", orderId });
    }
});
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

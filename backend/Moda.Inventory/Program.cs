using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
Moda.Infrastructure.ContractOpenApi.Add(builder.Services, gateway: false);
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

ModaTelemetry.Configure(builder, "moda-inventory");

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
var databaseSource = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await Migrations.Apply(databaseSource);
else
    await RequireMigrationHistoryAsync(databaseSource, "schema_versions");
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

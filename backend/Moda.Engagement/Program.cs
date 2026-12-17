using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using Npgsql;
using NpgsqlTypes;

var migrationOnly = args.Contains("--migrate", StringComparer.Ordinal);
if (migrationOnly && (args.Length != 1 || args[0] != "--migrate"))
    throw new ArgumentException("--migrate must be the only command-line argument.");
var builder = WebApplication.CreateBuilder(migrationOnly ? Array.Empty<string>() : args);
ContractOpenApi.Add(builder.Services, gateway: false);
var connectionString = builder.Configuration.GetConnectionString("Store")
    ?? throw new InvalidOperationException("ConnectionStrings:Store is required.");
var isDevelopment = builder.Environment.IsDevelopment();
var password = ServiceSecrets.RequireDatabasePassword(connectionString, isDevelopment);
if (migrationOnly)
{
    await using var migrationDatabase = NpgsqlDataSource.Create(connectionString);
    await Migrations.Apply(migrationDatabase);
    return;
}
var key = ServiceSecrets.RequireWithDevelopmentDefault("ServiceKey", builder.Configuration["ServiceKey"],
    "local-engagement-key", isDevelopment);
ServiceSecrets.RequireDistinct(isDevelopment, ("StoreDatabasePassword", password), ("ServiceKey", key));
ModaTelemetry.Configure(builder, "moda-engagement");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
builder.Services.AddHealthChecks().AddCheck<DatabaseReadinessCheck>("database");
var expectedKey = Encoding.UTF8.GetBytes(key);
var app = builder.Build();
ContractOpenApi.Map(app);
var db = app.Services.GetRequiredService<NpgsqlDataSource>();
if (isDevelopment)
    await Migrations.Apply(db);
else
    await MigrationHistory.RequireExact(db, "schema_versions");

app.Use(async (context, next) =>
{
    if (HttpMethods.IsGet(context.Request.Method) &&
        (context.Request.Path == "/health" || context.Request.Path == "/ready"))
    {
        await next();
        return;
    }
    var provided = Encoding.UTF8.GetBytes(context.Request.Headers["X-Service-Key"].ToString());
    if (provided.Length != expectedKey.Length || !CryptographicOperations.FixedTimeEquals(provided, expectedKey))
    {
        context.Response.StatusCode = 401;
        return;
    }
    if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Moda-Request"] != "1")
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/ready");
var routes = app.MapGroup("/internal/v1/customers/{customerId}/favorites")
    .WithMetadata(new ContractAudience("internal"));
routes.MapGet("", async (string customerId, Guid? cursor, CancellationToken ct) =>
{
    if (customerId.Length is < 1 or > 450) return Results.BadRequest();
    await using var command = db.CreateCommand("""
        SELECT product_id FROM customer_favorites
        WHERE customer_id=$1 AND ($2::uuid IS NULL OR product_id>$2)
        ORDER BY product_id LIMIT 101
        """);
    command.Parameters.AddWithValue(customerId);
    command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)cursor ?? DBNull.Value });
    var ids = new List<Guid>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
    return Results.Ok(new FavoritePage(ids.Take(100).ToArray(), ids.Count > 100 ? ids[99] : null));
});
routes.MapGet("/{productId:guid}", async (string customerId, Guid productId, CancellationToken ct) =>
{
    if (customerId.Length is < 1 or > 450) return Results.BadRequest();
    await using var command = db.CreateCommand("SELECT EXISTS(SELECT FROM customer_favorites WHERE customer_id=$1 AND product_id=$2)");
    command.Parameters.AddWithValue(customerId);
    command.Parameters.AddWithValue(productId);
    return Results.Ok(new { saved = await command.ExecuteScalarAsync(ct) is true });
});
routes.MapPut("/{productId:guid}", async (string customerId, Guid productId, CancellationToken ct) =>
{
    if (customerId.Length is < 1 or > 450) return Results.BadRequest();
    await using var command = db.CreateCommand("""
        INSERT INTO customer_favorites(customer_id,product_id) VALUES($1,$2)
        ON CONFLICT DO NOTHING
        """);
    command.Parameters.AddWithValue(customerId);
    command.Parameters.AddWithValue(productId);
    await command.ExecuteNonQueryAsync(ct);
    return Results.NoContent();
});
routes.MapDelete("/{productId:guid}", async (string customerId, Guid productId, CancellationToken ct) =>
{
    if (customerId.Length is < 1 or > 450) return Results.BadRequest();
    await using var command = db.CreateCommand("DELETE FROM customer_favorites WHERE customer_id=$1 AND product_id=$2");
    command.Parameters.AddWithValue(customerId);
    command.Parameters.AddWithValue(productId);
    await command.ExecuteNonQueryAsync(ct);
    return Results.NoContent();
});
app.Run();

record FavoritePage(Guid[] ProductIds, Guid? NextCursor);

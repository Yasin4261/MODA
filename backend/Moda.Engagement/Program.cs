using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Moda.Infrastructure;
using Npgsql;
using Moda.Engagement;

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
builder.Services.AddSingleton<IFavoriteStore, PostgresFavoriteStore>();
builder.Services.AddSingleton<FavoriteApplication>();
builder.Services.AddSingleton<IReviewStore, PostgresReviewStore>();
builder.Services.AddSingleton<ReviewApplication>();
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
routes.MapGet("", async (string customerId, Guid? cursor, FavoriteApplication favorites, CancellationToken ct) =>
{
    if (!FavoriteApplication.IsValidCustomer(customerId)) return Results.BadRequest();
    return Results.Ok(await favorites.List(customerId, cursor, ct));
});
routes.MapGet("/{productId:guid}", async (string customerId, Guid productId, FavoriteApplication favorites, CancellationToken ct) =>
{
    if (!FavoriteApplication.IsValidCustomer(customerId)) return Results.BadRequest();
    return Results.Ok(new { saved = await favorites.Contains(customerId, productId, ct) });
});
routes.MapPut("/{productId:guid}", async (string customerId, Guid productId, FavoriteApplication favorites, CancellationToken ct) =>
{
    if (!FavoriteApplication.IsValidCustomer(customerId)) return Results.BadRequest();
    await favorites.Save(customerId, productId, ct);
    return Results.NoContent();
});
routes.MapDelete("/{productId:guid}", async (string customerId, Guid productId, FavoriteApplication favorites, CancellationToken ct) =>
{
    if (!FavoriteApplication.IsValidCustomer(customerId)) return Results.BadRequest();
    await favorites.Remove(customerId, productId, ct);
    return Results.NoContent();
});
ReviewEndpoints.Map(app);
app.Run();

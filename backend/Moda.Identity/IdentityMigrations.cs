using Npgsql;

namespace Moda.Identity;

internal static class IdentityMigrations
{
    public static async Task Apply(NpgsqlDataSource database, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var setup = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(781926);
            CREATE TABLE IF NOT EXISTS identity_schema_versions (file text PRIMARY KEY)
            """, connection, transaction))
            await setup.ExecuteNonQueryAsync(cancellationToken);

        var path = Path.Combine(AppContext.BaseDirectory, "Migrations");
        foreach (var filePath in Directory.GetFiles(path, "*.sql").Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(filePath);
            await using var check = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM identity_schema_versions WHERE file=$1)", connection, transaction);
            check.Parameters.AddWithValue(file);
            if (await check.ExecuteScalarAsync(cancellationToken) is true) continue;

            await using (var migration = new NpgsqlCommand(await File.ReadAllTextAsync(filePath, cancellationToken), connection, transaction))
                await migration.ExecuteNonQueryAsync(cancellationToken);
            await using (var record = new NpgsqlCommand("INSERT INTO identity_schema_versions(file) VALUES ($1)", connection, transaction))
            {
                record.Parameters.AddWithValue(file);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }
}

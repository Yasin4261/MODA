using Npgsql;

internal static class Migrations
{
    public static async Task Apply(NpgsqlDataSource db)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var setup = new NpgsqlCommand("""
            SELECT pg_advisory_xact_lock(781925);
            CREATE TABLE IF NOT EXISTS schema_versions (file text PRIMARY KEY)
            """, connection, transaction);
        await setup.ExecuteNonQueryAsync();
        foreach (var path in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Migrations"), "*.sql").Order())
        {
            var file = Path.GetFileName(path);
            await using var check = new NpgsqlCommand("SELECT EXISTS(SELECT FROM schema_versions WHERE file=$1)", connection, transaction);
            check.Parameters.AddWithValue(file);
            if (await check.ExecuteScalarAsync() is true) continue;
            await using var migration = new NpgsqlCommand(await File.ReadAllTextAsync(path), connection, transaction);
            await migration.ExecuteNonQueryAsync();
            await using var record = new NpgsqlCommand("INSERT INTO schema_versions VALUES ($1)", connection, transaction);
            record.Parameters.AddWithValue(file);
            await record.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}

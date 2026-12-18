using Npgsql;

static class MigrationHistory
{
public static async Task RequireExact(NpgsqlDataSource database, string historyTable)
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

}

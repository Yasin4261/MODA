using Npgsql;
using System.Reflection;
using Xunit;

namespace Moda.TestSupport;

public sealed class PostgresTestSchema : IAsyncDisposable
{
    private readonly string _adminConnectionString;
    private readonly string _schemaName;

    private PostgresTestSchema(string adminConnectionString, string schemaName, NpgsqlDataSource dataSource)
    {
        _adminConnectionString = adminConnectionString;
        _schemaName = schemaName;
        DataSource = dataSource;
    }

    public NpgsqlDataSource DataSource { get; }

    public static async Task ApplyServiceMigrationsAsync(
        NpgsqlDataSource dataSource,
        Assembly serviceAssembly,
        string migrationTypeName)
    {
        var migrationType = serviceAssembly.GetType(migrationTypeName, throwOnError: true)!;
        var applyMethod = migrationType.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"The {migrationTypeName}.Apply migration method was not found.");
        var parameters = applyMethod.GetParameters();
        object?[] arguments = parameters.Length switch
        {
            1 => [dataSource],
            2 when parameters[1].ParameterType == typeof(CancellationToken) => [dataSource, CancellationToken.None],
            _ => throw new InvalidOperationException($"The {migrationTypeName}.Apply signature is unsupported.")
        };

        if (applyMethod.Invoke(null, arguments) is not Task migrationTask)
            throw new InvalidOperationException($"The {migrationTypeName}.Apply method did not return a task.");
        await migrationTask;
    }

    public static async Task<PostgresTestSchema> CreateAsync(
        string connectionStringVariable,
        Func<NpgsqlDataSource, Task> applyMigrations)
    {
        var connectionString = Environment.GetEnvironmentVariable(connectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException($"Set {connectionStringVariable} to an isolated PostgreSQL test database.");

        var schemaName = $"moda_test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA \"{schemaName}\"", connection);
            await createSchema.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = schemaName
        };
        var dataSource = NpgsqlDataSource.Create(builder.ConnectionString);
        try
        {
            await applyMigrations(dataSource);
            return new PostgresTestSchema(connectionString, schemaName, dataSource);
        }
        catch
        {
            await dataSource.DisposeAsync();
            await DropSchemaAsync(connectionString, schemaName);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await DropSchemaAsync(_adminConnectionString, _schemaName);
    }

    private static async Task DropSchemaAsync(string connectionString, string schemaName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var dropSchema = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE", connection);
        await dropSchema.ExecuteNonQueryAsync();
    }
}

public sealed class PostgresTestConfigurationTests
{
    [Fact]
    public void Continuous_integration_must_enable_all_postgres_adapter_suites()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            return;

        var missing = new[]
        {
            "MODA_TEST_INVENTORY_CONNECTION_STRING",
            "MODA_TEST_CHECKOUT_CONNECTION_STRING",
            "MODA_TEST_PAYMENTS_CONNECTION_STRING"
        }.Where(name => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))).ToArray();

        Assert.True(missing.Length == 0,
            $"CI must provide isolated PostgreSQL test connections for: {string.Join(", ", missing)}");
    }
}

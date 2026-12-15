using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Moda.Infrastructure;

public sealed class DatabaseReadinessCheck(NpgsqlDataSource database) : IHealthCheck
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            await using var connection = await database.OpenConnectionAsync(timeout.Token);
            await using var command = new NpgsqlCommand("SELECT 1", connection)
            {
                CommandTimeout = (int)ProbeTimeout.TotalSeconds,
            };

            var result = await command.ExecuteScalarAsync(timeout.Token);
            return result is int value && value == 1
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("Database readiness probe returned an unexpected result.");
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("Database readiness probe failed.");
        }
    }
}

using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Retail.Server;

internal sealed class JournalDatabaseHealth(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = 2 };
            return await command.ExecuteScalarAsync(cancellationToken) is int value && value == 1
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy();
        }
        catch (Exception problem) when (problem is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            // HTTP response deliberately exposes no database addresses, users or errors.
            return HealthCheckResult.Unhealthy();
        }
    }
}

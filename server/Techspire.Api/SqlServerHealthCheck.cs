using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

internal sealed class SqlServerHealthCheck(
    string connectionString,
    ILogger<SqlServerHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DB_NAME()";
            var databaseName = (string?)await command.ExecuteScalarAsync(cancellationToken);

            if (!string.Equals(databaseName, "TechspireQuotationBuilder", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError(
                    "Connected to database {DatabaseName}, expected TechspireQuotationBuilder.",
                    databaseName);
                return HealthCheckResult.Unhealthy("Connected to an unexpected database.");
            }

            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "SQL Server connectivity check failed.");
            return HealthCheckResult.Unhealthy("SQL Server is unavailable.");
        }
    }
}

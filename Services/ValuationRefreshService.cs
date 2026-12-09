using MySql.Data.MySqlClient;
namespace apiplatform.Services;

// The ingestion transaction marks the snapshot dirty through database triggers.
// A completed refresh publishes one atomic generation; failed refreshes retain the old one.
public sealed class ValuationRefreshService(ServerSettings settings, ILogger<ValuationRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.ValuationRefreshEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, settings.ValuationRefreshSeconds)));
        do
        {
            try
            {
                await using var connection = new MySqlConnection(settings.MysqlConnectionStoryPop);
                await connection.OpenAsync(stoppingToken);
                using var check = new MySqlCommand("SELECT dirty_version>applied_version OR refreshed_at IS NULL FROM valuation_refresh_state WHERE id=1", connection);
                if (Convert.ToInt32(await check.ExecuteScalarAsync(stoppingToken)) == 1)
                {
                    using var refresh = new MySqlCommand("CALL refresh_ticker_peer_valuation(NULL)", connection) { CommandTimeout = 300 };
                    await refresh.ExecuteNonQueryAsync(stoppingToken);
                    logger.LogInformation("Published a new peer valuation generation.");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Peer valuation refresh failed; retaining previous generation."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

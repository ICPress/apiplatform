using MySql.Data.MySqlClient;
using Platform.Instruments;

namespace apiplatform.Utils;

public sealed class GuestQuotaCleanupService(ServerSettings settings, ILogger<GuestQuotaCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!GuestAccessTicket.Configured(settings.GuestAccessSecret)) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = new MySqlConnection(settings.MysqlConnectionStoryPop);
                await connection.OpenAsync(stoppingToken);
                await using var command = new MySqlCommand(@"DELETE FROM instrument_guest_view_log
                    WHERE month_start < DATE_FORMAT(UTC_DATE(), '%Y-%m-01') LIMIT 10000", connection);
                int affected;
                do { affected = await command.ExecuteNonQueryAsync(stoppingToken); }
                while (affected == 10000 && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Guest quota retention cleanup failed ({ExceptionType}); it will retry tomorrow.", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromHours(24), stoppingToken);
        }
    }
}

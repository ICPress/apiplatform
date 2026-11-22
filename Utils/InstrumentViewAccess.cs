using System.Data;
using System.Globalization;
using MySql.Data.MySqlClient;

namespace apiplatform.Utils;

public sealed record InstrumentViewAccessResult(
    bool Found,
    bool Allowed,
    bool BetaEnabled,
    int ViewsUsed,
    int ViewLimit,
    DateTime? RetryAtUtc);

/// <summary>
/// Enforces a rolling 24-hour allowance of five distinct instruments per user.
/// A user's row is locked while the allowance is checked and the current instrument
/// is recorded, preventing parallel requests from consuming the sixth slot.
/// </summary>
public static class InstrumentViewAccess
{
    public const int DefaultViewLimit = 5;
    public const int WindowHours = 24;


    public static async Task<InstrumentViewAccessResult> CheckListingAsync(
        ServerSettings settings, string username, string country, string market, string symbol,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new MySqlConnection(settings.MysqlConnectionStoryPop);
        await connection.OpenAsync(cancellationToken);
        long tickerId;
        await using (var command = new MySqlCommand(@"SELECT stock_ticker_id FROM stock_ticker
            WHERE country_code=@country AND exchange_code=@market AND ticker_symbol=@symbol LIMIT 1", connection))
        {
            command.Parameters.Add("@country", MySqlDbType.VarChar, 2).Value = country.Trim().ToUpperInvariant();
            command.Parameters.Add("@market", MySqlDbType.VarChar, 32).Value = market.Trim();
            command.Parameters.Add("@symbol", MySqlDbType.VarChar, 32).Value = symbol.Trim();
            var raw = await command.ExecuteScalarAsync(cancellationToken);
            if (raw == null || raw == DBNull.Value)
                return new(false, false, false, 0, DefaultViewLimit, null);
            tickerId = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        }
        return await CheckAsync(connection, username, tickerId, cancellationToken);
    }

    public static async Task<InstrumentViewAccessResult> CheckAsync(
        ServerSettings settings, string username, long stockTickerId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new MySqlConnection(settings.MysqlConnectionStoryPop);
        await connection.OpenAsync(cancellationToken);
        return await CheckAsync(connection, username, stockTickerId, cancellationToken);
    }

    public static async Task<InstrumentViewAccessResult> CheckAsync(
        MySqlConnection connection, string username, long stockTickerId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        try
        {
            // Serialize all access checks for this account.
            await using (var lockUser = new MySqlCommand(
                "SELECT username FROM users WHERE username=@username FOR UPDATE", connection, (MySqlTransaction)transaction))
            {
                lockUser.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                var foundUser = await lockUser.ExecuteScalarAsync(cancellationToken);
                if (foundUser == null || foundUser == DBNull.Value)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new(false, false, false, 0, DefaultViewLimit, null);
                }
            }

            bool betaEnabled;
            await using (var beta = new MySqlCommand(
                @"SELECT COALESCE((SELECT beta_enabled FROM instrument_beta_waitlist
                    WHERE username=@username LIMIT 1), 0)", connection, (MySqlTransaction)transaction))
            {
                beta.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                betaEnabled = Convert.ToBoolean(await beta.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            if (betaEnabled)
            {
                await transaction.CommitAsync(cancellationToken);
                return new(true, true, true, 0, DefaultViewLimit, null);
            }

            // Keep only the active rolling window for this account; stale
            // instrument rows do not need to accumulate indefinitely.
            await using (var purge = new MySqlCommand(
                @"DELETE FROM instrument_user_view_log
                  WHERE username=@username
                    AND first_viewed_at <= UTC_TIMESTAMP() - INTERVAL 24 HOUR", connection, (MySqlTransaction)transaction))
            {
                purge.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                await purge.ExecuteNonQueryAsync(cancellationToken);
            }

            bool alreadyViewed;
            await using (var existing = new MySqlCommand(
                @"SELECT EXISTS(
                    SELECT 1 FROM instrument_user_view_log
                    WHERE username=@username AND stock_ticker_id=@tickerId
                      AND first_viewed_at > UTC_TIMESTAMP() - INTERVAL 24 HOUR)", connection, (MySqlTransaction)transaction))
            {
                existing.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                existing.Parameters.Add("@tickerId", MySqlDbType.Int64).Value = stockTickerId;
                alreadyViewed = Convert.ToInt32(await existing.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 1;
            }

            int viewsUsed;
            await using (var count = new MySqlCommand(
                @"SELECT COUNT(*) FROM instrument_user_view_log
                  WHERE username=@username
                    AND first_viewed_at > UTC_TIMESTAMP() - INTERVAL 24 HOUR", connection, (MySqlTransaction)transaction))
            {
                count.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                viewsUsed = Convert.ToInt32(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            if (!alreadyViewed && viewsUsed >= DefaultViewLimit)
            {
                DateTime? retryAt = null;
                await using (var reset = new MySqlCommand(
                    @"SELECT DATE_ADD(MIN(first_viewed_at), INTERVAL 24 HOUR)
                      FROM instrument_user_view_log
                      WHERE username=@username
                        AND first_viewed_at > UTC_TIMESTAMP() - INTERVAL 24 HOUR", connection, (MySqlTransaction)transaction))
                {
                    reset.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                    var raw = await reset.ExecuteScalarAsync(cancellationToken);
                    if (raw != null && raw != DBNull.Value)
                        retryAt = DateTime.SpecifyKind(Convert.ToDateTime(raw, CultureInfo.InvariantCulture), DateTimeKind.Utc);
                }
                await transaction.CommitAsync(cancellationToken);
                return new(true, false, false, viewsUsed, DefaultViewLimit, retryAt);
            }

            if (!alreadyViewed)
            {
                await using var insert = new MySqlCommand(
                    @"INSERT INTO instrument_user_view_log(username, stock_ticker_id, first_viewed_at)
                      VALUES(@username, @tickerId, UTC_TIMESTAMP())
                      ON DUPLICATE KEY UPDATE
                        first_viewed_at=IF(first_viewed_at <= UTC_TIMESTAMP() - INTERVAL 24 HOUR,
                                           UTC_TIMESTAMP(), first_viewed_at)", connection, (MySqlTransaction)transaction);
                insert.Parameters.Add("@username", MySqlDbType.VarChar, 20).Value = username;
                insert.Parameters.Add("@tickerId", MySqlDbType.Int64).Value = stockTickerId;
                await insert.ExecuteNonQueryAsync(cancellationToken);
                viewsUsed++;
            }

            await transaction.CommitAsync(cancellationToken);
            return new(true, true, false, viewsUsed, DefaultViewLimit, null);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }
}

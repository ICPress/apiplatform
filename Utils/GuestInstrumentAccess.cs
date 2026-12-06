using System.Data;
using System.Globalization;
using MySql.Data.MySqlClient;
using Platform.Instruments;

namespace apiplatform.Utils;

public static class GuestInstrumentAccess
{
    public const int Limit = GuestQuotaPolicy.Limit;

    public static GuestAccessTicket? GetTicket(HttpContext context, ServerSettings settings) =>
        GuestAccessTicket.Verify(settings.GuestAccessSecret,
            context.Request.Headers[GuestAccessTicket.HeaderName].ToString(), DateTimeOffset.UtcNow);

    // The existing registered-user quota remains authoritative for authenticated requests.
    public static async Task<InstrumentViewAccessResult?> CheckRequestAsync(HttpContext context,
        ServerSettings settings, MySqlConnection connection, long tickerId, CancellationToken cancellationToken,
        bool allowCrawler = true)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var username = CurrentUserUtil.CurrentUsername(context.User);
            return username == null ? null : await InstrumentViewAccess.CheckAsync(connection, username, tickerId, cancellationToken);
        }
        var ticket = GetTicket(context, settings);
        if (ticket == null || (!allowCrawler && ticket.IsCrawler)) return null;
        return await CheckAsync(connection, ticket, tickerId, cancellationToken);
    }

    public static async Task<InstrumentViewAccessResult> CheckAsync(MySqlConnection connection,
        GuestAccessTicket ticket, long tickerId, CancellationToken cancellationToken)
    {
        if (ticket.IsCrawler) return new(true, true, false, 0, Limit, null);
        await using var tx = (MySqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Insert or lock exactly one row for this IP pseudonym and UTC calendar month.
        // InnoDB serializes concurrent checks, including the first visit.
        MySqlCommand Command(string sql)
        {
            var command = new MySqlCommand(sql, connection, tx);
            command.Parameters.AddWithValue("@key", ticket.Key);
            command.Parameters.AddWithValue("@month", ticket.Month);
            return command;
        }
        await using (var insert = Command(@"INSERT INTO instrument_guest_view_log (guest_key, month_start, ticker_ids)
            VALUES (@key,@month,'') ON DUPLICATE KEY UPDATE guest_key=guest_key"))
            await insert.ExecuteNonQueryAsync(cancellationToken);
        List<long> ids;
        await using (var select = Command(@"SELECT ticker_ids FROM instrument_guest_view_log
            WHERE guest_key=@key AND month_start=@month FOR UPDATE"))
        {
            var value = (string)(await select.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("Guest quota row missing."));
            ids = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToList();
        }
        var (allowed, added) = GuestQuotaPolicy.Record(ids, tickerId);
        if (added)
        {
            await using var update = Command(@"UPDATE instrument_guest_view_log SET ticker_ids=@ids
                WHERE guest_key=@key AND month_start=@month");
            update.Parameters.AddWithValue("@ids", string.Join(',', ids.Select(x => x.ToString(CultureInfo.InvariantCulture))));
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        return new(true, allowed, false, ids.Count, Limit, allowed ? null : ticket.Month.AddMonths(1));
    }

    public static async Task<InstrumentViewAccessResult?> CheckListingAsync(HttpContext context, ServerSettings settings,
        string country, string market, string symbol, CancellationToken cancellationToken)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var username = CurrentUserUtil.CurrentUsername(context.User);
            return username == null ? null : await InstrumentViewAccess.CheckListingAsync(settings, username, country, market, symbol, cancellationToken);
        }
        var ticket = GetTicket(context, settings);
        if (ticket == null || ticket.IsCrawler) return null;
        await using var connection = new MySqlConnection(settings.MysqlConnectionStoryPop);
        await connection.OpenAsync(cancellationToken);
        await using var query = new MySqlCommand(@"SELECT stock_ticker_id FROM stock_ticker
            WHERE country_code=@country AND exchange_code=@market AND ticker_symbol=@symbol LIMIT 1", connection);
        query.Parameters.AddWithValue("@country", country.Trim().ToUpperInvariant());
        query.Parameters.AddWithValue("@market", market.Trim());
        query.Parameters.AddWithValue("@symbol", symbol.Trim());
        var raw = await query.ExecuteScalarAsync(cancellationToken);
        if (raw == null || raw == DBNull.Value) return new(false, false, false, 0, Limit, null);
        return await CheckAsync(connection, ticket, Convert.ToInt64(raw, CultureInfo.InvariantCulture), cancellationToken);
    }
}

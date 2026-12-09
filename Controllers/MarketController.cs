using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using MySql.Data.MySqlClient;
using System.Security.Claims;
using apiplatform.Utils;
using Microsoft.AspNetCore.Authorization;
using System.Data.Common;

namespace apiplatform.Controllers;

[ApiController]
[Route("[controller]")]
public class MarketController : ControllerBase
{
    private readonly ServerSettings _serverSettings;

    public MarketController(ServerSettings serverSettings)
    {
        _serverSettings = serverSettings;
    }



    [AllowAnonymous]
    [HttpGet("overview/{country}")]
    public async Task<IActionResult> Overview(string country, [FromQuery] string? groupName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(country) || country.Length != 2 || !country.All(char.IsLetter))
            return BadRequest("A two-letter country code is required.");
        var countryCode = country.ToUpperInvariant();
        if (groupName?.Length > 160) return BadRequest("Invalid group name.");

        using var connection = new MySqlConnection(
            ConfigUtil.GetMysqlConnectionStringForDatabase(ConfigUtil.TargetDatabase.STORYPOP, _serverSettings));
        await connection.OpenAsync(cancellationToken);

        // The latest market session is anchored to the newest persisted OHLC row,
        // rather than MAX(trading_date), so the date follows the table's insert order.
        ulong latestOhlcId;
        DateTime latestDate;
        using (var latestCommand = new MySqlCommand(@"SELECT d.stock_daily_ohlc_id, d.trading_date
            FROM stock_daily_ohlc d
            INNER JOIN stock_ticker t ON t.stock_ticker_id=d.stock_ticker_id
            WHERE t.country_code=@countryCode
            ORDER BY d.stock_daily_ohlc_id DESC LIMIT 1", connection))
        {
            latestCommand.Parameters.Add("@countryCode", MySqlDbType.VarChar, 2).Value = countryCode;
            using var latestReader = await latestCommand.ExecuteReaderAsync(cancellationToken);
            if (!await latestReader.ReadAsync(cancellationToken))
                return Ok(new { countryCode, latestCloseDate = (string?)null, groups = Array.Empty<object>() });
            latestOhlcId =Convert.ToUInt64(latestReader.GetValue(0));
            latestDate = latestReader.GetDateTime(1).Date;
        }

        // Find the preceding country-wide trading date using the same primary-key
        // ordering, constrained to dates before the latest session.
        DateTime previousDate;
        using (var previousCommand = new MySqlCommand(@"SELECT d.trading_date
            FROM stock_daily_ohlc d
            INNER JOIN stock_ticker t ON t.stock_ticker_id=d.stock_ticker_id
            WHERE t.country_code=@countryCode
              AND d.stock_daily_ohlc_id<@latestOhlcId
              AND d.trading_date<@latestDate
            ORDER BY d.stock_daily_ohlc_id DESC LIMIT 1", connection))
        {
            previousCommand.Parameters.Add("@countryCode", MySqlDbType.VarChar, 2).Value = countryCode;
            previousCommand.Parameters.Add("@latestOhlcId", MySqlDbType.UInt64).Value = latestOhlcId;
            previousCommand.Parameters.Add("@latestDate", MySqlDbType.Date).Value = latestDate;
            var previousRaw = await previousCommand.ExecuteScalarAsync(cancellationToken);
            // A market with only one recorded session still lists its available
            // instruments; matching the date makes their movement read as flat.
            previousDate = previousRaw == null || previousRaw == DBNull.Value
                ? latestDate
                : Convert.ToDateTime(previousRaw, CultureInfo.InvariantCulture).Date;
        }

        const string GroupName = "COALESCE((SELECT g.name FROM stock_ticker_group_relation gr INNER JOIN stock_ticker_group g ON g.group_id=gr.group_id WHERE gr.stock_ticker_id=t.stock_ticker_id ORDER BY g.name LIMIT 1),'Other')";
        using var command = new MySqlCommand($@"
            SELECT t.stock_ticker_id, t.ticker_symbol, t.exchange_code, t.country_code,
                   COALESCE(t.entity_name,t.ticker_symbol), @latestDate,
                   d.open_price, d.close_price, d2.close_price,
                   {GroupName} AS group_name
            FROM stock_ticker t
            INNER JOIN stock_daily_ohlc d
                ON d.stock_ticker_id=t.stock_ticker_id AND d.trading_date=@latestDate
            INNER JOIN stock_daily_ohlc d2
                ON d2.stock_ticker_id=t.stock_ticker_id AND d2.trading_date=@previousDate
            WHERE t.country_code=@countryCode AND t.has_sec_filings=1
              AND EXISTS (SELECT 1 FROM stock_daily_ohlc latest
                          WHERE latest.stock_ticker_id=t.stock_ticker_id AND latest.trading_date=@latestDate)
              AND (@groupName IS NULL OR {GroupName}=@groupName)
            ORDER BY group_name, COALESCE(t.entity_name,t.ticker_symbol),t.ticker_symbol", connection);
        command.Parameters.Add("@latestDate", MySqlDbType.Date).Value = latestDate;
        command.Parameters.Add("@previousDate", MySqlDbType.Date).Value = previousDate;
        command.Parameters.Add("@countryCode", MySqlDbType.VarChar, 2).Value = countryCode;
        command.Parameters.Add("@groupName", MySqlDbType.VarChar).Value =
            string.IsNullOrWhiteSpace(groupName) ? DBNull.Value : groupName.Trim();

        var groups = new Dictionary<string, MarketGroupBuilder>(StringComparer.OrdinalIgnoreCase);
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var groupLabel = reader.GetString(9);
                if (!groups.TryGetValue(groupLabel, out var group))
                    groups[groupLabel] = group = new MarketGroupBuilder(groupLabel);
                var previousClose = NullableDecimal(reader, 8);
                var latestClose = Round3(reader.GetDecimal(7));
                var latestOpen = Round3(reader.GetDecimal(6));
                var direction = previousClose.HasValue
                    ? latestClose < previousClose.Value ? "down" : latestOpen > previousClose.Value ? "up" : "flat"
                    : "flat";
                if (direction == "up") group.GreenCount++;
                else if (direction == "down") group.RedCount++;
                group.Instruments.Add(new
                {
                    id = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
                    symbol = reader.GetString(1),
                    exchange = reader.GetString(2),
                    countryCode = reader.GetString(3),
                    name = reader.GetString(4),
                    latestCloseDate = reader.GetDateTime(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    openPrice = latestOpen,
                    closePrice = latestClose,
                    previousClose,
                    direction
                });
            }
        }
        return Ok(new
        {
            countryCode,
            latestCloseDate = latestDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            selectedGroup = groupName,
            greenCount = groups.Values.Sum(g => g.GreenCount),
            redCount = groups.Values.Sum(g => g.RedCount),
            groups = groups.Values.OrderBy(x => x.Name == "Other" ? 1 : 0)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => new { name = x.Name, greenCount = x.GreenCount, redCount = x.RedCount, instruments = x.Instruments }).ToArray()
        });
    }

    private static decimal Round3(decimal value) => decimal.Round(value, 3, MidpointRounding.AwayFromZero);
    private static decimal? NullableDecimal(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Round3(Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture));

    private sealed class MarketGroupBuilder(string name)
    {
        public string Name { get; } = name;
        public int GreenCount { get; set; }
        public int RedCount { get; set; }
        public List<object> Instruments { get; } = new();
    }

    // Unambiguous listing-specific history used by the instrument dashboard.
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("bars/{country}/{market}/{symbol}")]
    [HttpGet("/archived/Market/bars/{country}/{market}/{symbol}")]
    public async Task<ActionResult<List<object[]>>> GetBarsByListing(
        [FromRoute] string country,
        [FromRoute] string market,
        [FromRoute] string symbol,
        [FromQuery] string? before = null,
        [FromQuery] string timeframe = "1D",
        [FromQuery] int limit = 300,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(country) || country.Length != 2 ||
            string.IsNullOrWhiteSpace(market) || market.Length > 32 ||
            string.IsNullOrWhiteSpace(symbol) || symbol.Length > 32)
            return BadRequest("A valid country, market and ticker symbol are required.");
        var access = await GuestInstrumentAccess.CheckListingAsync(HttpContext, _serverSettings,
            country, market, symbol, cancellationToken);
        if (access == null) return Unauthorized();
        if (!access.Found) return NotFound();
        if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        return await ReadBarsAsync(
            $@"SELECT d.trading_date, d.open_price, d.high_price, d.low_price, d.close_price, d.volume
              FROM stock_daily_ohlc d
              JOIN {(Request.Path.StartsWithSegments("/archived")?"stock_ticker_archived":"stock_ticker")} t ON t.stock_ticker_id=d.stock_ticker_id
              WHERE t.country_code=@country AND t.exchange_code=@market AND t.ticker_symbol=@symbol
                AND (@before IS NULL OR d.trading_date<@before)
              ORDER BY d.trading_date DESC LIMIT @limit",
            command =>
            {
                command.Parameters.Add("@country", MySqlDbType.VarChar, 2).Value = country.ToUpperInvariant();
                command.Parameters.Add("@market", MySqlDbType.VarChar, 32).Value = market;
                command.Parameters.Add("@symbol", MySqlDbType.VarChar, 32).Value = symbol;
            }, before, timeframe, limit, cancellationToken);
    }

    // Returns the latest bars, optionally strictly before the cursor, oldest first.
    [Authorize]
    [HttpGet("bars/{stockTicker}")]
    public async Task<ActionResult<List<object[]>>> GetBars(
        [FromRoute] string stockTicker,
        [FromQuery] string? before = null,
        [FromQuery] string timeframe = "1D",
        [FromQuery] int limit = 300,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stockTicker) || stockTicker.Length > 32)
            return BadRequest("stockTicker must contain between 1 and 32 characters.");
        if (User.Identity?.IsAuthenticated == true)
        {
            var username = CurrentUserUtil.CurrentUsername(User);
            if (username == null) return Unauthorized();
            using var accessConnection = new MySqlConnection(
                ConfigUtil.GetMysqlConnectionStringForDatabase(ConfigUtil.TargetDatabase.STORYPOP, _serverSettings));
            await accessConnection.OpenAsync(cancellationToken);
            using var tickerCommand = new MySqlCommand(@"SELECT stock_ticker_id FROM stock_ticker
                WHERE ticker_symbol=@symbol ORDER BY stock_ticker_id LIMIT 1", accessConnection);
            tickerCommand.Parameters.Add("@symbol", MySqlDbType.VarChar, 32).Value = stockTicker;
            var tickerRaw = await tickerCommand.ExecuteScalarAsync(cancellationToken);
            if (tickerRaw == null || tickerRaw == DBNull.Value) return NotFound();
            var access = await InstrumentViewAccess.CheckAsync(accessConnection, username,
                Convert.ToInt64(tickerRaw, CultureInfo.InvariantCulture), cancellationToken);
            if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        }
        return await ReadBarsAsync(
            @"SELECT trading_date, open_price, high_price, low_price, close_price, volume
              FROM stock_daily_ohlc
              WHERE stock_ticker_id=(SELECT stock_ticker_id FROM stock_ticker
                  WHERE ticker_symbol=@stockTicker ORDER BY stock_ticker_id LIMIT 1)
                AND (@before IS NULL OR trading_date<@before)
              ORDER BY trading_date DESC LIMIT @limit",
            command => command.Parameters.Add("@stockTicker", MySqlDbType.VarChar, 32).Value = stockTicker,
            before, timeframe, limit, cancellationToken);
    }


    private async Task<ActionResult<List<object[]>>> ReadBarsAsync(
        string sql,
        Action<MySqlCommand> bindListing,
        string? before,
        string timeframe,
        int limit,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(timeframe, "1D", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Only the 1D timeframe is supported.");
        DateTime beforeDate = default;
        if (before != null && !DateTime.TryParseExact(before, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out beforeDate))
            return BadRequest("before must be a valid date in yyyy-MM-dd format when provided.");
        if (limit < 1 || limit > 1000)
            return BadRequest("limit must be between 1 and 1000.");

        using var connection = new MySqlConnection(
            ConfigUtil.GetMysqlConnectionStringForDatabase(ConfigUtil.TargetDatabase.STORYPOP, _serverSettings));
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand(sql, connection);
        bindListing(command);
        command.Parameters.Add("@before", MySqlDbType.Date).Value = before == null ? DBNull.Value : beforeDate;
        command.Parameters.Add("@limit", MySqlDbType.Int32).Value = limit;
        var bars = new List<object[]>(limit);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            bars.Add(new object[]
            {
                reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                decimal.Round(reader.GetDecimal(1), 3, MidpointRounding.AwayFromZero),
                decimal.Round(reader.GetDecimal(2), 3, MidpointRounding.AwayFromZero),
                decimal.Round(reader.GetDecimal(3), 3, MidpointRounding.AwayFromZero),
                decimal.Round(reader.GetDecimal(4), 3, MidpointRounding.AwayFromZero),
                decimal.Round(reader.GetDecimal(5), 3, MidpointRounding.AwayFromZero)
            });
        }
        bars.Reverse();
        return bars;
    }
}

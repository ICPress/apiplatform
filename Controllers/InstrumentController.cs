using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySql.Data.MySqlClient;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using apiplatform.Models;
using apiplatform.Utils;
using Platform.Instruments;
using System.Data.Common;

namespace apiplatform.Controllers;

[ApiController]
[Route("Instrument")]
[Route("archived/Instrument")]
public class InstrumentController(ServerSettings settings) : ControllerBase
{
    private bool ArchivedRequest => Request.Path.StartsWithSegments("/archived");
    private string IdentityTable => ArchivedRequest ? "stock_ticker_archived" : "stock_ticker";
    private string ArchiveColumns => ArchivedRequest ? ArchiveSelection : "";
    private const string ArchiveSelection = ",t.is_archived,t.is_delisting,t.is_rename,t.is_merger,t.redirect,t.archived_at,t.effective_date,(SELECT CONCAT(n.country_code,'/',n.exchange_code,'/',n.ticker_symbol) FROM stock_ticker n WHERE n.ticker_symbol=t.redirect AND n.country_code=t.country_code ORDER BY (n.exchange_code=t.exchange_code) DESC,n.stock_ticker_id LIMIT 1) successor_route";
    private const string Columns = "t.stock_ticker_id, t.ticker_symbol, t.exchange_code, t.country_code, t.entity_name, t.has_sec_filings, COALESCE((SELECT g.name FROM stock_ticker_group_relation gr INNER JOIN stock_ticker_group g ON g.group_id=gr.group_id WHERE gr.stock_ticker_id=t.stock_ticker_id ORDER BY g.name LIMIT 1), NULL) AS group_name";
    private sealed record InstrumentSummary(string Id, string Symbol, string Exchange,
        string CountryCode, string Name, string Type, string? TradingViewSymbol,
        bool HasSecFilings, string? GroupName, string? ReportingCurrency = null, bool IsArchived=false, bool IsDelisting=false, bool IsRename=false, bool IsMerger=false, string? Redirect=null, DateTime? ArchivedAt=null, DateTime? EffectiveDate=null, string? SuccessorRoute=null);
    private sealed record TickerIdentity(long Id, string Symbol, string Exchange,
        string CountryCode, string Name, bool HasSecFilings);

    private InstrumentSummary Read(DbDataReader r)
    {
        object? Optional(string name) { for(var i=0;i<r.FieldCount;i++)if(r.GetName(i)==name)return r.IsDBNull(i)?null:r.GetValue(i);return null; }
        bool Flag(string name)=>Optional(name) is object value&&Convert.ToBoolean(value);
        var symbol = r.GetString(1).Trim();
        var exchange = r.GetString(2).Trim();
        var country = r.GetString(3).Trim().ToUpperInvariant();
        var overview = settings.MarketOverview.FirstOrDefault(item => item.Matches(symbol, exchange, country));
        var listingKey = $"{country}|{exchange}|{symbol}".ToUpperInvariant();
        string? chartSymbol;
        if (settings.TradingViewSymbolOverrides.TryGetValue(listingKey, out var specificSymbol))
            chartSymbol = specificSymbol;
        else if (overview != null && !string.IsNullOrWhiteSpace(overview.TradingViewSymbol))
            chartSymbol = overview.TradingViewSymbol;
        else if (settings.TradingViewExchanges.TryGetValue($"{country}|{exchange}".ToUpperInvariant(), out var chartExchange))
            chartSymbol = TradingViewSymbols.Resolve(symbol, chartExchange, country);
        else
            chartSymbol = TradingViewSymbols.Resolve(symbol, exchange, country);

        return new InstrumentSummary(r.GetValue(0).ToString()!, symbol, exchange, country,
            r.IsDBNull(4) ? symbol : r.GetString(4), overview == null ? "instrument" : "etf",
            chartSymbol, !r.IsDBNull(5) && r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetString(6),
            Optional("reporting_currency") as string, Flag("is_archived"),Flag("is_delisting"),Flag("is_rename"),Flag("is_merger"),Optional("redirect") as string,Optional("archived_at") as DateTime?,Optional("effective_date") as DateTime?,Optional("successor_route") as string);
    }

    private MySqlConnection NewConnection() => new(settings.MysqlConnectionStoryPop);

    private async Task<TickerIdentity?> ResolveTickerAsync(string country, string market, string symbol,
        MySqlConnection connection, CancellationToken cancellationToken)
    {
        using var command = new MySqlCommand($@"SELECT stock_ticker_id, ticker_symbol, exchange_code,
            country_code, COALESCE(entity_name,ticker_symbol), has_sec_filings
            FROM {IdentityTable}
            WHERE country_code=@country AND exchange_code=@market AND ticker_symbol=@symbol
            LIMIT 1", connection);
        command.Parameters.AddWithValue("@country", country.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("@market", market.Trim());
        command.Parameters.AddWithValue("@symbol", symbol.Trim());
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new TickerIdentity(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetString(4), reader.GetBoolean(5));
    }

    // Public, unmetered listing identities only: no research or price data.
    // Read the same stock_ticker catalog used by GetByListing, without search/market filters.
    [HttpGet("sitemap-listings")]
    public async Task<IActionResult> SitemapListings(CancellationToken cancellationToken)
    {
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand(@"SELECT country_code, exchange_code, ticker_symbol
            FROM stock_ticker
            WHERE country_code IS NOT NULL AND exchange_code IS NOT NULL AND ticker_symbol IS NOT NULL
            ORDER BY country_code, exchange_code, ticker_symbol, stock_ticker_id", connection);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<SitemapListing>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var country = reader.GetString(0).Trim().ToUpperInvariant();
            var exchange = reader.GetString(1).Trim();
            var symbol = reader.GetString(2).Trim();
            if (ValidListingParts(country, exchange, symbol))
                items.Add(new SitemapListing(country, exchange, symbol));
        }
        return Ok(items.Distinct().ToArray());
    }

    private sealed record SitemapListing(string CountryCode, string Exchange, string Symbol);

    [HttpGet("search")]
    public async Task<IActionResult> Search(string? q, CancellationToken cancellationToken)
    {
        q = q?.Trim();
        if (string.IsNullOrEmpty(q)) return Ok(Array.Empty<object>());
        if (q.Length > 100) return BadRequest("Search is limited to 100 characters.");
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand($@"SELECT {Columns}
            FROM stock_ticker t
            WHERE t.ticker_symbol LIKE @prefix ESCAPE '=' OR t.entity_name LIKE @contains ESCAPE '='
            ORDER BY (t.ticker_symbol = @q) DESC, (t.ticker_symbol LIKE @prefix ESCAPE '=') DESC,
                t.ticker_symbol, t.exchange_code, t.country_code LIMIT 12", connection);
        var escaped = q.Replace("=", "==").Replace("%", "=%").Replace("_", "=_");
        command.Parameters.AddWithValue("@q", q);
        command.Parameters.AddWithValue("@prefix", escaped + "%");
        command.Parameters.AddWithValue("@contains", "%" + escaped + "%");
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<InstrumentSummary>();
        while (await reader.ReadAsync(cancellationToken)) items.Add(Read(reader));
        await reader.CloseAsync();
        using var archived = new MySqlCommand($@"SELECT {Columns}{ArchiveSelection} FROM stock_ticker_archived t
            WHERE t.ticker_symbol LIKE @prefix ESCAPE '=' OR t.entity_name LIKE @contains ESCAPE '='
            ORDER BY (t.ticker_symbol=@q) DESC,t.ticker_symbol,t.archived_at DESC LIMIT 4",connection);
        archived.Parameters.AddWithValue("@q",q);archived.Parameters.AddWithValue("@prefix",escaped+"%");archived.Parameters.AddWithValue("@contains","%"+escaped+"%");
        using var archiveReader=await archived.ExecuteReaderAsync(cancellationToken);
        while(await archiveReader.ReadAsync(cancellationToken))items.Add(Read(archiveReader));
        return Ok(items);
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Get(long id, CancellationToken cancellationToken)
    {
        if (id <= 0) return NotFound();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand($@"SELECT {Columns}{ArchiveColumns}
            FROM {IdentityTable} t
            WHERE t.stock_ticker_id=@id", connection);
        command.Parameters.AddWithValue("@id", id);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Ok(Read(reader)) : NotFound();
    }

    // Stable listing identity: country + exchange/market + ticker symbol.
    [HttpGet("{country}/{market}/{symbol}")]
    public async Task<IActionResult> GetByListing(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return NotFound();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand($@"SELECT {Columns}{ArchiveColumns},
                (SELECT fmv.unit_code
                 FROM financial_metric_value fmv
                 INNER JOIN financial_metric fm ON fm.metric_id=fmv.metric_id
                 INNER JOIN financial_report fr ON fr.report_id=fmv.report_id
                 WHERE fr.stock_ticker_id=t.stock_ticker_id
                   AND fm.metric_key='total_revenue'
                   AND fmv.unit_code IS NOT NULL AND fmv.unit_code<>''
                 ORDER BY fr.period_end_date DESC, fr.filed_date DESC, fr.report_id DESC
                 LIMIT 1) AS reporting_currency
            FROM {IdentityTable} t
            WHERE t.country_code=@country AND t.exchange_code=@market AND t.ticker_symbol=@symbol
            LIMIT 1", connection);
        command.Parameters.AddWithValue("@country", country.ToUpperInvariant());
        command.Parameters.AddWithValue("@market", market);
        command.Parameters.AddWithValue("@symbol", symbol);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Ok(Read(reader)) : NotFound();
    }

    [HttpGet("overview")]
    public async Task<IActionResult> Overview(CancellationToken cancellationToken)
    {
        var configured = settings.MarketOverview
            .Where(item => !string.IsNullOrWhiteSpace(item.Symbol) &&
                !string.IsNullOrWhiteSpace(item.CountryCode) && item.ExchangeCodes.Length > 0)
            .Take(20).ToList();
        if (configured.Count == 0) return Ok(Array.Empty<InstrumentSummary>());
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand { Connection = connection };
        var predicates = new List<string>();
        for (var i = 0; i < configured.Count; i++)
        {
            var item = configured[i];
            var exchangeParameters = new List<string>();
            for (var j = 0; j < item.ExchangeCodes.Length; j++)
            {
                var parameter = $"@exchange{i}_{j}";
                exchangeParameters.Add(parameter);
                command.Parameters.AddWithValue(parameter, item.ExchangeCodes[j]);
            }
            predicates.Add($"(t.ticker_symbol=@symbol{i} AND t.country_code=@country{i} AND t.exchange_code IN ({string.Join(",", exchangeParameters)}))");
            command.Parameters.AddWithValue($"@symbol{i}", item.Symbol);
            command.Parameters.AddWithValue($"@country{i}", item.CountryCode);
        }
        command.CommandText = $@"SELECT {Columns} FROM stock_ticker t
            WHERE {string.Join(" OR ", predicates)}";
        var listings = new List<InstrumentSummary>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) listings.Add(Read(reader));

        var result = new List<InstrumentSummary>();
        foreach (var item in configured)
        {
            var listing = listings.Where(row => item.Matches(row.Symbol, row.Exchange, row.CountryCode))
                .OrderBy(row => item.ExchangeRank(row.Exchange))
                .ThenBy(row => ulong.Parse(row.Id, CultureInfo.InvariantCulture)).FirstOrDefault();
            if (listing != null && result.All(row => row.Id != listing.Id)) result.Add(listing);
        }
        return Ok(result);
    }

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("view-access/{country}/{market}/{symbol}")]
    public async Task<IActionResult> ViewAccess(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        if (User.Identity?.IsAuthenticated != true && GuestInstrumentAccess.GetTicket(HttpContext, settings) == null) return Unauthorized();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        var result = await GuestInstrumentAccess.CheckRequestAsync(HttpContext, settings, connection, ticker.Id, cancellationToken);
        if (result == null || !result.Found) return Unauthorized();
        return Ok(result);
    }

    // One row per stored metric, not per underlying fact. A report can have many
    // financial_metric_source rows: joining them to metric values duplicates metrics.
    // With no filter, return the rolling 12 months ending at the most recent
    // *stored reporting period end*, rather than assuming the calendar year.
    [Authorize]
    [HttpGet("fundamentals/{country}/{market}/{symbol}")]
    public async Task<IActionResult> Fundamentals(string country, string market, string symbol,
        [FromQuery] int? year = null, [FromQuery] int? quarter = null,
        CancellationToken cancellationToken = default)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest("Valid country, market and symbol are required.");
        if (year.HasValue && year is < 1900 or > 2200) return BadRequest("year must be between 1900 and 2200.");
        if (quarter.HasValue && quarter is < 1 or > 4) return BadRequest("quarter must be between 1 and 4.");

        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        if (User.Identity?.IsAuthenticated == true)
        {
            var access = await InstrumentViewAccess.CheckAsync(connection,
                CurrentUserUtil.CurrentUsername(User) ?? "", ticker.Id, cancellationToken);
            if (!access.Found) return Unauthorized();
            if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        }
        if (!ticker.HasSecFilings) return NotFound("This instrument does not have SEC financial filings.");

        // A quarter without an explicit year means the latest fiscal year
        // containing that quarter, not every year in the company's history.
        if (quarter.HasValue && !year.HasValue)
        {
            using var latestQuarter = new MySqlCommand(@"SELECT MAX(fiscal_year) FROM financial_report
                WHERE stock_ticker_id=@tickerId AND fiscal_quarter=@quarter", connection);
            latestQuarter.Parameters.AddWithValue("@tickerId", ticker.Id);
            latestQuarter.Parameters.AddWithValue("@quarter", quarter.Value);
            var value = await latestQuarter.ExecuteScalarAsync(cancellationToken);
            if (value != null && value != DBNull.Value)
                year = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            else return Ok(new { selectionMode = "SpecificQuarter", rows = Array.Empty<object>() });
        }

        // ROW_NUMBER handles superseded/amended reports for the same reporting
        // period, while retaining distinct annual and quarterly observations.
        // The final projection has only the 12 requested public fields.
        using var command = new MySqlCommand(@"
            WITH latest_period AS (
                SELECT MAX(fr.period_end_date) AS end_date
                FROM financial_report fr
                WHERE fr.stock_ticker_id=@tickerId
                  AND EXISTS (SELECT 1 FROM financial_metric_value values_for_report
                              WHERE values_for_report.report_id=fr.report_id)
            ), ranked AS (
                SELECT fm.metric_key, fm.metric_name, fmv.metric_value, fmv.unit_code,
                       fr.form_type, fr.period_type, fr.fiscal_year, fr.fiscal_quarter,
                       fr.period_end_date, fr.accession_number, fmv.is_gaap, fmv.verified,
                       ROW_NUMBER() OVER (
                         PARTITION BY fm.metric_key, fr.period_type, fr.period_end_date,
                                      COALESCE(fr.fiscal_quarter,0)
                         ORDER BY fr.filed_date DESC, fr.report_id DESC
                       ) AS row_rank
                FROM financial_metric_value AS fmv
                INNER JOIN financial_metric AS fm ON fm.metric_id=fmv.metric_id
                INNER JOIN financial_report AS fr ON fr.report_id=fmv.report_id
                CROSS JOIN latest_period lp
                WHERE fr.stock_ticker_id=@tickerId
                  AND ((@year IS NOT NULL AND fr.fiscal_year=@year)
                    OR (@year IS NULL AND fr.period_end_date>DATE_SUB(lp.end_date, INTERVAL 12 MONTH)
                       AND fr.period_end_date<=lp.end_date))
                  AND (@quarter IS NULL OR fr.fiscal_quarter=@quarter)
            )
            SELECT metric_key,metric_name,metric_value,unit_code,form_type,period_type,
                   fiscal_year,fiscal_quarter,period_end_date,accession_number,is_gaap,verified
            FROM ranked WHERE row_rank=1
            ORDER BY period_end_date DESC, period_type, fiscal_quarter DESC, metric_key", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        command.Parameters.Add("@year", MySqlDbType.Int32).Value = year.HasValue ? year.Value : DBNull.Value;
        command.Parameters.Add("@quarter", MySqlDbType.Int32).Value = quarter.HasValue ? quarter.Value : DBNull.Value;
        var rows = new List<object>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new
                {
                    metricKey = reader.GetString(0),
                    metricName = reader.GetString(1),
                    metricValue = NumericJson(reader, 2),
                    unitCode = reader.GetString(3),
                    formType = reader.GetString(4),
                    periodType = reader.GetString(5),
                    fiscalYear = reader.GetInt32(6),
                    fiscalQuarter = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
                    periodEndDate = DateText(reader, 8),
                    accessionNumber = reader.GetString(9),
                    isGaap = reader.GetBoolean(10),
                    verified = reader.GetBoolean(11)
                });
        return Ok(new
        {
            symbol = ticker.Symbol,
            selectionMode = quarter.HasValue ? "SpecificQuarter" : year.HasValue ? "FiscalYear" : "Trailing12Months",
            rows
        });
    }

    // Mean absolute daily rate of change, based on adjacent recorded closing
    // prices and up to 252 return observations (253 closes). No invented prices.
    [HttpGet("roc/{country}/{market}/{symbol}")]
    [AllowAnonymous]
    public async Task<IActionResult> AverageRoc(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        using var command = new MySqlCommand(@"SELECT trading_date, close_price
            FROM stock_daily_ohlc WHERE stock_ticker_id=@tickerId AND close_price>0
            ORDER BY trading_date DESC LIMIT 253", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        var closes = new List<decimal>();
        string? latestDate = null;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                latestDate ??= DateText(reader, 0);
                closes.Add(reader.GetDecimal(1));
            }
        if (closes.Count < 2) return Ok(new { averageAbsoluteDailyRoc = (decimal?)null, sampleSize = 0, latestCloseDate = latestDate });
        decimal sum = 0;
        for (var i = 0; i < closes.Count - 1; i++)
            sum += Math.Abs((closes[i] / closes[i + 1] - 1m) * 100m);
        var average = decimal.Round(sum / (closes.Count - 1), 3, MidpointRounding.AwayFromZero);
        return Ok(new
        {
            averageAbsoluteDailyRoc = average,
            sampleSize = closes.Count - 1,
            latestCloseDate = latestDate,
            weekEnvelopePct = decimal.Round(average * 5, 3, MidpointRounding.AwayFromZero),
            monthEnvelopePct = decimal.Round(average * 21, 3, MidpointRounding.AwayFromZero),
            yearEnvelopePct = decimal.Round(average * 252, 3, MidpointRounding.AwayFromZero)
        });
    }

    [Authorize]
    [HttpGet("periods/{country}/{market}/{symbol}")]
    public async Task<IActionResult> AvailablePeriods(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        if (User.Identity?.IsAuthenticated == true)
        {
            var access = await InstrumentViewAccess.CheckAsync(connection,
                CurrentUserUtil.CurrentUsername(User) ?? "", ticker.Id, cancellationToken);
            if (!access.Found) return Unauthorized();
            if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        }
        if (!ticker.HasSecFilings) return Ok(new { years = Array.Empty<int>(), quarters = Array.Empty<object>() });

        using var command = new MySqlCommand(@"SELECT DISTINCT fiscal_year, fiscal_quarter
            FROM financial_report WHERE stock_ticker_id=@tickerId
            ORDER BY fiscal_year DESC, fiscal_quarter DESC", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        var years = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        var quarters = new Dictionary<int, SortedSet<int>>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var fiscalYear = reader.GetInt32(0);
                years.Add(fiscalYear);
                if (reader.IsDBNull(1)) continue;
                if (!quarters.TryGetValue(fiscalYear, out var items))
                    quarters[fiscalYear] = items = new SortedSet<int>();
                items.Add(reader.GetInt32(1));
            }
        }
        return Ok(new
        {
            years = years.ToArray(),
            quarters = quarters.OrderByDescending(x => x.Key)
                .Select(x => new { year = x.Key, availableQuarters = x.Value.ToArray() }).ToArray()
        });
    }

    // Returns only non-GEX and non-wall levels from the most recent Pine script.
    // Weekly GEX wall levels are sourced separately from stock_weekly_gex.
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("pivots/{country}/{market}/{symbol}")]
    public async Task<IActionResult> LatestPivots(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        if (User.Identity?.IsAuthenticated != true && GuestInstrumentAccess.GetTicket(HttpContext, settings) == null) return Unauthorized();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        var access = await GuestInstrumentAccess.CheckRequestAsync(HttpContext, settings, connection, ticker.Id, cancellationToken);
        if (access == null || !access.Found) return Unauthorized();
        if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);

        using var command = new MySqlCommand(@"
            SELECT sr.level_name, sr.level_fixed_price, sr.level_price_range_start,
                   sr.level_price_range_end, sr.level_price_formula, sr.level_description,
                   ps.created_date
            FROM stock_pine_script ps
            JOIN stock_pine_support_resistance sr ON sr.pine_script_id=ps.pine_script_id
            WHERE ps.stock_ticker_id=@tickerId
              AND ps.pine_script_id=(SELECT p2.pine_script_id FROM stock_pine_script p2
                  WHERE p2.stock_ticker_id=@tickerId
                  ORDER BY p2.pine_script_id DESC LIMIT 1)
              AND UPPER(sr.level_name) NOT LIKE '%GEX%'
              AND UPPER(sr.level_name) NOT LIKE '%WALL%'
            ORDER BY sr.level_fixed_price, sr.level_price_range_start, sr.level_name", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        var levels = new List<object>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(0);
                levels.Add(new
                {
                    levelName = name,
                    levelType = name.Contains("Analyst", StringComparison.OrdinalIgnoreCase) ? "ANALYST" : "TECHNICAL",
                    fixedPrice = NullableDecimal(reader, 1),
                    rangeStart = NullableDecimal(reader, 2),
                    rangeEnd = NullableDecimal(reader, 3),
                    formula = reader.IsDBNull(4) ? null : reader.GetString(4),
                    description = reader.GetString(5),
                    analysisDate = reader.GetDateTime(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                });
            }
        }
        return Ok(levels);
    }

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("gex/{country}/{market}/{symbol}")]
    public async Task<IActionResult> FutureGex(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        if (User.Identity?.IsAuthenticated != true && GuestInstrumentAccess.GetTicket(HttpContext, settings) == null) return Unauthorized();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        var access = await GuestInstrumentAccess.CheckRequestAsync(HttpContext, settings, connection, ticker.Id, cancellationToken);
        if (access == null || !access.Found) return Unauthorized();
        if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        using var command = new MySqlCommand(@"SELECT expiration_date, expiration_type, net_exposure,
            call_exposure, put_exposure, call_wall_price, put_wall_price, gamma_flip_price, gamma_flip_method, updated_at
            FROM stock_weekly_gex WHERE stock_ticker_id=@tickerId AND expiration_date>UTC_DATE()
            ORDER BY expiration_date ASC", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        var items = new List<object>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new
                {
                    expirationDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    expirationType = reader.GetString(1),
                    netExposure = NullableDecimal(reader, 2),
                    callExposure = NullableDecimal(reader, 3),
                    putExposure = NullableDecimal(reader, 4),
                    callWallPrice = NullableDecimal(reader, 5),
                    putWallPrice = NullableDecimal(reader, 6),
                    gammaFlipPrice = NullableDecimal(reader, 7),
                    gammaFlipMethod = reader.IsDBNull(8) ? null : reader.GetString(8),
                    analysisDate = reader.GetDateTime(9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                });
            }
        }
        return Ok(items);
    }

    [AllowAnonymous]
    [HttpGet("snapshot/{country}/{market}/{symbol}")]
    public async Task<IActionResult> LatestSnapshot(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        using var command = new MySqlCommand(@"
            SELECT d.trading_date, d.open_price, d.close_price,
                (SELECT p.close_price FROM stock_daily_ohlc p
                 WHERE p.stock_ticker_id=d.stock_ticker_id AND p.trading_date<d.trading_date
                 ORDER BY p.trading_date DESC LIMIT 1) AS previous_close
            FROM stock_daily_ohlc d WHERE d.stock_ticker_id=@tickerId
            ORDER BY d.trading_date DESC LIMIT 1", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Ok(new { latestCloseDate = (string?)null, openPrice = (decimal?)null, closePrice = (decimal?)null, previousClose = (decimal?)null });
        return Ok(new
        {
            latestCloseDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            openPrice = decimal.Round(reader.GetDecimal(1), 3, MidpointRounding.AwayFromZero),
            closePrice = decimal.Round(reader.GetDecimal(2), 3, MidpointRounding.AwayFromZero),
            previousClose = NullableDecimal(reader, 3)
        });
    }

    [AllowAnonymous]
    [HttpGet("pine-status/{country}/{market}/{symbol}")]
    public async Task<IActionResult> PineStatus(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        using var command = new MySqlCommand(@"SELECT ps.created_date,
                (ps.script_compressed IS NOT NULL) AS has_structure,
                (ps.script_labels IS NOT NULL) AS has_labels,
                EXISTS(SELECT 1 FROM stock_pine_support_resistance sr
                    WHERE sr.pine_script_id=ps.pine_script_id
                      AND UPPER(sr.level_name) NOT LIKE '%GEX%'
                      AND UPPER(sr.level_name) NOT LIKE '%WALL%') AS has_levels
            FROM stock_pine_script ps WHERE ps.stock_ticker_id=@tickerId
            ORDER BY ps.pine_script_id DESC LIMIT 1", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return Ok(new { hasPineScript = false, hasLabels = false, hasPriceLevels = false, createdDate = (string?)null });
        return Ok(new
        {
            hasPineScript = reader.GetBoolean(1),
            hasLabels = reader.GetBoolean(2),
            hasPriceLevels = reader.GetBoolean(3),
            createdDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        });
    }

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("pine-scripts/{country}/{market}/{symbol}")]
    public async Task<IActionResult> LatestPineScripts(string country, string market, string symbol,
        CancellationToken cancellationToken)
    {
        if (!ValidListingParts(country, market, symbol)) return BadRequest();
        if (User.Identity?.IsAuthenticated != true && GuestInstrumentAccess.GetTicket(HttpContext, settings) is not { IsCrawler: false }) return Unauthorized();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var ticker = await ResolveTickerAsync(country, market, symbol, connection, cancellationToken);
        if (ticker == null) return NotFound();
        var access = await GuestInstrumentAccess.CheckRequestAsync(HttpContext, settings, connection, ticker.Id, cancellationToken, allowCrawler: false);
        if (access == null || !access.Found) return Unauthorized();
        if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
        using var command = new MySqlCommand(@"
            SELECT pine_script_id, created_date,
                CAST(UNCOMPRESS(script_compressed) AS CHAR CHARACTER SET utf8mb4) AS structure_script,
                CAST(UNCOMPRESS(script_labels) AS CHAR CHARACTER SET utf8mb4) AS label_script
            FROM stock_pine_script WHERE stock_ticker_id=@tickerId
            ORDER BY pine_script_id DESC LIMIT 1", connection);
        command.Parameters.AddWithValue("@tickerId", ticker.Id);
        long pineScriptId;
        string createdDate;
        string? structure;
        string? labels;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return NotFound();
            pineScriptId = reader.GetInt64(0);
            createdDate = reader.GetDateTime(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            structure = reader.IsDBNull(2) ? null : reader.GetString(2);
            labels = reader.IsDBNull(3) ? null : reader.GetString(3);
        }
        if (string.IsNullOrWhiteSpace(structure)) return StatusCode(422, "The latest Pine structure script could not be decompressed.");

        using var gexCommand = new MySqlCommand(@"SELECT put_wall_price, call_wall_price
            FROM stock_weekly_gex
            WHERE stock_ticker_id=@tickerId AND expiration_date>UTC_DATE()
            ORDER BY expiration_date ASC LIMIT 1", connection);
        gexCommand.Parameters.AddWithValue("@tickerId", ticker.Id);
        decimal? latestPutWall = null;
        decimal? latestCallWall = null;
        using (var gexReader = await gexCommand.ExecuteReaderAsync(cancellationToken))
        {
            if (await gexReader.ReadAsync(cancellationToken))
            {
                latestPutWall = gexReader.IsDBNull(0) ? null : gexReader.GetDecimal(0);
                latestCallWall = gexReader.IsDBNull(1) ? null : gexReader.GetDecimal(1);
            }
        }

        var structureBuilder = new StringBuilder(structure);
        var labelBuilder = labels == null ? null : new StringBuilder(labels);
        if (latestPutWall.HasValue)
        {
            ReplacePineFloat(structureBuilder, "PUT_WALL", latestPutWall.Value);
            if (labelBuilder != null) ReplacePineLabelPrice(labelBuilder, "Put", latestPutWall.Value);
        }
        if (latestCallWall.HasValue)
        {
            ReplacePineFloat(structureBuilder, "CALL_WALL", latestCallWall.Value);
            if (labelBuilder != null) ReplacePineLabelPrice(labelBuilder, "Call", latestCallWall.Value);
        }

        return Ok(new
        {
            pineScriptId,
            createdDate,
            structureScript = structureBuilder.ToString(),
            labelScript = labelBuilder?.ToString()
        });
    }

    private static void ReplacePineFloat(StringBuilder script, string variable, decimal value)
    {
        var pattern = $@"(?im)^([ \t]*(?:(?:const|var)[ \t]+)?float[ \t]+{Regex.Escape(variable)}[ \t]*=[ \t]*)[-+]?(?:\d+(?:\.\d*)?|\.\d+)([ \t]*(?://[^\r\n]*)?)$";
        var match = Regex.Match(script.ToString(), pattern);
        if (!match.Success) return;
        var replacement = match.Groups[1].Value +
            decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture) +
            match.Groups[2].Value;
        script.Remove(match.Index, match.Length).Insert(match.Index, replacement);
    }

    private static void ReplacePineLabelPrice(StringBuilder script, string wall, decimal value)
    {
        var pattern = $@"(?i)(GEX\s+{Regex.Escape(wall)}\s+Wall\s+)[-+]?(?:\d+(?:\.\d*)?|\.\d+)";
        var text = script.ToString();
        var matches = Regex.Matches(text, pattern);
        if (matches.Count == 0) return;
        var formatted = decimal.Round(value, 2, MidpointRounding.AwayFromZero)
            .ToString("0.00", CultureInfo.InvariantCulture);
        // Reverse-order edits preserve original match positions throughout the script.
        for (var index = matches.Count - 1; index >= 0; index--)
        {
            var match = matches[index];
            script.Remove(match.Index, match.Length)
                .Insert(match.Index, match.Groups[1].Value + formatted);
        }
    }

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("pattern")]
    public async Task<IActionResult> Pattern(
        [FromQuery] string? name,
        [FromQuery] string? country,
        [FromQuery] string? market,
        [FromQuery] string? symbol,
        [FromQuery] bool preview = false,
        CancellationToken cancellationToken = default)
    {
        var hasListing = !string.IsNullOrWhiteSpace(country) ||
                         !string.IsNullOrWhiteSpace(market) ||
                         !string.IsNullOrWhiteSpace(symbol);
        if (hasListing)
        {
            if (!ValidListingParts(country ?? "", market ?? "", symbol ?? "")) return BadRequest();
            using var connection = NewConnection();
            await connection.OpenAsync(cancellationToken);
            var ticker = await ResolveTickerAsync(country!, market!, symbol!, connection, cancellationToken);
            if (ticker == null) return NotFound();

            if (!preview)
            {
                var access = await GuestInstrumentAccess.CheckRequestAsync(HttpContext, settings, connection, ticker.Id, cancellationToken);
                if (access == null || !access.Found) return Unauthorized();
                if (!access.Allowed) return StatusCode(StatusCodes.Status429TooManyRequests, access);
            }

            var result = await ReadInstrumentPatternsAsync(connection, ticker.Id, cancellationToken);
            if (preview)
                return Ok(new
                {
                    result.HasLatestScript,
                    result.HasFutureGex,
                    result.GexExpirationDate,
                    totalCount = result.Patterns.Count,
                    // A preview remains public, but individual pattern identities are metered.
                    patterns = Array.Empty<object>()
                });
            return Ok(result);
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            // Pattern group pages expose instrument-level research data and are
            // intentionally available only to authenticated API clients.
            if (CurrentUserUtil.CurrentUsername(User) == null) return Unauthorized();
            var definition = PricePatternCatalog.Find(name);
            if (definition == null) return NotFound();
            using var connection = NewConnection();
            await connection.OpenAsync(cancellationToken);
            var instruments = await ReadPatternInstrumentsAsync(connection, definition, cancellationToken);
            return Ok(new
            {
                pattern = new { definition.Key, definition.Slug, definition.Name, definition.Category, definition.Tone },
                count = instruments.Count,
                instruments
            });
        }

        using (var connection = NewConnection())
        {
            await connection.OpenAsync(cancellationToken);
            return Ok(await ReadPatternSummaryAsync(connection, cancellationToken));
        }
    }

    [Authorize]
    [HttpGet("pattern/{name}")]
    public async Task<IActionResult> PatternGroup(string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) return BadRequest();
        var username = CurrentUserUtil.CurrentUsername(User);
        if (username == null) return Unauthorized();
        var definition = PricePatternCatalog.Find(name);
        if (definition == null) return NotFound();

        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        var instruments = await ReadPatternInstrumentsAsync(connection, definition, cancellationToken);
        return Ok(new
        {
            pattern = new { definition.Key, definition.Slug, definition.Name, definition.Category, definition.Tone },
            count = instruments.Count,
            instruments
        });
    }

    private sealed record ActivePattern(
        string Key, string Slug, string Name, string Category, string Tone, bool IsGexDerived);

    private sealed record InstrumentPatternResult(
        bool HasLatestScript, bool HasFutureGex, string? ScriptDate, string? LatestCloseDate,
        decimal? LatestClose, string? GexExpirationDate, List<ActivePattern> Patterns);

    private async Task<InstrumentPatternResult> ReadInstrumentPatternsAsync(
        MySqlConnection connection, long tickerId, CancellationToken cancellationToken)
    {
        var active = new List<ActivePattern>();
        bool hasScript = false;
        string? scriptDate = null;
        var columns = PricePatternCatalog.All.Where(x => x.SqlColumn != null).Select(x => x.SqlColumn).ToArray();
        using (var command = new MySqlCommand($@"
            SELECT ps.created_date, {string.Join(", ", columns.Select(x => "COALESCE(pp.`" + x + "`,0)"))}
            FROM stock_pine_script ps
            LEFT JOIN pine_script_patterns pp ON pp.pine_script_id=ps.pine_script_id
            WHERE ps.stock_ticker_id=@tickerId
            ORDER BY ps.pine_script_id DESC LIMIT 1", connection))
        {
            command.Parameters.AddWithValue("@tickerId", tickerId);
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                hasScript = true;
                scriptDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                for (var i = 0; i < columns.Length; i++)
                {
                    if (!reader.GetBoolean(i + 1)) continue;
                    var definition = PricePatternCatalog.All.First(x => x.SqlColumn == columns[i]);
                    active.Add(ToActivePattern(definition));
                }
            }
        }

        string? closeDate = null;
        decimal? close = null;
        using (var closeCommand = new MySqlCommand(@"SELECT trading_date, close_price
            FROM stock_daily_ohlc WHERE stock_ticker_id=@tickerId
            ORDER BY trading_date DESC LIMIT 1", connection))
        {
            closeCommand.Parameters.AddWithValue("@tickerId", tickerId);
            using var reader = await closeCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                closeDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                close = reader.GetDecimal(1);
            }
        }

        string? expirationDate = null;
        decimal? putWall = null;
        decimal? callWall = null;
        using (var gexCommand = new MySqlCommand(@"SELECT expiration_date, put_wall_price, call_wall_price
            FROM stock_weekly_gex WHERE stock_ticker_id=@tickerId AND expiration_date>UTC_DATE()
            ORDER BY expiration_date ASC LIMIT 1", connection))
        {
            gexCommand.Parameters.AddWithValue("@tickerId", tickerId);
            using var reader = await gexCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                expirationDate = reader.GetDateTime(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                putWall = reader.IsDBNull(1) ? null : reader.GetDecimal(1);
                callWall = reader.IsDBNull(2) ? null : reader.GetDecimal(2);
            }
        }

        // GEX-derived flags are displayed only alongside a latest Pine analysis.
        if (hasScript && close.HasValue && expirationDate != null)
        {
            if (putWall.HasValue && close.Value < putWall.Value)
                active.Add(ToActivePattern(PricePatternCatalog.Find("price_below_put_wall")!));
            if (callWall.HasValue && close.Value > callWall.Value)
                active.Add(ToActivePattern(PricePatternCatalog.Find("price_above_call_wall")!));
        }

        return new InstrumentPatternResult(hasScript, expirationDate != null, scriptDate,
            closeDate, close, expirationDate, active);
    }

    private static ActivePattern ToActivePattern(PricePatternDefinition definition) =>
        new(definition.Key, definition.Slug, definition.Name, definition.Category, definition.Tone, definition.IsGexDerived);


    private async Task<object> ReadPatternSummaryAsync(
        MySqlConnection connection,
        CancellationToken cancellationToken)
    {
        var definitions = PricePatternCatalog.All
            .Where(x => x.SqlColumn != null)
            .ToArray();

        // Build conditional aggregation expressions.
        // SqlColumn comes from the internal pattern catalog.
        var patternExpressions = definitions
            .Select((definition, index) =>
            {
                var column = definition.SqlColumn!.Replace("`", "``");

                return $@"
                COUNT(DISTINCT CASE
                    WHEN pp.`{column}` = 1
                    THEN ls.stock_ticker_id
                END) AS pattern_{index}";
            })
            .ToList();

        var activePredicates = definitions.Length == 0
            ? "FALSE"
            : string.Join(" OR ", definitions.Select(x =>
            {
                var column = x.SqlColumn!.Replace("`", "``");
                return $"pp.`{column}` = 1";
            }));

        var aggregateExpressions = new List<string>();

        aggregateExpressions.AddRange(patternExpressions);

        // GEX pattern counts.
        aggregateExpressions.Add(@"
        COUNT(DISTINCT CASE
            WHEN t.stock_ticker_id IS NOT NULL
             AND g.put_wall_price IS NOT NULL
             AND d.close_price < g.put_wall_price
            THEN t.stock_ticker_id
        END) AS price_below_put_wall");

        aggregateExpressions.Add(@"
        COUNT(DISTINCT CASE
            WHEN t.stock_ticker_id IS NOT NULL
             AND g.call_wall_price IS NOT NULL
             AND d.close_price > g.call_wall_price
            THEN t.stock_ticker_id
        END) AS price_above_call_wall");

        // Total unique instruments with at least one identified pattern.
        aggregateExpressions.Add($@"
        COUNT(DISTINCT CASE
            WHEN t.stock_ticker_id IS NOT NULL
             AND (
                    ({activePredicates})
                    OR (
                        g.put_wall_price IS NOT NULL
                        AND d.close_price < g.put_wall_price
                    )
                    OR (
                        g.call_wall_price IS NOT NULL
                        AND d.close_price > g.call_wall_price
                    )
                 )
            THEN t.stock_ticker_id
        END) AS total_instruments");

        var sql = $@"
        WITH latest_scripts AS (
            SELECT
                stock_ticker_id,
                MAX(pine_script_id) AS pine_script_id
            FROM stock_pine_script
            GROUP BY stock_ticker_id
        )

        SELECT
            {string.Join("," + Environment.NewLine, aggregateExpressions)}

        FROM latest_scripts ls

        LEFT JOIN stock_ticker t
            ON t.stock_ticker_id = ls.stock_ticker_id

        LEFT JOIN pine_script_patterns pp
            ON pp.pine_script_id = ls.pine_script_id

        LEFT JOIN stock_daily_ohlc d
            ON d.stock_ticker_id = ls.stock_ticker_id
           AND d.trading_date = (
                SELECT MAX(d2.trading_date)
                FROM stock_daily_ohlc d2
                WHERE d2.stock_ticker_id = ls.stock_ticker_id
           )

        LEFT JOIN stock_weekly_gex g
            ON g.stock_ticker_id = ls.stock_ticker_id
           AND g.expiration_date = (
                SELECT MIN(g2.expiration_date)
                FROM stock_weekly_gex g2
                WHERE g2.stock_ticker_id = ls.stock_ticker_id
                  AND g2.expiration_date > UTC_DATE()
           );
    ";

        var counts = new Dictionary<string, int>(
            StringComparer.OrdinalIgnoreCase);

        int totalInstruments = 0;

        using (var command = new MySqlCommand(sql, connection))
        using (var reader = await command.ExecuteReaderAsync(
            cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                // Regular pattern counts.
                for (var i = 0; i < definitions.Length; i++)
                {
                    counts[definitions[i].Key] =
                        Convert.ToInt32(
                            reader.GetValue(i),
                            CultureInfo.InvariantCulture);
                }

                // GEX-derived pattern counts.
                counts["price_below_put_wall"] =
                    Convert.ToInt32(
                        reader.GetValue(definitions.Length),
                        CultureInfo.InvariantCulture);

                counts["price_above_call_wall"] =
                    Convert.ToInt32(
                        reader.GetValue(definitions.Length + 1),
                        CultureInfo.InvariantCulture);

                totalInstruments =
                    Convert.ToInt32(
                        reader.GetValue(definitions.Length + 2),
                        CultureInfo.InvariantCulture);
            }
        }

        var patterns = PricePatternCatalog.All.Select(definition => new
        {
            definition.Key,
            definition.Slug,
            definition.Name,
            definition.Category,
            definition.Tone,
            definition.IsGexDerived,

            count = counts.TryGetValue(
                definition.Key,
                out var count)
                    ? count
                    : 0

        }).ToArray();

        var total = patterns.Sum(x => x.count);

        return new
        {
            totalIdentifiedPatterns = total,
            totalInstruments,
            patterns
        };
    }



    private async Task<List<object>> ReadPatternInstrumentsAsync(
        MySqlConnection connection,
        PricePatternDefinition definition,
        CancellationToken cancellationToken)
    {
        string sql;

        // Latest script per ticker.
        const string latestScriptsCte = @"
        WITH latest_scripts AS (
            SELECT
                stock_ticker_id,
                MAX(pine_script_id) AS pine_script_id
            FROM stock_pine_script
            GROUP BY stock_ticker_id
        )
    ";

        if (definition.SqlColumn != null)
        {
            // SQL identifiers cannot be parameterized.
            // SqlColumn must originate from the trusted pattern catalog.
            var column = "`" + definition.SqlColumn.Replace("`", "``") + "`";

            sql = latestScriptsCte + $@"
            SELECT
                t.ticker_symbol,
                t.exchange_code,
                t.country_code,
                COALESCE(t.entity_name, t.ticker_symbol) AS instrument_name,
                latest.close_price AS latest_close,
                latest.trading_date AS latest_close_date

            FROM stock_ticker t

            INNER JOIN latest_scripts ls
                ON ls.stock_ticker_id = t.stock_ticker_id

            INNER JOIN pine_script_patterns pp
                ON pp.pine_script_id = ls.pine_script_id

            LEFT JOIN LATERAL (
                SELECT
                    d.close_price,
                    d.trading_date
                FROM stock_daily_ohlc d
                WHERE d.stock_ticker_id = t.stock_ticker_id
                ORDER BY d.trading_date DESC
                LIMIT 1
            ) AS latest ON TRUE

            WHERE pp.{column} = 1

            ORDER BY
                instrument_name,
                t.ticker_symbol,
                t.exchange_code,
                t.country_code;
        ";
        }
        else
        {
            // Only supported GEX-derived patterns.
            var condition = definition.Key switch
            {
                "price_below_put_wall" =>
                    "g.put_wall_price IS NOT NULL AND latest.close_price < g.put_wall_price",

                "price_above_call_wall" =>
                    "g.call_wall_price IS NOT NULL AND latest.close_price > g.call_wall_price",

                _ => throw new ArgumentException(
                    $"Unsupported GEX pattern: {definition.Key}",
                    nameof(definition))
            };

            sql = latestScriptsCte + $@"
            SELECT
                t.ticker_symbol,
                t.exchange_code,
                t.country_code,
                COALESCE(t.entity_name, t.ticker_symbol) AS instrument_name,
                latest.close_price AS latest_close,
                latest.trading_date AS latest_close_date

            FROM stock_ticker t

            INNER JOIN latest_scripts ls
                ON ls.stock_ticker_id = t.stock_ticker_id

            INNER JOIN LATERAL (
                SELECT
                    d.close_price,
                    d.trading_date
                FROM stock_daily_ohlc d
                WHERE d.stock_ticker_id = t.stock_ticker_id
                ORDER BY d.trading_date DESC
                LIMIT 1
            ) AS latest ON TRUE

            INNER JOIN LATERAL (
                SELECT
                    g.put_wall_price,
                    g.call_wall_price
                FROM stock_weekly_gex g
                WHERE g.stock_ticker_id = t.stock_ticker_id
                  AND g.expiration_date > UTC_DATE()
                ORDER BY g.expiration_date ASC
                LIMIT 1
            ) AS g ON TRUE

            WHERE {condition}

            ORDER BY
                instrument_name,
                t.ticker_symbol,
                t.exchange_code,
                t.country_code;
        ";
        }

        var items = new List<object>();

        using var command = new MySqlCommand(sql, connection);

        using var reader = await command.ExecuteReaderAsync(
            cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new
            {
                symbol = reader.GetString(0),
                exchange = reader.GetString(1),
                countryCode = reader.GetString(2),
                name = reader.GetString(3),

                latestClose = reader.IsDBNull(4)
                    ? (decimal?)null
                    : decimal.Round(
                        reader.GetDecimal(4),
                        3,
                        MidpointRounding.AwayFromZero),

                latestCloseDate = reader.IsDBNull(5)
                    ? null
                    : reader.GetDateTime(5).ToString(
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture)
            });
        }

        return items;
    }


    [Authorize]
    [HttpGet("beta-waitlist/status")]
    public async Task<IActionResult> BetaWaitlistStatus(CancellationToken cancellationToken)
    {
        var username = apiplatform.Utils.CurrentUserUtil.CurrentUsername(User);
        if (username == null) return Unauthorized();
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand(@"SELECT contact_consent, contact_consent_at, beta_enabled
            FROM instrument_beta_waitlist WHERE username=@username LIMIT 1", connection);
        command.Parameters.AddWithValue("@username", username);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return Ok(new { joined = false, betaEnabled = false, contactConsentAt = (string?)null });
        return Ok(new
        {
            joined = reader.GetBoolean(0),
            betaEnabled = reader.GetBoolean(2),
            contactConsentAt = reader.IsDBNull(1) ? null : reader.GetDateTime(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
        });
    }

    public sealed record BetaWaitlistRequest(bool AcceptContact);

    [Authorize]
    [HttpPost("beta-waitlist")]
    public async Task<IActionResult> JoinBetaWaitlist(BetaWaitlistRequest request,
        CancellationToken cancellationToken)
    {
        var username = apiplatform.Utils.CurrentUserUtil.CurrentUsername(User);
        if (username == null) return Unauthorized();
        if (!request.AcceptContact) return BadRequest("Explicit consent to be contacted is required.");
        using var connection = NewConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = new MySqlCommand(@"
            INSERT INTO instrument_beta_waitlist
                (username, email, contact_consent, contact_consent_at, beta_enabled, created_at, updated_at)
            SELECT username, email, 1, UTC_TIMESTAMP(), 0, UTC_TIMESTAMP(), UTC_TIMESTAMP()
            FROM users WHERE username=@username
            ON DUPLICATE KEY UPDATE
                email=VALUES(email), contact_consent=1,
                contact_consent_at=COALESCE(contact_consent_at, UTC_TIMESTAMP()),
                updated_at=UTC_TIMESTAMP()", connection);
        command.Parameters.AddWithValue("@username", username);
        await command.ExecuteNonQueryAsync(cancellationToken);
        using var statusCommand = new MySqlCommand(@"SELECT beta_enabled FROM instrument_beta_waitlist
            WHERE username=@username LIMIT 1", connection);
        statusCommand.Parameters.AddWithValue("@username", username);
        var betaEnabled = await statusCommand.ExecuteScalarAsync(cancellationToken);
        if (betaEnabled == null || betaEnabled == DBNull.Value) return NotFound();
        return Ok(new { joined = true, betaEnabled = Convert.ToBoolean(betaEnabled, CultureInfo.InvariantCulture), message = "You have joined the instrument beta waitlist." });
    }

    private static bool ValidListingParts(string country, string market, string symbol) =>
        !string.IsNullOrWhiteSpace(country) && country.Length == 2 &&
        !string.IsNullOrWhiteSpace(market) && market.Length <= 32 &&
        !string.IsNullOrWhiteSpace(symbol) && symbol.Length <= 32;

    private static string? DateText(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : Convert.ToDateTime(reader.GetValue(ordinal), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal? NullableDecimal(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : decimal.Round(
            Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture), 3, MidpointRounding.AwayFromZero);

    private static System.Text.Json.JsonElement NumericJson(DbDataReader reader, int ordinal)
    {
        var numeric = decimal.Round(Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture),
            3, MidpointRounding.AwayFromZero);
        var raw = numeric.ToString("0.000", CultureInfo.InvariantCulture);
        using var document = System.Text.Json.JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

}

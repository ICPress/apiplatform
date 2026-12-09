using apiplatform.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySql.Data.MySqlClient;
using Platform.Valuation;
namespace apiplatform.Controllers;

[ApiController]
[Route("Instrument/valuation")]
[Route("archived/Instrument/valuation")]
public sealed class ValuationController(ServerSettings settings):ControllerBase
{
    async Task<(MySqlConnection Connection,long Id,IActionResult? Error)> Open(string country,string market,string symbol,CancellationToken ct)
    {
        var c=new MySqlConnection(settings.MysqlConnectionStoryPop);await c.OpenAsync(ct);
        var table=Request.Path.StartsWithSegments("/archived")?"stock_ticker_archived":"stock_ticker";
        using var q=new MySqlCommand($"SELECT stock_ticker_id FROM {table} WHERE country_code=@c AND exchange_code=@m AND ticker_symbol=@s ORDER BY stock_ticker_id DESC LIMIT 1",c);
        q.Parameters.AddWithValue("@c",country);q.Parameters.AddWithValue("@m",market);q.Parameters.AddWithValue("@s",symbol);
        var value=await q.ExecuteScalarAsync(ct);
        if(value is null or DBNull)return(c,0,NotFound());
        var id=Convert.ToInt64(value);var access=await GuestInstrumentAccess.CheckRequestAsync(HttpContext,settings,c,id,ct,allowCrawler:false);
        return(c,id,access is null||!access.Found?Unauthorized():!access.Allowed?StatusCode(429,access):null);
    }
    [AllowAnonymous,HttpGet("{country}/{market}/{symbol}")]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(string country,string market,string symbol,long? reportId=null,CancellationToken cancellationToken=default)
    {
        var opened=await Open(country,market,symbol,cancellationToken);await using var c=opened.Connection;if(opened.Error is not null)return opened.Error;
        var data=await new ValuationStore(c).Dashboard(opened.Id,reportId);
        return data is null?NotFound(new{code="VALUATION_PENDING",message="Financial data is currently incomplete, so no fair value estimate can be produced yet."}):Ok(data);
    }
    [AllowAnonymous,HttpGet("{country}/{market}/{symbol}/fundamental-model-availability")]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> FundamentalModelAvailability(string country,string market,string symbol,CancellationToken cancellationToken)
    {
        var opened=await Open(country,market,symbol,cancellationToken);await using var c=opened.Connection;if(opened.Error is not null)return opened.Error;
        return Ok(new{available=await new ValuationStore(c).HasReproducibleModels(opened.Id)});
    }
    [Authorize,HttpGet("{country}/{market}/{symbol}/fundamental-model")]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> FundamentalModel(string country,string market,string symbol,CancellationToken cancellationToken)
    {
        var opened=await Open(country,market,symbol,cancellationToken);await using var c=opened.Connection;if(opened.Error is not null)return opened.Error;
        return Content(await FundamentalModelExport.Build(c,opened.Id),"text/tab-separated-values",System.Text.Encoding.UTF8);
    }
    [AllowAnonymous,HttpPost("{country}/{market}/{symbol}/scenario")]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> Scenario(string country,string market,string symbol,[FromBody]ScenarioRequest request,CancellationToken cancellationToken)
    {
        if(request.Overrides.Count>48)return BadRequest();
        var opened=await Open(country,market,symbol,cancellationToken);await using var c=opened.Connection;if(opened.Error is not null)return opened.Error;
        var store=new ValuationStore(c);var dashboard=await store.Dashboard(opened.Id,request.ReportId);if(dashboard is null)return NotFound();
        var allowed=dashboard.Focus.Assumptions.Where(a=>a.Editable).Select(a=>a.AssumptionKey).ToHashSet();
        if(request.Overrides.Keys.Any(k=>!allowed.Contains(k)))return BadRequest("Only displayed formula inputs can be changed.");
        try
        {
            var x=ValuationEngine.Scenario(dashboard.Focus.Inputs,request.Overrides);var s=dashboard.Focus.Snapshot;
            var result=new ValuationEngine().Calculate(new(){StockTickerId=s.StockTickerId,TickerSymbol=s.TickerSymbol,EntityName=s.EntityName,CountryCode=s.CountryCode,ExchangeCode=s.ExchangeCode,GroupId=s.GroupId,GroupName=s.GroupName,IsArchived=s.IsArchived},new(){ReportId=s.ReportId,StockTickerId=s.StockTickerId,PeriodType=s.PeriodType,FiscalYear=s.FiscalYear,FiscalQuarter=s.FiscalQuarter,PeriodStartDate=s.PeriodStartDate,PeriodEndDate=s.PeriodEndDate,FiledDate=s.FiledDate},x,dashboard.Model,dashboard.Peers.Select(p=>p.Inputs).ToList(),s.ShareBasisDate);
            await store.Decorate(result,dashboard.Model,dashboard.Peers.Select(p=>p.Inputs).ToList());return Ok(result);
        }
        catch(ArgumentException e){return BadRequest(e.Message);}
    }
}

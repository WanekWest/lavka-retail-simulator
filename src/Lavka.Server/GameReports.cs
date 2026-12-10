using Lavka.Contracts;
using Lavka.Server.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace Lavka.Server;

public sealed partial class GameSession
{
    private sealed record Fence(Guid Id, Guid Scope, Guid Epoch, long Operations, long Demand, long Days,
        long TimeMs, long DetailedSince, bool FinancialOnly);
    private readonly Dictionary<Guid, Fence> views = [];
    private readonly Queue<Guid> viewOrder = new();

    private static async Task<SqliteTransaction> BeginReadAsync(GameDatabase db, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var tx = connection.BeginTransaction(deferred: true);
        try
        {
            await db.Database.UseTransactionAsync(tx, ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    private async Task<Fence> ReadFenceAsync(GameDatabase db, Guid scope, ReportQueryDto q, CancellationToken ct, bool report = false)
    {
        Guid epoch;
        long gameTime, since;
        if (scope == Guid.Empty)
        {
            var save = await db.Saves.AsNoTracking().SingleAsync(ct);
            epoch = Read<SaveClock>(save.Clock).Epoch;
            gameTime = Read<Lavka.Domain.GameState>(save.World).GameTimeMilliseconds;
            since = await db.Settings.Select(x => x.DemandSince).SingleAsync(ct);
        }
        else
        {
            var run = await db.Scenarios.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scope, ct)
                ?? throw new ApiFailure(404,"scenario","Учебная копия не найдена.");
            epoch = scope; gameTime = Read<ScenarioDto>(run.Meta).CurrentGameTimeMilliseconds; since = run.DemandSince;
        }
        if (q.Epoch is { } expected && epoch!=expected) throw Conflict("epoch","Другое поколение сохранения. Обновите срез.");
        if (q.Snapshot < 0 || q.FromDay <= 0 || q.ToDay <= 0 || q.FromDay > q.ToDay)
            throw Bad("filter","Проверьте дни и границу среза.");
        if (q.StoreId is not (null or "" or "home" or "station")) throw Bad("store","Точка не найдена.");
        if (q.ViewId is { } id)
        {
            lock (views)
            {
                if (!views.TryGetValue(id,out var prior) || prior.Epoch!=epoch || prior.Scope!=scope ||
                    (q.Snapshot.HasValue && q.Snapshot!=prior.Operations))
                    throw Conflict("view","Истёк или изменился срез. Обновите данные.");
                if (report && prior.FinancialOnly) throw UnpinnedReport();
                return prior;
            }
        }
        var entries = db.History.AsNoTracking().Where(x=>x.Scope==scope);
        var ops = entries.Where(x=>x.Stream=="op");
        var last = await ops.MaxAsync(x=>(long?)x.Seq,ct) ?? 0;
        var upper = Math.Min(q.Snapshot??last,last);
        bool financialOnly = q.Snapshot.HasValue;
        if (report && financialOnly) throw UnpinnedReport();
        var demand = await entries.Where(x=>x.Stream=="demand" && x.TimeMs<=gameTime).MaxAsync(x=>(long?)x.Seq,ct) ?? 0;
        var days = await entries.Where(x=>x.Stream=="day" && x.TimeMs<=gameTime).MaxAsync(x=>(long?)x.Seq,ct) ?? 0;
        var f = new Fence(Guid.NewGuid(),scope,epoch,upper,demand,days,gameTime,since,financialOnly);
        lock(views)
        {
            views.Add(f.Id,f); viewOrder.Enqueue(f.Id);
            if(viewOrder.Count>1024) views.Remove(viewOrder.Dequeue());
        }
        return f;
    }

    private static ApiFailure UnpinnedReport() => Conflict("view", "Для отчёта нужен согласованный срез. Обновите данные.");

    private static IQueryable<HistoryRow> Filter(IQueryable<HistoryRow> rows, ReportQueryDto q)
    {
        if(!string.IsNullOrWhiteSpace(q.StoreId)) rows=rows.Where(x=>x.Site==q.StoreId);
        if(q.FromDay is int from) rows=rows.Where(x=>x.Day>=from);
        if(q.ToDay is int to) rows=rows.Where(x=>x.Day<=to);
        if(!string.IsNullOrEmpty(q.Type)) rows=rows.Where(x=>x.Kind==q.Type);
        if(!string.IsNullOrEmpty(q.ProductId)) rows=rows.Where(x=>x.Sku==q.ProductId);
        if(!string.IsNullOrWhiteSpace(q.Q))
        {
            var needle=q.Q.Trim().ToLowerInvariant();
            rows=rows.Where(x=>x.SearchText.Contains(needle));
        }
        return rows;
    }

    private sealed record Totals(int Count,long Cash,long Revenue,long Profit);
    private static async Task<Totals> Aggregate(IQueryable<HistoryRow> rows,CancellationToken ct) =>
        await rows.GroupBy(_=>1).Select(g=>new Totals(g.Count(),g.Sum(x=>x.Cash),g.Sum(x=>x.Revenue),g.Sum(x=>x.Profit)))
            .SingleOrDefaultAsync(ct) ?? new(0,0,0,0);

    public async Task<OperationPageDto> OperationsAsync(Guid scope,ReportQueryDto query,long? before,Guid? related,CancellationToken ct)
    {
        if(before<0) throw Bad("filter","Отрицательный курсор.");
        await using var db=await databases.CreateDbContextAsync(ct);
        await using var tx=await BeginReadAsync(db,ct);
        var f=await ReadFenceAsync(db,scope,query,ct);
        var rows=Filter(db.History.AsNoTracking().Where(x=>x.Scope==scope&&x.Stream=="op"&&x.Seq<=f.Operations),query);
        if(related.HasValue) rows=rows.Where(x=>x.Related==related);
        var totals=await Aggregate(rows,ct);
        if(before.HasValue) rows=rows.Where(x=>x.Seq<before.Value);
        var page=await rows.OrderByDescending(x=>x.Seq).Take(51).Select(x=>x.Json).ToListAsync(ct);
        var items=page.Take(50).Select(Read<OperationDto>).ToArray();
        return new(items,f.Operations,page.Count>50?items[^1].Sequence:null,totals.Count,totals.Cash,totals.Revenue,
            totals.Profit,f.Epoch,scope==Guid.Empty?null:scope.ToString(),f.Id);
    }

    public Task<IReadOnlyList<ProductDto>> StockAsync(string storeId,string? q,CancellationToken ct) =>
        Exclusive(()=>
        {
            var store=engine.SnapshotStores(current.World).SingleOrDefault(s=>s.Id==storeId)
                ?? throw Bad("store","Точка не найдена.");
            return Task.FromResult<IReadOnlyList<ProductDto>>(store.Products.Where(p=>string.IsNullOrWhiteSpace(q)
                || p.Name.Contains(q.Trim(),StringComparison.OrdinalIgnoreCase)
                || p.Id.Contains(q.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray());
        },ct);

    public Task<MoneyPreviewDto> MoneyAsync(MoneyPreviewRequestDto r,CancellationToken ct)=>Exclusive(async ()=>
    {
        await ReadyForCommandAsync(ct);
        return engine.PreviewMoney(current.World,r) with { CommandVersion=current.Clock.CommandVersion };
    },ct);

    private async Task<(List<T> Items,long Cut,long? Next,int Total, Guid Epoch)> SignalPage<T>(
        string stream,string? site,string? sku,long? before,long? snapshot,Guid? expectedEpoch,CancellationToken ct)
    {
        if(before<0 || snapshot<0) throw Bad("filter","Отрицательная граница.");
        await using var db=await databases.CreateDbContextAsync(ct);
        await using var tx=await BeginReadAsync(db,ct);
        var clockJson = await db.Saves.AsNoTracking().Select(s => s.Clock).SingleAsync(ct);
        var epoch = Read<SaveClock>(clockJson).Epoch;
        if ((before.HasValue || snapshot.HasValue || expectedEpoch.HasValue) && expectedEpoch != epoch)
            throw Conflict("epoch", "Обновите историю в текущем поколении сохранения.");
        var rows=db.History.AsNoTracking().Where(x=>x.Scope==Guid.Empty && x.Stream==stream);
        var max=await rows.MaxAsync(x=>(long?)x.Seq,ct)??0;
        var upper=Math.Min(max,snapshot??max);
        rows=rows.Where(x=>x.Seq<=upper);
        if(!string.IsNullOrEmpty(site)) rows=rows.Where(x=>x.Site==site);
        if(!string.IsNullOrEmpty(sku)) rows=rows.Where(x=>x.Sku==sku);
        var count=await rows.CountAsync(ct);
        if(before.HasValue) rows=rows.Where(x=>x.Seq<before.Value);
        var page=await rows.OrderByDescending(x=>x.Seq).Take(51).Select(x=>new {x.Seq,x.Json}).ToListAsync(ct);
        return(page.Take(50).Select(x=>Read<T>(x.Json)).ToList(),upper,page.Count>50?page[49].Seq:null,count,epoch);
    }

    public async Task<RuleDecisionPageDto> RulesAsync(string? storeId,string? productId,long? before,long? snapshot,Guid? epoch,CancellationToken ct)
    {
        var r=await SignalPage<RuleDecisionDto>("rule",storeId,productId,before,snapshot,epoch,ct);
        return new(r.Items,r.Cut,r.Next,r.Total,r.Epoch);
    }

    public async Task<ForecastChangePageDto> ForecastsAsync(string? storeId,string? productId,long? before,long? snapshot,Guid? epoch,CancellationToken ct)
    {
        var r=await SignalPage<ForecastChangeDto>("forecast",storeId,productId,before,snapshot,epoch,ct);
        return new(r.Items,r.Cut,r.Next,r.Total,r.Epoch);
    }

    private sealed class InventoryLine
    {
        public int Opening, Received, Sold, Closing;
        public string Name="";
    }

    public async Task<BusinessReportDto> ReportAsync(Guid scope,ReportQueryDto query,CancellationToken ct)
    {
        await using var db=await databases.CreateDbContextAsync(ct);
        await using var tx=await BeginReadAsync(db,ct);
        var f=await ReadFenceAsync(db,scope,query,ct,report: true);
        var from=query.FromDay??1; var to=query.ToDay??Math.Max(from,checked((int)(f.TimeMs/43_200_000)+1));
        var all=db.History.AsNoTracking().Where(x=>x.Scope==scope&&x.Stream=="op"&&x.Seq<=f.Operations);
        var totals=await Aggregate(Filter(all,query),ct);
        var openCash=new Dictionary<string,long>(); var endCash=new Dictionary<string,long>();
        var stocks=new Dictionary<(string Site,string Sku),InventoryLine>();
        long cash=0,revenue=0,cogs=0,expenses=0,fitout=0,profit=0,purchases=0,regular=0,arrears=0;
        long withdrawals=0,owner=0,external=0,tin=0,tout=0,odebt=0,edebt=0,owallet=0,ewallet=0;
        await foreach(var json in all.Where(x=>x.Day<=to).OrderBy(x=>x.Seq).Select(x=>x.Json)
                          .AsAsyncEnumerable().WithCancellation(ct))
        {
            var o=Read<OperationDto>(json);
            if(o.TradingDay<from) owallet+=o.WalletDelta;
            ewallet+=o.WalletDelta;
            if(!string.IsNullOrEmpty(query.StoreId)&&o.StoreId!=query.StoreId) continue;
            var opening=o.TradingDay<from;
            endCash[o.StoreId]=o.CashAfter; edebt+=o.DebtDelta;
            if(opening) { openCash[o.StoreId]=o.CashAfter; odebt+=o.DebtDelta; }
            if(o.ProductId is { } sku && (string.IsNullOrEmpty(query.ProductId)||query.ProductId==sku))
            {
                var key=(o.StoreId,sku);
                if(!stocks.TryGetValue(key,out var line)) stocks[key]=line=new();
                line.Name=o.ProductName??sku;
                if(opening) line.Opening+=o.QuantityDelta;
                else if(o.QuantityDelta>0) line.Received+=o.QuantityDelta;
                else if(o.QuantityDelta<0) line.Sold-=o.QuantityDelta;
                if(o.StockAfter is int stock) line.Closing=stock;
            }
            if(opening) continue;
            cash+=o.CashDelta; revenue+=o.RevenueDelta; profit+=o.ProfitDelta;
            switch(o.Type)
            {
                case "sale": cogs+=o.UnitCost>0?checked(-o.QuantityDelta*o.UnitCost):o.RevenueDelta-o.ProfitDelta; break;
                case "operating_expense": expenses-=o.ProfitDelta; break;
                case "upgrade": case "branch-setup": fitout-=o.ProfitDelta; break;
                case "delivery": purchases-=o.CashDelta; break;
                case "arrears_payment":
                    if(o.Source=="recovery") arrears-=o.CashDelta; else regular-=o.CashDelta;
                    break;
                case "withdrawal": withdrawals-=o.CashDelta; break;
                case "owner-contribution": owner+=o.CashDelta; break;
                case "external-contribution": external+=o.CashDelta; break;
                case "transfer-in": tin+=o.CashDelta; break;
                case "transfer-out": tout-=o.CashDelta; break;
            }
        }
        var stockRows=stocks.OrderBy(x=>x.Key.Site).ThenBy(x=>x.Key.Sku).Select(x=>new StockReportDto(x.Key.Site,
            x.Key.Sku,x.Value.Name,x.Value.Opening,x.Value.Received,x.Value.Sold,x.Value.Closing,
            x.Value.Opening+x.Value.Received-x.Value.Sold==x.Value.Closing)).ToArray();
        var demand=db.History.AsNoTracking().Where(x=>x.Scope==scope&&x.Stream=="demand"&&x.Seq<=f.Demand&&x.Day>=from&&x.Day<=to);
        var days=db.History.AsNoTracking().Where(x=>x.Scope==scope&&x.Stream=="day"&&x.Seq<=f.Days&&x.Day>=from&&x.Day<=to);
        if(!string.IsNullOrWhiteSpace(query.StoreId)){demand=demand.Where(x=>x.Site==query.StoreId);days=days.Where(x=>x.Site==query.StoreId);}
        if(!string.IsNullOrWhiteSpace(query.ProductId)) demand=demand.Where(x=>x.Sku==query.ProductId);
        var pending=new Dictionary<Guid,int>();
        int requested=0,sold=0,stockout=0,lost=0,refused=0;
        bool valid=true;
        await foreach(var json in demand.OrderBy(x=>x.Seq).Select(x=>x.Json).AsAsyncEnumerable().WithCancellation(ct))
        {
            var e=Read<DemandEventDto>(json);
            if(e.Type=="price-refused"){refused+=e.Quantity;continue;}
            if(e.Type=="accepted"){requested+=e.Quantity; valid &= pending.TryAdd(e.BasketId,e.Quantity);continue;}
            if(e.Type=="sold") sold+=e.Quantity; else if(e.Type=="stockout") stockout+=e.Quantity; else lost+=e.Quantity;
            var rest=pending.GetValueOrDefault(e.BasketId)-e.Quantity;
            if(rest<=0) pending.Remove(e.BasketId); else pending[e.BasketId]=rest;
            if(rest<0) valid=false;
        }
        var waiting=pending.Values.Sum();
        var coverage=(from-1L)*43_200_000>=f.DetailedSince;
        var cohort=new DemandReportDto(requested,sold,stockout,lost,waiting,refused,
            valid&&requested==sold+stockout+lost+waiting,coverage);
        var daily=(await days.OrderBy(x=>x.Day).ThenBy(x=>x.Site).Select(x=>x.Json).ToListAsync(ct))
            .Select(Read<DayResultDto>).ToArray();
        var start=openCash.Values.Sum(); var end=endCash.Values.Sum();
        return new(f.Epoch,f.Operations,from,to,query.StoreId,start,end,cash,revenue,cogs,expenses,fitout,profit,
            purchases,regular,arrears,withdrawals,owner,external,tin,tout,odebt,edebt,owallet,ewallet,
            start+cash==end,revenue-cogs-expenses-fitout==profit,stockRows,cohort,totals.Count,totals.Cash,
            totals.Revenue,totals.Profit,"Касса и прибыль охватывают точку и период. Поиск, тип и товар ограничивают итоги строк. " +
            "Спрос сгруппирован по созданию корзин, начальный товар входит в поступления. Кошелёк общий для сети.",
            daily,f.DetailedSince,f.Id);
    }
}

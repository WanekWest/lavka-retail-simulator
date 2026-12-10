using System.Diagnostics;
using Lavka.Contracts;
using Lavka.Domain;
using Lavka.Server.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server;

public sealed partial class GameSession
{
    private const long TradingDayMs = 43_200_000;
    private static readonly Guid PreparedSource = Guid.Parse("00000000-0000-4000-8000-000000004815");

    public async Task<IReadOnlyList<ScenarioDto>> ScenarioListAsync(CancellationToken ct)
    {
        await using var db=await databases.CreateDbContextAsync(ct);
        var all=await db.Scenarios.AsNoTracking().Select(s=>s.Meta).ToArrayAsync(ct);
        return all.Select(Read<ScenarioDto>).OrderByDescending(s=>s.CreatedAtUtc).ToArray();
    }

    public async Task<ScenarioDto> ScenarioAsync(Guid id,CancellationToken ct)
    {
        await using var db=await databases.CreateDbContextAsync(ct);
        var meta=await db.Scenarios.AsNoTracking().Where(s=>s.Id==id).Select(s=>s.Meta).SingleOrDefaultAsync(ct);
        return meta is null?throw new ApiFailure(404,"scenario","Учебная копия не найдена."):Read<ScenarioDto>(meta);
    }

    public Task<ScenarioDto> StartScenarioAsync(ScenarioStartDto request,CancellationToken ct)=>Exclusive(async ()=>
    {
        await using var db=await databases.CreateDbContextAsync(ct);
        var payload="scenario:"+Write(request);
        var prior=await ExistingAdmin<ScenarioDto>(db,request.RequestId,payload,ct);
        if(prior is not null) return await ScenarioAsync(prior.Id,ct);
        CheckEpoch(request.ExpectedEpoch);
        if(request.Days is not (7 or 30 or 60) || request.Source is not ("current" or "prepared-network"))
            throw Bad("scenario","Выберите источник и 7, 30 или 60 дней.");
        if(current.Clock.Recovery is not null) throw Conflict("catching_up","Дождитесь расчёта отсутствия.");
        var id=Guid.NewGuid(); var initialScope=Guid.NewGuid();
        string cfg=economyJson; var since=detailedSince; var sourceName=request.Source;
        var srcSave=current.World.SaveId; var srcEpoch=current.Clock.Epoch; var srcRevision=current.Clock.Revision;
        GameState w; Guid? origin;
        if(request.RepeatScenarioId is { } repeated)
        {
            var first=await db.Scenarios.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==repeated,ct)
                ?? throw new ApiFailure(404,"scenario","Исходная копия не найдена.");
            var meta=Read<ScenarioDto>(first.Meta);
            cfg=first.Config; since=first.DemandSince; sourceName=meta.Source;
            srcSave=meta.SourceSaveId; srcEpoch=meta.SourceEpoch; srcRevision=meta.SourceRevision;
            origin=first.InitialScope; w=Read<GameState>(first.InitialWorld);
        }
        else if(request.Source=="prepared-network")
        {
            srcSave=PreparedSource; srcRevision=0; since=0;
            w=engine.CreatePreparedNetwork(PreparedSource,4815); origin=null;
        }
        else { w=Read<GameState>(Write(current.World)); origin=Guid.Empty; }
        w.SaveId=id;
        var start=w.GameTimeMilliseconds;
        var result=new ScenarioDto(id,"queued",sourceName,srcSave,srcEpoch,srcRevision,w.Seed,VersionOf(cfg),
            Hash(cfg),request.Days,start,start,checked(start+request.Days*TradingDayMs),0,0,0,time.GetUtcNow());
        var initial=Write(w);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(origin.HasValue) await History.CopyScope(db,origin.Value,initialScope,ct);
        else { History.Append(db,initialScope,w); await db.SaveChangesAsync(ct); }
        await History.CopyScope(db,initialScope,id,ct);
        db.Scenarios.Add(new ScenarioRow { Id=id,InitialScope=initialScope,InitialWorld=initial,World=initial,
            Config=cfg,DemandSince=since,Status=result.Status,Meta=Write(result) });
        RecordAdmin(db,request.RequestId,payload,result); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return result;
    },ct);

    public Task<ScenarioDto> ControlScenarioAsync(Guid id,ScenarioControlDto request,CancellationToken ct) =>
        Exclusive(async () =>
        {
            await using var db=await databases.CreateDbContextAsync(ct);
            var payload=$"scenario:{id}:"+Write(request);
            var reused=await ExistingAdmin<ScenarioDto>(db,request.RequestId,payload,ct);
            if(reused is not null) return reused;
            var row=await db.Scenarios.SingleOrDefaultAsync(x=>x.Id==id,ct)
                ?? throw new ApiFailure(404,"scenario","Копия не найдена.");
            var old=Read<ScenarioDto>(row.Meta);
            var status=(request.Action,row.Status) switch
            {
                ("pause","queued" or "running" or "paused")=>"paused",
                ("resume","paused" or "queued" or "running")=>"queued",
                ("cancel","queued" or "running" or "paused" or "cancelled")=>"cancelled",
                ("pause" or "resume" or "cancel",_)=>throw Conflict("status","Состояние задания уже изменилось."),
                _=>throw Bad("action","Неизвестное действие с копией.")
            };
            var result=old with { Status=status }; row.Status=status; row.Meta=Write(result);
            RecordAdmin(db,request.RequestId,payload,result); await db.SaveChangesAsync(ct); return result;
        },ct);

    internal Task<bool> AdvanceScenarioAsync(CancellationToken ct)=>Exclusive(async ()=>
    {
        await using var db=await databases.CreateDbContextAsync(ct);
        var run=await db.Scenarios.Where(x=>x.Status=="running"||x.Status=="queued").OrderBy(x=>x.Id).FirstOrDefaultAsync(ct);
        if(run is null) return false;
        var meta=Read<ScenarioDto>(run.Meta);
        var watch=Stopwatch.StartNew();
        try
        {
            var w=Read<GameState>(run.World);
            var scenarioEngine=new GameEngine(EconomyConfig.Load(run.Config));
            var target=Math.Min(meta.TargetGameTimeMilliseconds,w.GameTimeMilliseconds+TradingDayMs/2);
            scenarioEngine.AdvanceTo(w,target);
            var added=w.PendingOperations.Count(o=>o.QuantityDelta!=0 || o.CashDelta!=0 ||
                o.ProfitDelta!=0 || o.DebtDelta!=0 || o.WalletDelta!=0 || o.RevenueDelta!=0);
            var status=target==meta.TargetGameTimeMilliseconds?"completed":"running";
            var updated=meta with {Status=status,CurrentGameTimeMilliseconds=target,OperationCount=meta.OperationCount+added,
                ElapsedMilliseconds=meta.ElapsedMilliseconds+watch.ElapsedMilliseconds,
                Percent=(int)(100*(target-meta.StartGameTimeMilliseconds)/(meta.TargetGameTimeMilliseconds-meta.StartGameTimeMilliseconds))};
            History.Append(db,run.Id,w); run.World=Write(w); run.Status=status; run.Meta=Write(updated);
            // EF issues one transaction for the state, history and progress.
            await db.SaveChangesAsync(ct);
        }
        catch(Exception e) when(e is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            var failed=await db.Scenarios.SingleAsync(x=>x.Id==run.Id,ct);
            failed.Status="failed"; failed.Meta=Write(meta with {Status="failed",Error="Не удалось продолжить: "+e.Message});
            await db.SaveChangesAsync(ct);
        }
        return true;
    },ct);
}

public sealed class ScenarioWorker(GameSession game,ILogger<ScenarioWorker> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                var active=await game.AdvanceScenarioAsync(ct);
                await Task.Delay(active?25:400,ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
            catch(Exception e){log.LogError(e,"Ошибка обработки учебной копии.");await Task.Delay(1000,ct);}
        }
    }
}

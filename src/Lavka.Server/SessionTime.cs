using Lavka.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server;

public sealed partial class GameSession
{
    private long Predict(Session s, long target)
    {
        var clock = s.Clock; var start = clock.CoveredUtcMs;
        if (target <= start || clock.Speed == 0 || !clock.SeenPlayer) return s.World.GameTimeMilliseconds;
        var active = Math.Clamp(GameClock.LeaseEnd(clock) - start, 0, target - start);
        var away = Math.Min(target - start - active, GameClock.MaxAbsenceMs - (clock.Away?.CreditedMs ?? 0));
        return checked(s.World.GameTimeMilliseconds + (active * clock.Speed + away) * GameClock.GameMsPerWallMs);
    }

    public CatchUpProgressDto Progress()
    {
        var state = current; var now = state.World.GameTimeMilliseconds;
        var job = state.Clock.Recovery;
        if (job is null) return new(false, now, now, now, 100, "");
        long target = Math.Max(now, job.TargetGameMs);
        if (job.PresenceEvents is { Count: > 0 } events && state.Clock.CoveredUtcMs >= job.TargetUtcMs)
            target = Math.Max(target, Predict(state, events[0].AtUtcMs));
        return new(true, job.FromGameMs, now, target,
            (int)Math.Clamp(100m * (now - job.FromGameMs) / Math.Max(1, target - job.FromGameMs), 0m, 99m),
            "Рассчитываем работу магазина за время отсутствия.");
    }

    private async Task<bool> ScheduleAsync(long target, CancellationToken ct)
    {
        if (current.Clock.Recovery is not null) return true;
        var predicted = Predict(current, target);
        if (predicted - current.World.GameTimeMilliseconds <= 2 * GameClock.BatchWallMs * GameClock.GameMsPerWallMs)
            return false;
        var next = WorkingCopy();
        next.Clock.Recovery = new RecoveryJob { TargetUtcMs = target, FromGameMs = next.World.GameTimeMilliseconds,
            TargetGameMs = predicted };
        next.Clock.Revision++;
        await CommitAsync(next, null, ct);
        return true;
    }

    private async Task ReadyForCommandAsync(CancellationToken ct)
    {
        var now = Now();
        if (await ScheduleAsync(now, ct)) throw Conflict("catching_up", "Восстанавливаем игру. Дождитесь завершения расчёта.");
        await CatchUpAsync(now, ct);
    }

    private async Task FinishReturnAsync(Session s, CancellationToken ct)
    {
        if (s.Clock.Away is not { } away) return;
        var result = new List<StoreReturnDto>();
        await using var db = await databases.CreateDbContextAsync(ct);
        foreach (var old in away.Stores)
        {
            var store = engine.SnapshotStores(s.World).Single(x => x.Id == old.Id);
            var ops = db.History.AsNoTracking().Where(x => x.Scope == Guid.Empty && x.Stream == "op"
                && x.Site == old.Id && x.Seq > away.StartSequence && x.Seq <= s.World.LastOperationSequence);
            var costs = await ops.Where(x => x.Kind == "operating_expense").SumAsync(x => (long?)x.Profit, ct) ?? 0;
            var decisions = await db.History.CountAsync(x => x.Scope == Guid.Empty && x.Stream == "rule" &&
                x.Site == old.Id && x.Seq > away.StartRuleSequence, ct);
            result.Add(new(store.Id,store.Name,store.Cash-old.Cash,store.Products.Sum(p=>p.Stock)-old.Stock,
                store.Revenue-old.Revenue,store.SoldUnits-old.Sold,store.LostStockUnits-old.LostStock,
                store.LostQueueUnits-old.LostQueue,-costs,store.Debt-old.Debt,
                await ops.CountAsync(x=>x.Kind=="delivery",ct),decisions));
        }
        GameClock.FinishAbsence(s,engine,result.Count == 0 ? null : result);
    }

    private async Task OneRecoveryBatchAsync(CancellationToken ct)
    {
        var next = WorkingCopy();
        var job = next.Clock.Recovery!;
        if (next.Clock.CoveredUtcMs < job.TargetUtcMs)
        {
            GameClock.AdvanceBatch(next, engine, job.TargetUtcMs);
            next.Clock.Revision++; await CommitAsync(next, null, ct);
            return;
        }
        if (job.Returning)
        {
            if (job.PresenceEvents is null || job.ReplayStoredLease)
            {
                // Old format-2 jobs only stored the lease ends. Anchor them to their recorded target.
                await FinishReturnAsync(next, ct);
                next.Clock.Leases = job.PendingLeases.Where(p => p.Value > next.Clock.CoveredUtcMs)
                    .ToDictionary(p => p.Key, p => p.Value);
                if (next.Clock.Leases.Count == 0) GameClock.BeginAbsence(next, engine);
                job.ReplayStoredLease = false;
                if (job.PresenceEvents is { Count: > 0 })
                {
                    next.Clock.Revision++;
                    await CommitAsync(next, null, ct);
                    return;
                }
            }
            else if (job.PresenceEvents.Count > 0)
            {
                var edge = job.PresenceEvents[0];
                if (next.Clock.CoveredUtcMs < edge.AtUtcMs)
                    GameClock.AdvanceBatch(next, engine, edge.AtUtcMs);
                else
                {
                    await ApplyPresenceAsync(next, edge.Tab, edge.Visible, ct);
                    job.PresenceEvents.RemoveAt(0);
                }
                next.Clock.Revision++;
                await CommitAsync(next, null, ct);
                return;
            }
        }
        next.Clock.Recovery = null;
        next.Clock.Revision++; await CommitAsync(next,null,ct);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await Exclusive(async () =>
        {
            var clock = current.Clock; var now = Now();
            if (clock.Recovery is null && !await ScheduleAsync(now,ct))
            {
                if ((clock.Leases.Count > 0 && GameClock.LeaseEnd(clock)<=now) ||
                    (clock.Speed>0 && clock.SeenPlayer && (clock.Away is null || clock.Away.CreditedMs<GameClock.MaxAbsenceMs)))
                    await CatchUpAsync(now,ct);
            }
            return true;
        },ct);
        // Yield the writer between durable batches; browser heartbeats and snapshots can get through.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (current.Clock.Recovery is not null && timer.ElapsedMilliseconds<120)
            await Exclusive(async () => { if (current.Clock.Recovery is not null) await OneRecoveryBatchAsync(ct); return true; },ct);
    }

    public Task ShutdownAsync(CancellationToken ct) => Exclusive(async () =>
    {
        if (current.Clock.Recovery is not null) return true;
        var now = Now();
        if (await ScheduleAsync(now,ct)) return true;
        await CatchUpAsync(now,ct);
        if (current.Clock.Leases.Count == 0) return true;
        var next = WorkingCopy(); next.Clock.Leases.Clear(); BeginAbsenceNow(next);
        await CommitAsync(next,null,ct); return true;
    },ct);

    private void BeginAbsenceNow(Session s) => GameClock.BeginAbsence(s,engine);

    public Task PresenceAsync(PresenceDto presence,CancellationToken ct) => Exclusive(async () =>
    {
        if(presence.TabId==Guid.Empty) throw Bad("tab","Не указана вкладка.");
        var now=Now();
        if(await ScheduleAsync(now,ct))
        {
            var waiting=WorkingCopy(); var job=waiting.Clock.Recovery!;
            if (presence.Visible && !job.Returning)
            {
                job.TargetUtcMs = Math.Max(job.TargetUtcMs, now);
                job.TargetGameMs = Predict(waiting, job.TargetUtcMs);
                job.Returning = true;
                job.PresenceEvents = [];
            }
            if (job.Returning)
            {
                if (job.PresenceEvents is null)
                {
                    job.ReplayStoredLease = true;
                    job.PresenceEvents = [];
                }
                job.PresenceEvents.Add(new(now, presence.TabId, presence.Visible));
            }
            await CommitAsync(waiting,null,ct); return true;
        }
        await CatchUpAsync(now,ct);
        var next=WorkingCopy();
        await ApplyPresenceAsync(next, presence.TabId, presence.Visible, ct);
        await CommitAsync(next,null,ct); return true;
    },ct);

    private async Task ApplyPresenceAsync(Session next, Guid tab, bool visible, CancellationToken ct)
    {
        if (visible)
        {
            if (next.Clock.Away is not null)
            {
                await FinishReturnAsync(next,ct);
                next.Clock.Revision++;
            }
            next.Clock.SeenPlayer = true;
            next.Clock.Leases[tab] = next.Clock.CoveredUtcMs + GameClock.LeaseMs;
        }
        else if (next.Clock.Leases.Remove(tab) && next.Clock.Leases.Count == 0)
            BeginAbsenceNow(next);
    }
}

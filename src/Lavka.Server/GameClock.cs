using Lavka.Contracts;
using Lavka.Domain;

namespace Lavka.Server;

internal sealed class SaveClock
{
    public Guid Epoch { get; set; } = Guid.NewGuid();
    public long Revision { get; set; } = 1;
    public long CommandVersion { get; set; }
    public int Speed { get; set; }
    public long CoveredUtcMs { get; set; }
    public bool SeenPlayer { get; set; }
    public Dictionary<Guid, long> Leases { get; set; } = new();
    public Absence? Away { get; set; }
    public RecoveryJob? Recovery { get; set; }
    public List<ReturnSummaryDto> Returns { get; set; } = new();
}

internal sealed class RecoveryJob
{
    public long TargetUtcMs { get; set; }
    public long FromGameMs { get; set; }
    public long TargetGameMs { get; set; }
    public bool Returning { get; set; }
    // Null is a pre-fix format-2 job. New jobs retain every visibility boundary until replayed.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<RecoveryPresence>? PresenceEvents { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplayStoredLease { get; set; }
    public Dictionary<Guid, long> PendingLeases { get; set; } = [];
}

internal sealed record RecoveryPresence(long AtUtcMs, Guid Tab, bool Visible);

internal sealed record AwayBaseline(string Id, string Name, long Cash, long Revenue, int Sold,
    int Stock, int LostStock, int LostQueue, long Debt);

internal sealed class Absence
{
    public long StartedUtcMs { get; set; }
    public long CreditedMs { get; set; }
    public long StartedAtGameMs { get; set; }
    public long CashAtStart { get; set; }
    public long RevenueAtStart { get; set; }
    public int SoldAtStart { get; set; }
    public bool WasPaused { get; set; }
    public long StartSequence { get; set; }
    public long StartRuleSequence { get; set; }
    public List<AwayBaseline> Stores { get; set; } = [];
}

internal sealed record Session(GameState World, SaveClock Clock);

internal static class GameClock
{
    internal const long LeaseMs = 6_000;
    internal const long MaxAbsenceMs = 3_600_000;
    internal const long GameMsPerWallMs = 72;
    // A durable catch-up batch covers at most 15 trading minutes.
    internal const long BatchWallMs = 12_500;

    internal static long LeaseEnd(SaveClock clock) =>
        clock.Leases.Count == 0 ? 0 : clock.Leases.Values.Max();

    internal static void BeginAbsence(Session state, GameEngine game)
    {
        var clock = state.Clock;
        if (!clock.SeenPlayer || clock.Away is not null) return;
        var stores = game.SnapshotStores(state.World);
        var store = stores[0];
        clock.Away = new Absence
        {
            StartedUtcMs = clock.CoveredUtcMs,
            StartedAtGameMs = state.World.GameTimeMilliseconds,
            CashAtStart = store.Cash,
            RevenueAtStart = store.Revenue,
            SoldAtStart = store.SoldUnits,
            StartSequence = state.World.LastOperationSequence,
            StartRuleSequence = state.World.LastRuleSequence,
            Stores = stores.Select(s => new AwayBaseline(s.Id, s.Name, s.Cash, s.Revenue, s.SoldUnits,
                s.Products.Sum(p => p.Stock), s.LostStockUnits, s.LostQueueUnits, s.Debt)).ToList(),
            WasPaused = clock.Speed == 0
        };
    }

    internal static void FinishAbsence(Session state, GameEngine game, IReadOnlyList<StoreReturnDto>? breakdown = null)
    {
        var clock = state.Clock;
        if (clock.Away is not { } away) return;
        var elapsed = clock.CoveredUtcMs - away.StartedUtcMs;
        if (elapsed > 0)
        {
            var store = game.SnapshotStore(state.World);
            clock.Returns.Add(new ReturnSummaryDto(Guid.NewGuid(),
                DateTimeOffset.FromUnixTimeMilliseconds(away.StartedUtcMs),
                DateTimeOffset.FromUnixTimeMilliseconds(clock.CoveredUtcMs),
                elapsed, away.CreditedMs, elapsed - away.CreditedMs,
                state.World.GameTimeMilliseconds - away.StartedAtGameMs,
                breakdown?.Sum(s => s.CashChange) ?? store.Cash - away.CashAtStart,
                breakdown?.Sum(s => s.Revenue) ?? store.Revenue - away.RevenueAtStart,
                breakdown?.Sum(s => s.SoldUnits) ?? store.SoldUnits - away.SoldAtStart, away.WasPaused,
                away.StartedAtGameMs, state.World.GameTimeMilliseconds, breakdown,
                state.World.LastOperationSequence > away.StartSequence ? away.StartSequence + 1 : 0,
                state.World.LastOperationSequence));
        }
        clock.Away = null;
    }

    internal static void AdvanceBatch(Session state, GameEngine game, long target)
    {
        var clock = state.Clock;
        var start = clock.CoveredUtcMs;
        var leaseEnd = LeaseEnd(clock);
        long elapsed;
        int speed;
        if (leaseEnd > start)
        {
            speed = clock.Speed;
            elapsed = Math.Min(target, leaseEnd) - start;
            if (speed > 0) elapsed = Math.Min(elapsed, BatchWallMs / speed);
        }
        else
        {
            clock.Leases.Clear();
            BeginAbsence(state, game);
            speed = clock.Speed == 0 || clock.Away is null ? 0 : 1;
            elapsed = target - start;
            if (speed > 0 && clock.Away is { } away)
            {
                var remaining = MaxAbsenceMs - away.CreditedMs;
                if (remaining > 0)
                {
                    elapsed = Math.Min(elapsed, Math.Min(remaining, BatchWallMs));
                    away.CreditedMs += elapsed;
                }
                else speed = 0;
            }
        }
        if (speed > 0)
            game.AdvanceTo(state.World, checked(state.World.GameTimeMilliseconds + elapsed * GameMsPerWallMs * speed));
        clock.CoveredUtcMs = start + elapsed;
        foreach (var tab in clock.Leases.Where(p => p.Value <= clock.CoveredUtcMs).Select(p => p.Key).ToArray())
            clock.Leases.Remove(tab);
        if (clock.Leases.Count == 0) BeginAbsence(state, game);
    }
}

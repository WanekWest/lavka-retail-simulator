using System.Text.Json.Serialization;
using Lavka.Contracts;

namespace Lavka.Domain;

public sealed class GameRuleException(string code, string message, int? maximumQuantity = null) : Exception(message)
{
    public string Code { get; } = code;
    public int? MaximumQuantity { get; } = maximumQuantity;
}

public sealed record ShelfState(int Stock, long Price);

public sealed class LearningState
{
    public int Current { get; set; }
    public int Previous { get; set; }
    public long Version { get; set; } = 1;
    public long Epoch { get; set; } = 1;
    public int SampleDays { get; set; }
    public int LearnFromDay { get; set; }
    public int LastClosedDay { get; set; }
    public int? LastSampleDay { get; set; }
    public int? LastObserved { get; set; }
    public int Accepted { get; set; }
    public int Refused { get; set; }
    public bool Enabled { get; set; }
    public int Threshold { get; set; }
    public int Coverage { get; set; }
    public RuleDecisionDto? LastDecision { get; set; }
    internal LearningState Copy() => (LearningState)MemberwiseClone();
}

public sealed class TradingDayState
{
    public long OpeningCash { get; set; }
    public long Revenue { get; set; }
    public long CostOfGoods { get; set; }
    public long OperatingCost { get; set; }
    public long OneOffCost { get; set; }
    public int Sold { get; set; }
    public int Requested { get; set; }
    public int LostStock { get; set; }
    public int LostQueue { get; set; }
    public int Refused { get; set; }
    public bool FullDay { get; set; } = true;
    public bool HadTrading { get; set; } = true;
    public long Fee { get; set; }
    [JsonIgnore] public long Profit => Revenue - CostOfGoods - OperatingCost - OneOffCost;
    internal TradingDayState Copy() => (TradingDayState)MemberwiseClone();
}

// The home property's v0.1 name and original fields stay readable across upgrades.
public sealed class KioskState
{
    public string Stage { get; set; } = "kiosk";
    public long Cash { get; set; }
    public long Debt { get; set; }
    public long Revenue { get; set; }
    public long Profit { get; set; }
    public bool Suspended { get; set; }
    public int Sold { get; set; }
    public int Requested { get; set; }
    public int LostStock { get; set; }
    public int LostQueue { get; set; }
    public int PriceRefused { get; set; }
    public long ReadyAt { get; set; }
    public long NextSlot { get; set; }
    // A command can activate a previously idle store exactly on an intraday minute.
    // Only that unprocessed first slot can equal the current intraday clock.
    public long? PendingStartSlot { get; set; }
    public long? ShopUpgradeAt { get; set; }
    public long NextClose { get; set; }
    public long LastActivitySequence { get; set; }
    public int OpenedDay { get; set; } = 1;
    public int CompletedDays { get; set; }
    public int ProfitableShopDays { get; set; }
    public int LastWorkDay { get; set; }
    public long? WorkDue { get; set; }
    public Guid? WorkId { get; set; }
    public TradingDayState Today { get; set; } = new();
    public Dictionary<string, LearningState> Policies { get; set; } = [];
    public Dictionary<string, ShelfState> Shelves { get; set; } = [];
    public List<OrderDto> Orders { get; set; } = [];
    public List<CustomerDto> Queue { get; set; } = [];

    internal KioskState Copy()
    {
        var result = (KioskState)MemberwiseClone();
        result.Shelves = new(Shelves, StringComparer.Ordinal);
        result.Policies = Policies.ToDictionary(x => x.Key, x => x.Value.Copy(), StringComparer.Ordinal);
        result.Orders = [.. Orders];
        result.Queue = [.. Queue];
        result.Today = Today.Copy();
        return result;
    }
}

public sealed class GameState
{
    public int FormatVersion { get; set; }
    public Guid SaveId { get; set; }
    public Guid DeterminismId { get; set; }
    public int Seed { get; set; }
    public long GameTimeMilliseconds { get; set; }
    public long LastOperationSequence { get; set; }
    public long LastDemandSequence { get; set; }
    public long LastRuleSequence { get; set; }
    public long LastForecastSequence { get; set; }
    public long DetailedDemandSinceGameMilliseconds { get; set; }
    public long Wallet { get; set; }
    public long TotalWithdrawn { get; set; }
    public long TotalRedeposited { get; set; }
    public KioskState Kiosk { get; set; } = new();
    public KioskState? Station { get; set; }
    public List<ActivityDto> Activity { get; set; } = [];
    [JsonIgnore] public List<OperationDto> PendingOperations { get; set; } = [];
    [JsonIgnore] public List<RuleDecisionDto> PendingRuleDecisions { get; set; } = [];
    [JsonIgnore] public List<ForecastChangeDto> PendingForecastChanges { get; set; } = [];
    [JsonIgnore] public List<DemandEventDto> PendingDemandEvents { get; set; } = [];
    [JsonIgnore] public List<DayResultDto> PendingDayResults { get; set; } = [];

    internal void Apply(Action<GameState> change)
    {
        var work = (GameState)MemberwiseClone();
        work.Kiosk = Kiosk.Copy();
        work.Station = Station?.Copy();
        work.Activity = [.. Activity];
        work.PendingOperations = [];
        work.PendingRuleDecisions = [];
        work.PendingForecastChanges = [];
        work.PendingDemandEvents = [];
        work.PendingDayResults = [];
        change(work);
        FormatVersion = work.FormatVersion;
        DeterminismId = work.DeterminismId;
        GameTimeMilliseconds = work.GameTimeMilliseconds;
        LastOperationSequence = work.LastOperationSequence;
        LastDemandSequence = work.LastDemandSequence;
        LastRuleSequence = work.LastRuleSequence;
        LastForecastSequence = work.LastForecastSequence;
        DetailedDemandSinceGameMilliseconds = work.DetailedDemandSinceGameMilliseconds;
        Wallet = work.Wallet;
        TotalWithdrawn = work.TotalWithdrawn;
        TotalRedeposited = work.TotalRedeposited;
        Kiosk = work.Kiosk;
        Station = work.Station;
        Activity = work.Activity;
        PendingOperations.AddRange(work.PendingOperations);
        PendingRuleDecisions.AddRange(work.PendingRuleDecisions);
        PendingForecastChanges.AddRange(work.PendingForecastChanges);
        PendingDemandEvents.AddRange(work.PendingDemandEvents);
        PendingDayResults.AddRange(work.PendingDayResults);
    }
}

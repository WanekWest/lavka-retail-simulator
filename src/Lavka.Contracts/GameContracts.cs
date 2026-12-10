namespace Lavka.Contracts;

public sealed record GameSnapshotDto(
    Guid SaveId, Guid Epoch, long Revision, long CommandVersion,
    long GameTimeMilliseconds, int TradingDay, string Clock, int Speed, int Seed,
    DateTimeOffset ServerUtc, IReadOnlyList<StoreDto> Stores,
    IReadOnlyList<OperationDto> RecentOperations, IReadOnlyList<ActivityDto> Activity,
    ReturnSummaryDto? ReturnSummary,
    WalletDto? Wallet = null,
    IReadOnlyList<ProgressionOptionDto>? Progression = null,
    CatchUpProgressDto? CatchUp = null,
    string EconomyVersion = "1.0", string EconomyHash = "",
    int FormatVersion = 2, long LastOperationSequence = 0);

public sealed record StoreDto(
    string Id, string Name, string Stage, long Cash, long Reserved, long FreeCash,
    long Debt, bool TradingSuspended, int Capacity, int OccupiedCapacity,
    long Revenue, long Profit, int SoldUnits, int RequestedUnits,
    int LostStockUnits, int LostQueueUnits, int PriceRefusedUnits,
    IReadOnlyList<ProductDto> Products, IReadOnlyList<OrderDto> Orders,
    IReadOnlyList<CustomerDto> Queue,
    int QueueCapacity = 4, DayMetricsDto? Today = null,
    RecoveryDto? Recovery = null, FinanceLimitsDto? FinanceLimits = null,
    int CompletedDays = 0, int ProfitableShopDays = 0,
    long DailyOperatingCost = 0, long CurrentDayFee = 0, int OpenedDay = 1);

public sealed record ProductDto(
    string Id, string Name, long Cost, long ReferencePrice, long Price,
    int Stock, int Incoming, int MaximumOrderQuantity,
    bool Unlocked = true, string RequiredStage = "kiosk",
    ReorderRuleDto? Rule = null, ForecastDto? Forecast = null, int AcceptanceBasisPoints = 0);

public sealed record OrderDto(
    Guid Id, string ProductId, string ProductName, int Quantity,
    long UnitCost, long DueGameTimeMilliseconds,
    string Source = "player", string StoreId = "home", long CreatedGameTimeMilliseconds = 0);

public sealed record CustomerDto(
    Guid Id, string ProductId, int Quantity, long QuotedPrice,
    long ArrivedGameTimeMilliseconds, long DeadlineGameTimeMilliseconds);

public sealed record OperationDto(
    long Sequence, Guid Id, string Type, long GameTimeMilliseconds,
    int TradingDay, string StoreId, string? ProductId, string? ProductName,
    int QuantityDelta, long CashDelta, long RevenueDelta, long ProfitDelta,
    long DebtDelta, long CashAfter, int? StockAfter, Guid? RelatedId, string Description,
    long UnitPrice = 0, long UnitCost = 0, long WalletDelta = 0,
    long WalletAfter = 0, string Source = "simulation", int OrderedQuantity = 0);

public sealed record ActivityDto(
    long Sequence, string Type, long GameTimeMilliseconds,
    string StoreId, string? ProductId, int Quantity, string Message);

public sealed record GameCommandDto(
    Guid CommandId, Guid Epoch, long ExpectedCommandVersion, string Kind,
    string StoreId = "home", string? ProductId = null, int Quantity = 0,
    int Speed = 0, long Price = 0, long Amount = 0,
    string? TargetStoreId = null, bool Enabled = false,
    int Threshold = 0, int CoveragePercent = 100, Guid? SummaryId = null);

public sealed record CommandReceiptDto(
    Guid CommandId, long Revision, long CommandVersion, string Message,
    Guid? RelatedId = null);

public sealed record OrderPreviewRequestDto(string ProductId, int Quantity, string StoreId = "home");

public sealed record OrderPreviewDto(
    string ProductId, int RequestedQuantity, int MaximumQuantity,
    long UnitCost, long TotalCost, long ReservedAfter, long FreeCashAfter,
    int FreeCapacityAfter, long DueGameTimeMilliseconds, bool CanOrder,
    string? LimitingReason);

public sealed record PresenceDto(Guid TabId, bool Visible);

public sealed record ReturnSummaryDto(
    Guid Id, DateTimeOffset StartedAtUtc, DateTimeOffset ReturnedAtUtc,
    long AbsentWallMilliseconds, long CreditedWallMilliseconds,
    long OmittedWallMilliseconds, long AdvancedGameMilliseconds,
    long CashChange, long RevenueChange, int SoldUnits, bool WasPaused,
    long StartedGameTimeMilliseconds = 0, long EndedGameTimeMilliseconds = 0,
    IReadOnlyList<StoreReturnDto>? Stores = null,
    long FirstOperationSequence = 0, long LastOperationSequence = 0);

public sealed record OperationPageDto(
    IReadOnlyList<OperationDto> Items, long SnapshotSequence,
    long? NextBeforeSequence, int TotalCount, long CashDelta,
    long Revenue, long Profit, Guid Epoch = default, string? ScenarioId = null, Guid? ViewId = null);

public sealed record ApiErrorDto(string Code, string Message, int? MaximumQuantity = null);

public static class GameCommands
{
    public const string Order = "order";
    public const string Speed = "speed";
    public const string Price = "price";
    public const string AcknowledgeReturn = "acknowledge-return";
    public const string Rule = "rule";
    public const string ResetForecast = "reset-forecast";
    public const string Withdraw = "withdraw";
    public const string Redeposit = "redeposit";
    public const string Transfer = "transfer";
    public const string Upgrade = "upgrade";
    public const string OpenBranch = "open-branch";
    public const string OutsideWork = "outside-work";
    public const string Resume = "resume";
}

public sealed record WalletDto(long Balance, long TotalWithdrawn, long TotalRedeposited);
public sealed record FinanceLimitsDto(long MaximumWithdrawal, long MaximumRedeposit, long MaximumTransfer);
public sealed record RecoveryDto(bool CanStartWork, string? Reason, long? WorkDueGameTimeMilliseconds,
    int LastWorkDay, long Contribution, int DurationMinutes, bool CanResume);
public sealed record DayMetricsDto(int TradingDay, long OpeningCash, long Revenue, long CostOfGoods,
    long OperatingCost, long OneOffCost, long Profit, int SoldUnits, int RequestedUnits,
    int LostStockUnits, int LostQueueUnits, int PriceRefusedUnits, bool FullDayEligible);
public sealed record ReorderRuleDto(bool Enabled, int Threshold, int CoveragePercent,
    int RecommendedThreshold, int TargetStock, RuleDecisionDto? LastDecision = null);
public sealed record ForecastDto(int BaselineHundredths, int CurrentHundredths, int PreviousHundredths,
    long Version, int FullDaysUsed, int LearnFromDay, int? LastSampleDay, int? LastObservedUnits,
    int AcceptedToday, int PriceRefusedToday, string Formula = "(3 × прежний прогноз + 100 × спрос + 2) / 4");
public sealed record RuleDecisionDto(long Sequence, Guid Id, long GameTimeMilliseconds, int TradingDay,
    string StoreId, string ProductId, long ForecastVersion, int ForecastHundredths,
    int Threshold, int CoveragePercent, int TargetStock, int Stock, int Incoming,
    int DesiredQuantity, int OrderedQuantity, int CapacityLimit, int BudgetLimit,
    string Reason, Guid? OrderId);
public sealed record ForecastChangeDto(long Sequence, Guid Id, long GameTimeMilliseconds,
    int TradingDay, string StoreId, string ProductId, string Type, long Version,
    int PreviousHundredths, int CurrentHundredths, int? ObservedUnits, int FullDaysUsed, int LearnFromDay);
// A basket has one accepted event and quantity-based outcome events. Price refusals are separate.
public sealed record DemandEventDto(long Sequence, Guid BasketId, string StoreId, string ProductId,
    long CreatedGameTimeMilliseconds, long EventGameTimeMilliseconds, string Type, int Quantity);
public sealed record DayResultDto(int TradingDay, string StoreId, string Stage,
    long OpeningCash, long ClosingCash, long Revenue, long CostOfGoods, long OperatingCost,
    long OneOffCost, long Profit, int SoldUnits, int RequestedUnits, int LostStockUnits,
    int LostQueueUnits, int PriceRefusedUnits, bool FullDayEligible, bool HadTrading);
public sealed record ProgressionConditionDto(string Label, long Current, long Required, string Unit, bool Met);
public sealed record ProgressionOptionDto(string Kind, string Title, bool CanExecute,
    IReadOnlyList<ProgressionConditionDto> Conditions, long Expense, long TransferCapital,
    long MinimumRemainingCash, int ResultCapacity, int ResultProductCount, long FirstDayFee, string Description);
public sealed record MoneyPreviewRequestDto(string Kind, long Amount, string StoreId = "home", string? TargetStoreId = null);
public sealed record MoneyPreviewDto(string Kind, string StoreId, string? TargetStoreId,
    long RequestedAmount, long MaximumAmount, long SourceCashAfter, long? TargetCashAfter,
    long WalletAfter, bool CanExecute, string? Reason, long CommandVersion = 0);
public sealed record CatchUpProgressDto(bool IsRunning, long FromGameTimeMilliseconds,
    long CurrentGameTimeMilliseconds, long TargetGameTimeMilliseconds, int Percent, string Reason);
public sealed record StoreReturnDto(string StoreId, string Name, long CashChange, int StockChange,
    long Revenue, int SoldUnits, int LostStockUnits, int LostQueueUnits,
    long OperatingCost, long DebtChange, int Deliveries, int RuleDecisions);

public sealed record ReportQueryDto(string? StoreId = null, int? FromDay = null, int? ToDay = null,
    long? Snapshot = null, Guid? Epoch = null, string? ProductId = null, string? Type = null, string? Q = null,
    Guid? ViewId = null);
public sealed record BusinessReportDto(Guid Epoch, long SnapshotSequence, int FromDay, int ToDay,
    string? StoreId, long OpeningCash, long ClosingCash, long CashDelta,
    long Revenue, long CostOfGoods, long OperatingCost, long OneOffCost, long Profit,
    long PurchasePayments, long ExpensePayments, long DebtPayments,
    long Withdrawals, long OwnerContributions, long ExternalContributions,
    long TransfersIn, long TransfersOut, long OpeningDebt, long ClosingDebt,
    long OpeningWallet, long ClosingWallet, bool CashReconciles, bool ProfitReconciles,
    IReadOnlyList<StockReportDto> Stock, DemandReportDto Demand,
    int OperationCount, long FilteredCashDelta, long FilteredRevenue, long FilteredProfit,
    string ScopeNote, IReadOnlyList<DayResultDto> Days, long DetailedDemandSinceGameMilliseconds = 0,
    Guid? ViewId = null);
public sealed record StockReportDto(string StoreId, string ProductId, string ProductName,
    int OpeningStock, int ReceivedUnits, int SoldUnits, int ClosingStock, bool Reconciles);
public sealed record DemandReportDto(int RequestedUnits, int SoldUnits, int LostStockUnits,
    int LostQueueUnits, int WaitingUnits, int PriceRefusedUnits, bool Reconciles, bool CompleteCoverage);
public sealed record RuleDecisionPageDto(IReadOnlyList<RuleDecisionDto> Items, long SnapshotSequence,
    long? NextBeforeSequence, int TotalCount, Guid Epoch = default);
public sealed record ForecastChangePageDto(IReadOnlyList<ForecastChangeDto> Items, long SnapshotSequence,
    long? NextBeforeSequence, int TotalCount, Guid Epoch = default);

public sealed record ScenarioStartDto(Guid RequestId, Guid ExpectedEpoch, int Days,
    string Source = "prepared-network", Guid? RepeatScenarioId = null);
public sealed record ScenarioControlDto(Guid RequestId, string Action);
public sealed record ScenarioDto(Guid Id, string Status, string Source, Guid SourceSaveId,
    Guid SourceEpoch, long SourceRevision, int Seed, string EconomyVersion, string EconomyHash,
    int Days, long StartGameTimeMilliseconds, long CurrentGameTimeMilliseconds,
    long TargetGameTimeMilliseconds, int Percent, int OperationCount, long ElapsedMilliseconds,
    DateTimeOffset CreatedAtUtc, string? Error = null);
public sealed record BackupRequestDto(Guid RequestId, Guid ExpectedEpoch);
public sealed record RestoreBackupDto(Guid RequestId, Guid ExpectedEpoch);
public sealed record NewGameDto(Guid RequestId, Guid ExpectedEpoch, int Seed = 4815);
public sealed record SaveBackupDto(Guid Id, DateTimeOffset CreatedAtUtc, Guid SaveId, int Seed,
    int FormatVersion, string EconomyVersion, long GameTimeMilliseconds, string Reason);
public sealed record WorldChangeReceiptDto(Guid RequestId, Guid SaveId, Guid Epoch, string Message,
    Guid? BackupId = null);

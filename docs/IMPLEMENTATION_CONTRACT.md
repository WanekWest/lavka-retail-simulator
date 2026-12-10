# Contract for the v0.1 implementation wave

The integrator owns this contract and `Lavka.Contracts`. Follow the actual C# DTO definitions, not a prose guess. Namespace equals project name. All DTO money values are Int64 kopecks, durations are integer milliseconds.

## Domain surface
The Domain author supplies these exact public members (may add internals):

```csharp
public sealed class EconomyConfig {
    public static EconomyConfig Load(string json);
}
public sealed class GameEngine {
    public GameEngine(EconomyConfig config);
    public GameState Create(Guid saveId, int seed = 4815);
    public void AdvanceTo(GameState state, long targetGameMilliseconds);
    public OrderPreviewDto PreviewOrder(GameState state, string productId, int quantity);
    public Guid PlaceOrder(GameState state, string productId, int quantity, Guid orderId);
    public void ChangePrice(GameState state, string productId, long price);
    public StoreDto SnapshotStore(GameState state);
}
public sealed class GameState {
    public Guid SaveId { get; set; }
    public int Seed { get; set; }
    public long GameTimeMilliseconds { get; set; }
    public long LastOperationSequence { get; set; }
    public List<OperationDto> PendingOperations { get; set; } // JsonIgnore; empty on deserialization
    public List<ActivityDto> Activity { get; set; } // bounded newest history, persisted
    // Additional serializable state belongs to Domain: queue, orders, cash, metrics, phase.
}
public sealed class GameRuleException : Exception {
    public string Code { get; }
    public int? MaximumQuantity { get; }
}
```

`Create` posts opening cash/stock as pending ledger rows. `AdvanceTo` is deterministic and never reads wall-clock time. At a day boundary it closes the previous day before the first slot of the new one; preserve this phase if stopping exactly at the boundary. Delivery at its exact due timestamp must already be posted. Pending operations contain only the delta since the last committed state, not the full database journal. The server drains them only after successful persistence; a cloned working state must be used for transactions.

The opening kiosk uses the five unlocked products from the full committed economy config. The minimal acceptance fixture can isolate one SKU. No fabricated sales endpoint. Customers actually arrive according to the documented seeded schedule and finish through the queue. Initial speed is paused to permit a first order before traffic starts.

## HTTP and update surface

- `GET /api/v1/game` → `GameSnapshotDto`.
- `POST /api/v1/game/commands` with `GameCommandDto` → `CommandReceiptDto`.
- `POST /api/v1/game/preview` with `OrderPreviewRequestDto` → `OrderPreviewDto`.
- `POST /api/v1/game/presence` with `PresenceDto` → HTTP 204; visible tab heartbeat every 3 seconds, lease 6 seconds.
- `GET /api/v1/operations?type=&productId=&day=&before=&snapshot=` → `OperationPageDto`, at most 50 rows. Day/type/product filters must apply to aggregates as well as rows. First page fixes snapshot sequence; subsequent pages retain it.
- `GET /health` → health status only.
- SignalR hub `/hubs/game`, event `StateChanged` with revision number only, at most twice per second. Client refreshes over HTTP and ignores older snapshots; HTTP polling is the fallback.

Kinds in this wave are `order`, `speed` (0/1/2/4), `price`, and `acknowledge-return`. Server validates StoreId=home and unknown command fields/kinds as appropriate. Return HTTP 400 for malformed input, 409 for stale epoch/command version or reused ID with different payload, 422 for a business rule. Error body is `ApiErrorDto`.

`Revision` advances on a committed world change. `CommandVersion` advances only on successful user commands. It does not change every timer tick. The client takes the latest command version when submitting. Receipt deduplication occurs before the stale version check and is scoped by save/epoch. Repeating a command must not post another order, spend, or receipt.

## Persistence and clock

One local server, one active save, one writer. EF Core SQLite stores the complete serializable state plus separate immutable operations and command receipts. Save time metadata and ledger/state changes in the same transaction. Reopen the exact file and continue once. Bind to loopback, same-origin API/UI, no third-party calls. Expose data directory through configuration; default is a local application-data folder. Do not silently reset a corrupt/incompatible save.

TimeProvider supplies process-monotonic elapsed time and UTC across restarts. Pause and active speed are durable. Presence across tabs has a shared absence epoch with a 60-minute ×1 budget; restarts cannot refill the same budget. Persist the used budget and UTC coverage. Return summary is retained until acknowledged. Keep this logic testable with a supplied TimeProvider. If a part cannot be completed, explicitly report it before handoff rather than silently substituting uncapped offline progress.

## Tests and status

Tests use xUnit v3 4.0.2 on Microsoft Testing Platform, as defined in the root test project. They may be executed through `dotnet run --project tests/Lavka.Tests` or .NET 10 `dotnet test --solution Lavka.slnx`. Test authors own their Domain or Server folder. Do not edit the shared project file.

The current environment has no .NET SDK or working browser executable, and official download endpoints time out. Source review and independently executed design-model results are evidence of their own scope only. Compile, runtime tests and browser checks remain blocked until executed in a capable environment. Full later-stage features (adaptation, wallet, recovery, two stores and 60-day scenario UI) remain in the backlog; no success labels for them in v0.1.

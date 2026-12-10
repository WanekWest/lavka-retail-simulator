using System.Text.Json;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Domain;

namespace Lavka.Tests.Domain;

public sealed class GameEngineTests
{
    private const long Minute = 60_000L;
    private const long Day = 720 * Minute;
    private static readonly Guid Save = Guid.Parse("7fb25bd6-8a52-4e3c-b4c6-169491f9ab43");
    private static readonly Guid Order = Guid.Parse("81a394a8-2c77-4f7f-9cc3-3058be99f6de");
    private static string Config => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json"));
    private static GameEngine Production() => new(EconomyConfig.Load(Config));

    // Make every visitor ask for bread; each test controls the queue and delivery
    // conditions through the real configuration and commands.
    private static GameEngine Bread(int visits = 100, int service = 7, int patience = 22,
        int capacity = 160, int stock = 10, long cash = 220_000, int day = 720,
        int delivery = 30, int basketPercent = 0, int places = 4, int firstArrival = 0,
        long cost = 3_200L, long reference = 5_500L)
    {
        var root = JsonNode.Parse(Config)!.AsObject();
        var products = root["products"]!.AsArray();
        var bread = products[0]!.DeepClone();
        bread["openingStock"] = stock;
        bread["cost"] = cost;
        bread["reference"] = reference;
        root["products"] = new JsonArray(bread);
        var kiosk = root["stages"]!["kiosk"]!;
        kiosk["visitsPer100Minutes"] = visits;
        kiosk["serviceMinutes"] = service;
        kiosk["patienceMinutes"] = patience;
        kiosk["capacityUnits"] = capacity;
        kiosk["waitingPlaces"] = places;
        root["clock"]!["tradeMinutesPerDay"] = day;
        root["traffic"]!["periods"] = firstArrival == 0
            ? JsonNode.Parse($"[[0,{day},100]]")
            : JsonNode.Parse($"[[0,{firstArrival},0],[{firstArrival},{day},100]]");
        root["traffic"]!["twoUnitBasketPercent"] = basketPercent;
        root["price"]!["minAcceptancePercent"] = 100;
        root["price"]!["referenceAcceptancePercent"] = 100;
        root["startCash"] = cash;
        root["deliveryMinutes"] = delivery;
        return new GameEngine(EconomyConfig.Load(root.ToJsonString()));
    }

    private static GameState Restore(GameState state) =>
        JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(state))!;

    private static void Reconcile(StoreDto store, IReadOnlyList<OperationDto> ledger)
    {
        Assert.Equal(store.RequestedUnits, store.SoldUnits + store.LostStockUnits +
            store.LostQueueUnits + store.Queue.Sum(c => c.Quantity));
        Assert.Equal(store.Cash, ledger.Sum(row => row.CashDelta));
        Assert.Equal(store.Debt, ledger.Sum(row => row.DebtDelta));
        Assert.Equal(store.Revenue, ledger.Sum(row => row.RevenueDelta));
        Assert.Equal(store.Profit, ledger.Sum(row => row.ProfitDelta));
        Assert.Equal(store.Reserved, store.Orders.Sum(o => o.Quantity * o.UnitCost));
        Assert.InRange(store.FreeCash, 0L, store.Cash);
        Assert.InRange(store.OccupiedCapacity, 0, store.Capacity);
        foreach (var product in store.Products)
        {
            Assert.Equal(product.Stock, ledger.Where(r => r.ProductId == product.Id).Sum(r => r.QuantityDelta));
            Assert.Equal(product.Incoming, store.Orders.Where(o => o.ProductId == product.Id).Sum(o => o.Quantity));
        }
        Assert.Equal(ledger.Count, ledger.Select(row => row.Id).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, ledger.Count).Select(i => (long)i), ledger.Select(row => row.Sequence));
    }

    [Fact]
    public void ProductionKioskMatchesFirstDayOfIndependentBalanceModel()
    {
        var engine = Production();
        var state = engine.Create(Save);
        var opening = engine.SnapshotStore(state);
        Assert.Equal(5, opening.Products.Count);
        Assert.Equal(38, opening.OccupiedCapacity);
        Assert.Equal(220_000L, opening.Cash);
        Assert.Equal(132_000L, opening.Products.Sum(p => p.Cost * p.Stock));
        Assert.Throws<GameRuleException>(() => engine.PreviewOrder(state, "eggs", 1));

        engine.AdvanceTo(state, Day);
        var store = engine.SnapshotStore(state);
        Assert.Equal(430_800L, store.Cash);
        Assert.Equal(232_800L, store.Revenue);
        Assert.Equal(78_800L, store.Profit);
        Assert.Equal(116, store.RequestedUnits);
        Assert.Equal(38, store.SoldUnits);
        Assert.Equal(67, store.LostStockUnits);
        Assert.Equal(11, store.LostQueueUnits);
        Assert.Equal(17, store.PriceRefusedUnits);
        Assert.Empty(store.Queue);
        Assert.Equal(39, state.LastOperationSequence);
        var firstSale = state.PendingOperations.First(op => op.Type == "sale");
        Assert.Equal((8 * Minute, "milk", -1, 7_600L), (firstSale.GameTimeMilliseconds,
            firstSale.ProductId, firstSale.QuantityDelta, firstSale.CashDelta));
        Assert.All(state.PendingOperations, row => Assert.Equal(1, row.TradingDay));
        Reconcile(store, state.PendingOperations);
    }

    [Fact]
    public void OrdersReserveBothCashAndCapacityAndRejectWithoutMutation()
    {
        var engine = Production();
        var state = engine.Create(Save);
        var preview = engine.PreviewOrder(state, "bread", 10);
        Assert.True(preview.CanOrder);
        Assert.Equal(32_000L, preview.ReservedAfter);
        Assert.Equal(188_000L, preview.FreeCashAfter);
        Assert.Equal(112, preview.FreeCapacityAfter);
        engine.PlaceOrder(state, "bread", 10, Order);
        var limited = engine.PreviewOrder(state, "bread", 59);
        Assert.False(limited.CanOrder);
        Assert.Equal(58, limited.MaximumQuantity);
        Assert.Equal(220_000L, engine.SnapshotStore(state).Cash);
        Assert.Equal(10, engine.SnapshotStore(state).Products.Single(p => p.Id == "bread").Stock);
        string before = JsonSerializer.Serialize(state);
        int pending = state.PendingOperations.Count;
        var error = Assert.Throws<GameRuleException>(() => engine.PlaceOrder(state, "bread", 59, Guid.NewGuid()));
        Assert.Equal(58, error.MaximumQuantity);
        Assert.Throws<GameRuleException>(() => engine.PlaceOrder(state, "bread", 1, Order));
        Assert.Throws<GameRuleException>(() => engine.PlaceOrder(state, "bread", 0, Guid.NewGuid()));
        Assert.Throws<GameRuleException>(() => engine.ChangePrice(state, "bread", 3_199L));
        Assert.Throws<GameRuleException>(() => engine.ChangePrice(state, "bread", 11_001L));
        Assert.Equal(before, JsonSerializer.Serialize(state));
        Assert.Equal(pending, state.PendingOperations.Count);
        var roomyWallet = Bread(capacity: 12);
        Assert.Equal(2, roomyWallet.PreviewOrder(roomyWallet.Create(Save), "bread", 3).MaximumQuantity);
    }

    [Fact]
    public void DeliveryAtFractionalMinutePostsJustOnceAndInOrderAfterRestore()
    {
        var engine = Bread(visits: 0);
        var state = engine.Create(Save);
        engine.AdvanceTo(state, 123);
        var second = Guid.NewGuid();
        engine.PlaceOrder(state, "bread", 10, Order);
        engine.PlaceOrder(state, "bread", 1, second);
        long due = 30 * Minute + 123;
        engine.AdvanceTo(state, due - 1);
        var previous = state.PendingOperations.ToArray();
        var restored = Restore(state);
        Assert.Empty(restored.PendingOperations);
        engine.AdvanceTo(restored, due);
        engine.AdvanceTo(restored, due);
        Assert.Equal(new Guid?[] { Order, second }, restored.PendingOperations.Select(op => op.RelatedId));
        Assert.All(restored.PendingOperations, op => Assert.Equal(due, op.GameTimeMilliseconds));
        var store = engine.SnapshotStore(restored);
        Assert.Empty(store.Orders);
        Assert.Equal(21, store.Products.Single().Stock);
        Assert.Equal(184_800L, store.Cash);
        Assert.Equal(0L, store.Reserved);
        Reconcile(store, previous.Concat(restored.PendingOperations).ToArray());
    }

    [Fact]
    public void CustomerKeepsQuotedPriceAndDeliveryPrecedesService()
    {
        var engine = Bread(stock: 1, service: 2, delivery: 2);
        var state = engine.Create(Save);
        engine.PlaceOrder(state, "bread", 10, Order);
        engine.AdvanceTo(state, Minute);
        var waiting = Assert.Single(engine.SnapshotStore(state).Queue);
        Assert.Equal(5_500L, waiting.QuotedPrice);
        engine.ChangePrice(state, "bread", 11_000L);
        engine.AdvanceTo(state, 2 * Minute);
        var atTwo = state.PendingOperations.Where(o => o.GameTimeMilliseconds == 2 * Minute).ToArray();
        Assert.Equal(new[] { "delivery", "sale" }, atTwo.Select(o => o.Type));
        Assert.Equal(waiting.Id, atTwo[1].RelatedId);
        Assert.Equal(5_500L, atTwo[1].CashDelta);
        Assert.Equal(11_000L, Assert.Single(engine.SnapshotStore(state).Queue).QuotedPrice);
        Reconcile(engine.SnapshotStore(state), state.PendingOperations);
    }

    [Fact]
    public void PatienceExpiresBeforeServiceAndPartialBasketRecordsBothOutcomes()
    {
        var engine = Bread(stock: 1, service: 2, patience: 1, basketPercent: 100);
        var state = engine.Create(Save);
        engine.AdvanceTo(state, 2 * Minute);
        var store = engine.SnapshotStore(state);
        Assert.Equal(6, store.RequestedUnits);
        Assert.Equal(1, store.SoldUnits);
        Assert.Equal(3, store.LostStockUnits);
        Assert.Equal(2, store.LostQueueUnits);
        Assert.Empty(store.Queue);
        Assert.Single(state.PendingOperations, op => op.Type == "sale");
        Assert.Contains(state.Activity, a => a.Type == "patience_expired" && a.Quantity == 2);
        Reconcile(store, state.PendingOperations);
    }

    [Fact]
    public void DayBoundaryClosesThenDeliversAndLeavesCashierReadyForMorningSlot()
    {
        var engine = Bread(day: 3, delivery: 3, service: 7, places: 1);
        var state = engine.Create(Save);
        engine.PlaceOrder(state, "bread", 1, Order);
        long boundary = 3 * Minute;
        engine.AdvanceTo(state, boundary);
        var closed = engine.SnapshotStore(state);
        Assert.Empty(closed.Queue);
        Assert.Equal(1, closed.SoldUnits);
        Assert.Equal(2, closed.LostQueueUnits);
        Assert.Contains(state.Activity, a => a.Type == "queue_full");
        Assert.Contains(state.Activity, a => a.Type == "closing_queue");
        var rows = state.PendingOperations.Where(op => op.GameTimeMilliseconds == boundary).ToArray();
        Assert.Equal(new[] { "operating_expense", "arrears_payment", "delivery" }, rows.Select(op => op.Type));
        Assert.Equal(new[] { 1, 1, 2 }, rows.Select(op => op.TradingDay));
        var restored = Restore(state);
        engine.AdvanceTo(restored, boundary);
        Assert.Empty(restored.PendingOperations);
        engine.ChangePrice(restored, "bread", 6_000L);
        engine.AdvanceTo(restored, boundary + 1);
        var sale = Assert.Single(restored.PendingOperations);
        Assert.Equal(("sale", 2, boundary, 6_000L), (sale.Type, sale.TradingDay, sale.GameTimeMilliseconds, sale.CashDelta));
    }

    [Fact]
    public void UnpaidDaySuspendsTradeAndPreservesSupplierMoneyAndDeliveries()
    {
        var engine = Bread(visits: 0, stock: 0, cash: 10_000, day: 5, delivery: 6);
        var state = engine.Create(Save);
        engine.PlaceOrder(state, "bread", 3, Order);
        engine.AdvanceTo(state, 5 * Minute);
        var closed = engine.SnapshotStore(state);
        Assert.True(closed.TradingSuspended);
        Assert.Equal(9_600L, closed.Cash);
        Assert.Equal(9_600L, closed.Reserved);
        Assert.Equal(21_600L, closed.Debt);
        Assert.False(engine.PreviewOrder(state, "bread", 1).CanOrder);
        Assert.Equal("trading_suspended",
            Assert.Throws<GameRuleException>(() => engine.PlaceOrder(state, "bread", 1, Guid.NewGuid())).Code);
        engine.AdvanceTo(state, 20 * Minute);
        var later = engine.SnapshotStore(state);
        Assert.Equal(0L, later.Cash);
        Assert.Equal(3, later.Products.Single().Stock);
        Assert.Equal(21_600L, later.Debt);
        Assert.Single(state.PendingOperations, op => op.Type == "operating_expense");
        Reconcile(later, state.PendingOperations);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(4815)]
    [InlineData(-42)]
    public void ChunkingAndJsonRestorationPreserveAllBusinessEvents(int seed)
    {
        var engine = Production();
        var whole = engine.Create(Save, seed);
        var chunked = engine.Create(Save, seed);
        engine.PlaceOrder(whole, "water", 13, Order);
        engine.PlaceOrder(chunked, "water", 13, Order);
        long target = 2 * Day + 17 * Minute + 28;
        engine.AdvanceTo(whole, target);
        var ledger = new List<OperationDto>();
        foreach (long end in new[] { 1L, Minute - 1, Minute, 123_456, 30 * Minute, Day, Day + 1, target })
        {
            engine.AdvanceTo(chunked, end);
            ledger.AddRange(chunked.PendingOperations);
            chunked = Restore(chunked);
        }
        Assert.Equal(JsonSerializer.Serialize(whole), JsonSerializer.Serialize(chunked));
        Assert.Equal(whole.PendingOperations.ToArray(), ledger.ToArray());
        Reconcile(engine.SnapshotStore(chunked), ledger);
        Assert.Equal(100, chunked.Activity.Count);
    }

    [Fact]
    public void AcceptanceFixtureReconcilesReservationDeliveryAndThreeActualCustomers()
    {
        var engine = Bread(service: 1, firstArrival: 31, cash: 100_000, cost: 5_000, reference: 8_000);
        var state = engine.Create(Save);
        engine.PlaceOrder(state, "bread", 4, Order);
        var ordered = engine.SnapshotStore(state);
        Assert.Equal((100_000L, 20_000L, 10), (ordered.Cash, ordered.Reserved, ordered.Products.Single().Stock));
        engine.AdvanceTo(state, 30 * Minute);
        var delivered = engine.SnapshotStore(state);
        Assert.Equal((80_000L, 0L, 14), (delivered.Cash, delivered.Reserved, delivered.Products.Single().Stock));
        engine.AdvanceTo(state, 33 * Minute);
        var sold = engine.SnapshotStore(state);
        Assert.Equal((104_000L, 11, 24_000L, 9_000L),
            (sold.Cash, sold.Products.Single().Stock, sold.Revenue, sold.Profit));
        Assert.Equal(3, state.PendingOperations.Count(op => op.Type == "sale"));
        Reconcile(sold, state.PendingOperations);

        var limited = Bread(cash: 10_000, cost: 5_000, reference: 8_000);
        var preview = limited.PreviewOrder(limited.Create(Save), "bread", 3);
        Assert.False(preview.CanOrder);
        Assert.Equal(2, preview.MaximumQuantity);
        Assert.Contains("50,00 ₽", preview.LimitingReason!);
    }

    [Fact]
    public void LateOverflowRollsBackWorldAndPendingLedger()
    {
        var engine = Bread(stock: 10, cash: long.MaxValue);
        var state = engine.Create(Save);
        string before = JsonSerializer.Serialize(state);
        var opening = state.PendingOperations.ToArray();
        Assert.Throws<OverflowException>(() => engine.AdvanceTo(state, Minute));
        Assert.Equal(before, JsonSerializer.Serialize(state));
        Assert.Equal(opening, state.PendingOperations.ToArray());
        Assert.Throws<GameRuleException>(() => engine.AdvanceTo(state, -1));
        Assert.Throws<OverflowException>(() => engine.AdvanceTo(state, long.MaxValue));
        Assert.Equal(before, JsonSerializer.Serialize(state));
    }
}

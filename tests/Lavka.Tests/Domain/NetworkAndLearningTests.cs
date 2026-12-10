using System.Text.Json;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Domain;

namespace Lavka.Tests.Domain;

public sealed class NetworkAndLearningTests
{
    private const long Minute = 60_000;
    private const long Day = 720 * Minute;
    private static readonly Guid Save = Guid.Parse("10f886ea-b6b6-47c8-9238-83c33ce77c70");
    private static string Config => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json"));
    private static GameEngine Engine() => new(EconomyConfig.Load(Config));
    private static GameCommandDto Cmd(string kind, string storeId = "home") => new(Guid.NewGuid(), Guid.Empty, 0, kind, storeId);

    private static void EnableRules(GameEngine engine, GameState world)
    {
        foreach (var store in engine.SnapshotStores(world))
            foreach (var p in store.Products.Where(p => !p.Rule!.Enabled))
                engine.Execute(world, Cmd(GameCommands.Rule, store.Id) with
                {
                    ProductId = p.Id, Enabled = true, Threshold = p.Rule!.RecommendedThreshold
                });
    }

    [Fact]
    public void PlayerCanDevelopBothStagesAndOpenBranchWithoutCombiningTheirAccounts()
    {
        var engine = Engine();
        var world = engine.Create(Save);
        Assert.Throws<GameRuleException>(() => engine.Execute(world, Cmd(GameCommands.Upgrade)));
        EnableRules(engine, world);
        engine.AdvanceTo(world, 2 * Day);
        var shelfBefore = world.Kiosk.Shelves["bread"];
        var learned = world.Kiosk.Policies["bread"].Current;
        var inTransit = world.Kiosk.Orders.ToArray();
        Assert.True(Assert.Single(engine.SnapshotProgression(world)).CanExecute);
        engine.Execute(world, Cmd(GameCommands.Upgrade));
        Assert.Equal("shop", world.Kiosk.Stage);
        Assert.Equal(38_000L, world.Kiosk.Today.Fee);
        Assert.Equal(shelfBefore, world.Kiosk.Shelves["bread"]);
        Assert.Equal(learned, world.Kiosk.Policies["bread"].Current);
        Assert.Equal(inTransit, world.Kiosk.Orders.ToArray());
        Assert.False(world.Kiosk.Policies["eggs"].Enabled);
        EnableRules(engine, world);
        for (var day = 3; day <= 10 && !Assert.Single(engine.SnapshotProgression(world)).CanExecute; day++)
            engine.AdvanceTo(world, day * Day);
        var expand = Cmd(GameCommands.OpenBranch);
        long cashBefore = world.Kiosk.Cash;
        engine.Execute(world, expand);
        Assert.Equal(cashBefore - 850_000L, world.Kiosk.Cash);
        var station = Assert.Single(engine.SnapshotStores(world), s => s.Id == "station");
        Assert.Equal(300_000L, station.Cash);
        Assert.Equal(10, station.Products.Count);
        Assert.All(station.Products, p => { Assert.Equal(0, p.Stock); Assert.False(p.Rule!.Enabled); });
        var pair = world.PendingOperations.Where(o => o.RelatedId == expand.CommandId && o.Type.StartsWith("transfer-")).ToArray();
        Assert.Equal(2, pair.Length);
        Assert.Equal(0L, pair.Sum(o => o.CashDelta));
        Assert.Equal(0L, pair.Sum(o => o.ProfitDelta));
        engine.ChangePrice(world, "station", "milk", 9_000);
        Assert.Equal(7_600L, world.Kiosk.Shelves["milk"].Price);
        engine.PlaceOrder(world, "station", "milk", 5, Guid.NewGuid());
        Assert.False(engine.PreviewMoney(world, new(GameCommands.Transfer, 300_000, "station", "home")).CanExecute);
        engine.ValidateState(world);
    }

    [Fact]
    public void MiddayUpgradeKeepsLockedTariffAndSkipsTrainingAndProfitQualificationOnce()
    {
        var engine = Engine();
        var world = engine.Create(Save);
        EnableRules(engine, world);
        engine.AdvanceTo(world, 2 * Day + Minute);
        long previousVersion = world.Kiosk.Policies["bread"].Version;
        var queue = world.Kiosk.Queue.ToArray();
        engine.Execute(world, Cmd(GameCommands.Upgrade));
        Assert.Equal(queue, world.Kiosk.Queue.ToArray());
        Assert.Equal(22_000L, world.Kiosk.Today.Fee);
        Assert.False(world.Kiosk.Today.FullDay);
        engine.AdvanceTo(world, 3 * Day);
        Assert.Equal(previousVersion, world.Kiosk.Policies["bread"].Version);
        Assert.Equal(0, world.Kiosk.ProfitableShopDays);
        Assert.Equal(22_000L, world.PendingDayResults.Single(r => r.TradingDay == 3).OperatingCost);
        Assert.Equal(38_000L, world.Kiosk.Today.Fee);
        Assert.True(world.Kiosk.Today.FullDay);
    }

    [Fact]
    public void RuleUsesAcceptedUnitsOnEmptyShelvesAndResetSkipsOnlyItsPartialDay()
    {
        var engine = Engine();
        var world = engine.Create(Save);
        var rule = Cmd(GameCommands.Rule) with { ProductId = "bread", Enabled = true, Threshold = 9, CoveragePercent = 100 };
        engine.Execute(world, rule);
        engine.AdvanceTo(world, Day);
        var accepted = world.PendingDemandEvents.Where(e => e.ProductId == "bread" && e.Type == "accepted").Sum(e => e.Quantity);
        var sample = Assert.Single(world.PendingForecastChanges, f => f.ProductId == "bread");
        Assert.Equal(accepted, sample.ObservedUnits);
        Assert.Equal((3 * 2600 + accepted * 100 + 2) / 4, sample.CurrentHundredths);
        var ordered = world.PendingRuleDecisions.First(d => d.OrderedQuantity > 0);
        var order = Assert.Single(world.PendingOperations, r => r.Type == "order" && r.RelatedId == ordered.OrderId);
        Assert.Equal(ordered.DesiredQuantity, ordered.TargetStock - ordered.Stock - ordered.Incoming);
        Assert.Equal(ordered.OrderedQuantity, order.OrderedQuantity);
        Assert.Equal(0, order.QuantityDelta);
        engine.AdvanceTo(world, Day + Minute);
        long ledgerCursor = world.LastOperationSequence;
        var inTransit = world.Kiosk.Orders.ToArray();
        engine.Execute(world, Cmd(GameCommands.ResetForecast) with { ProductId = "bread" });
        Assert.Equal(ledgerCursor, world.LastOperationSequence);
        Assert.Equal(inTransit, world.Kiosk.Orders.ToArray());
        var saved = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        engine.AdvanceTo(saved, 2 * Day);
        Assert.Equal(2600, saved.Kiosk.Policies["bread"].Current);
        Assert.Equal(0, saved.Kiosk.Policies["bread"].SampleDays);
        Assert.Equal(2, saved.Kiosk.Policies["milk"].SampleDays);
        engine.AdvanceTo(saved, 3 * Day);
        Assert.Equal(1, saved.Kiosk.Policies["bread"].SampleDays);
        Assert.Single(saved.PendingForecastChanges, f => f.ProductId == "bread");
        engine.ValidateState(saved);
    }

    [Fact]
    public void WalletReturnDoesNotRestoreTheLifetimeWithdrawalAllowance()
    {
        var engine = Engine();
        var world = engine.Create(Save);
        Assert.False(engine.PreviewMoney(world, new(GameCommands.Withdraw, 1)).CanExecute);
        EnableRules(engine, world);
        engine.AdvanceTo(world, Day);
        long profit = world.Kiosk.Profit;
        long maximum = engine.SnapshotStore(world).FinanceLimits!.MaximumWithdrawal;
        Assert.True(maximum >= 10_000);
        var before = JsonSerializer.Serialize(world);
        Assert.Throws<GameRuleException>(() => engine.Execute(world, Cmd(GameCommands.Withdraw) with { Amount = maximum + 1 }));
        Assert.Equal(before, JsonSerializer.Serialize(world));
        engine.Execute(world, Cmd(GameCommands.Withdraw) with { Amount = 10_000 });
        engine.Execute(world, Cmd(GameCommands.Redeposit) with { Amount = 2_500 });
        Assert.Equal(new WalletDto(7_500, 10_000, 2_500), engine.SnapshotWallet(world));
        Assert.Equal(profit, world.Kiosk.Profit);
        Assert.All(world.PendingOperations.Where(o => o.Type is "withdrawal" or "owner-contribution"),
            o => Assert.Equal(-o.CashDelta, o.WalletDelta));
        Assert.True(engine.SnapshotStore(world).FinanceLimits!.MaximumWithdrawal <= profit - 10_000);
    }

    [Fact]
    public void RecoveryContributionRepaysDebtAndResumeIsExplicit()
    {
        var config = JsonNode.Parse(Config)!;
        config["startCash"] = 1000;
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 0;
        var engine = new GameEngine(EconomyConfig.Load(config.ToJsonString()));
        var world = engine.Create(Save);
        engine.AdvanceTo(world, Day);
        Assert.True(world.Kiosk.Suspended);
        Assert.Equal(21_000L, world.Kiosk.Debt);
        engine.AdvanceTo(world, 2 * Day);
        Assert.False(world.PendingDayResults.Last().HadTrading);
        Assert.Equal(21_000L, world.Kiosk.Debt);
        var work = Cmd(GameCommands.OutsideWork);
        engine.Execute(world, work);
        Assert.Throws<GameRuleException>(() => engine.Execute(world, Cmd(GameCommands.OutsideWork)));
        engine.AdvanceTo(world, 2 * Day + 60 * Minute);
        Assert.True(world.Kiosk.Suspended);
        Assert.Equal(0L, world.Kiosk.Debt);
        Assert.Equal(39_000L, world.Kiosk.Cash);
        Assert.Equal(-22_000L, world.Kiosk.Profit);
        Assert.Contains(world.PendingOperations, o => o.Type == "arrears_payment" && o.RelatedId == work.CommandId);
        Assert.Throws<GameRuleException>(() => engine.Execute(world, Cmd(GameCommands.OutsideWork)));
        engine.Execute(world, Cmd(GameCommands.Resume));
        Assert.False(world.Kiosk.Today.FullDay);
        engine.PlaceOrder(world, "bread", 5, Guid.NewGuid());
        engine.AdvanceTo(world, 3 * Day);
        Assert.Equal(22_000L, world.PendingDayResults.Last().OperatingCost);
        Assert.Equal(1, world.Kiosk.Policies["bread"].SampleDays);
        engine.ValidateState(world);
    }

    [Fact]
    public void PreparedNetworkUsesTheSameEngineAndSequenceIdsAfterCopyAndChunking()
    {
        var engine = Engine();
        var world = engine.CreatePreparedNetwork(Save);
        var copy = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        copy.SaveId = Guid.NewGuid();
        world.PendingOperations.Clear();
        engine.AdvanceTo(world, 2 * Day);
        foreach (long end in new[] { 1, 19 * Minute, Day, Day + 1, 2 * Day }) engine.AdvanceTo(copy, end);
        Assert.Equal(world.PendingOperations.ToArray(), copy.PendingOperations.ToArray());
        Assert.Equal(world.PendingRuleDecisions.ToArray(), copy.PendingRuleDecisions.ToArray());
        Assert.Equal(world.PendingForecastChanges.ToArray(), copy.PendingForecastChanges.ToArray());
        Assert.Equal(world.PendingDemandEvents.ToArray(), copy.PendingDemandEvents.ToArray());
        Assert.Equal(world.PendingDayResults.ToArray(), copy.PendingDayResults.ToArray());
        foreach (var b in copy.PendingDemandEvents.GroupBy(e => (e.StoreId, e.BasketId)))
        {
            if (b.Any(e => e.Type == "price-refused")) { Assert.Single(b); continue; }
            int accepted = Assert.Single(b, e => e.Type == "accepted").Quantity;
            Assert.Equal(accepted, b.Where(e => e.Type != "accepted").Sum(e => e.Quantity));
        }
        Assert.Equal(4, copy.PendingDayResults.Count);
        engine.ValidateState(copy);
    }

    [Fact]
    public void SixtyPreparedNetworkDaysReconcileBothStoresAndExceedTenThousandBusinessRows()
    {
        var engine = Engine();
        var world = engine.CreatePreparedNetwork(Save, seed: 4815);
        long openingSequence = world.LastOperationSequence;
        for (int day = 1; day <= 60; day++)
        {
            engine.AdvanceTo(world, day * Day);
            engine.ValidateState(world);
        }

        var rows = world.PendingOperations;
        int newBusinessRows = rows.Count(row => row.Sequence > openingSequence &&
            row.Type is "sale" or "delivery" or "operating_expense" or "arrears_payment");
        Assert.True(newBusinessRows >= 10_000, $"За 60 дней получено {newBusinessRows} денежных и товарных строк.");
        Assert.Equal(120, world.PendingDayResults.Count);
        Assert.Equal(rows.Count, rows.Select(row => row.Id).Distinct().Count());

        // Replay the ledger from zero, including opening stock. A supplier order occupies cash
        // and storage immediately and releases exactly its own reservation when delivered.
        var stores = engine.SnapshotStores(world);
        Assert.Equal(new[] { "home", "station" }, stores.Select(s => s.Id).ToArray());
        foreach (var store in stores)
        {
            long cash = 0, debt = 0, profit = 0, revenue = 0;
            var stock = store.Products.ToDictionary(p => p.Id, _ => 0);
            var orders = new Dictionary<Guid, (string ProductId, int Quantity, long UnitCost)>();
            foreach (var row in rows.Where(row => row.StoreId == store.Id))
            {
                cash += row.CashDelta;
                debt += row.DebtDelta;
                revenue += row.RevenueDelta;
                profit += row.ProfitDelta;
                if (row.ProductId is { } product)
                {
                    stock[product] += row.QuantityDelta;
                    Assert.True(stock[product] >= 0);
                    Assert.Equal(stock[product], row.StockAfter);
                }
                if (row.Type == "order")
                {
                    Assert.True(row.OrderedQuantity > 0);
                    Assert.Equal(0L, row.CashDelta);
                    Assert.Equal(0, row.QuantityDelta);
                    orders.Add(row.RelatedId!.Value, (row.ProductId!, row.OrderedQuantity, row.UnitCost));
                }
                if (row.Type == "delivery")
                {
                    Assert.True(orders.Remove(row.RelatedId!.Value, out var order));
                    Assert.Equal(order.ProductId, row.ProductId);
                    Assert.Equal(order.Quantity, row.QuantityDelta);
                    Assert.Equal(-order.Quantity * order.UnitCost, row.CashDelta);
                }
                long reserved = orders.Values.Sum(o => o.Quantity * o.UnitCost);
                int occupied = stock.Values.Sum() + orders.Values.Sum(o => o.Quantity);
                Assert.Equal(cash, row.CashAfter);
                Assert.True(cash >= reserved);
                Assert.True(debt >= 0);
                Assert.InRange(occupied, 0, store.Capacity);
            }
            Assert.Equal((cash, debt, revenue, profit), (store.Cash, store.Debt, store.Revenue, store.Profit));
            Assert.Equal(cash - orders.Values.Sum(o => o.Quantity * o.UnitCost), store.FreeCash);
            Assert.Equal(orders.Count, store.Orders.Count);
            foreach (var p in store.Products)
            {
                Assert.Equal(stock[p.Id], p.Stock);
                Assert.Equal(orders.Values.Where(o => o.ProductId == p.Id).Sum(o => o.Quantity), p.Incoming);
            }
        }
        long wallet = 0;
        foreach (var row in rows)
        {
            wallet += row.WalletDelta;
            Assert.Equal(wallet, row.WalletAfter);
        }
        Assert.Equal(wallet, engine.SnapshotWallet(world).Balance);
    }

    [Theory]
    [InlineData(160, 102_000L, 134, 4)]
    [InlineData(30, 220_000L, 4, 29)]
    [InlineData(30, 102_000L, 4, 4)]
    public void RulesShareCapacityAndMoneyAndCountThePreviousChecksIncomingOrders(
        int capacity, long cash, int expectedSpace, int expectedBudget)
    {
        var config = JsonNode.Parse(Config)!;
        config["startCash"] = cash;
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 0;
        config["stages"]!["kiosk"]!["capacityUnits"] = capacity;
        foreach (var p in config["products"]!.AsArray()) p!["openingStock"] = 0;
        var engine = new GameEngine(EconomyConfig.Load(config.ToJsonString()));
        var world = engine.Create(Save);
        // Enable in reverse catalog order. Bread must still be evaluated first.
        foreach (var (id, threshold) in new[] { ("milk", 6), ("bread", 7) })
            engine.Execute(world, Cmd(GameCommands.Rule) with { ProductId = id, Enabled = true, Threshold = threshold });
        engine.AdvanceTo(world, 1);
        var first = world.PendingRuleDecisions;
        Assert.Equal(new[] { "bread", "milk" }, first.Select(r => r.ProductId).ToArray());
        Assert.Equal(26, first[0].OrderedQuantity);
        Assert.Equal(22, first[1].DesiredQuantity);
        Assert.Equal(4, first[1].OrderedQuantity);
        Assert.Equal(expectedSpace, first[1].CapacityLimit);
        Assert.Equal(expectedBudget, first[1].BudgetLimit);
        Assert.Equal(102_000L, engine.SnapshotStore(world).Reserved);

        engine.AdvanceTo(world, 15 * Minute);
        var second = world.PendingRuleDecisions.Where(r => r.GameTimeMilliseconds == 15 * Minute).ToArray();
        Assert.Equal(2, second.Length);
        Assert.Equal((26, 0, 0), (second[0].Incoming, second[0].DesiredQuantity, second[0].OrderedQuantity));
        Assert.Equal((4, 18, 0), (second[1].Incoming, second[1].DesiredQuantity, second[1].OrderedQuantity));
        Assert.Equal(2, world.Kiosk.Orders.Count);
        Assert.Equal(2, world.PendingOperations.Count(o => o.Type == "order"));
        Assert.Equal(cash, world.Kiosk.Cash);
        Assert.Equal(0, world.Kiosk.Shelves["milk"].Stock);
        engine.ValidateState(world);
    }

    [Fact]
    public void BothStoresFinishEachPhaseBeforeTheNextPhaseStarts()
    {
        var config = JsonNode.Parse(Config)!;
        foreach (var stage in new[] { "shop", "branch" })
        {
            config["stages"]![stage]!["visitsPer100Minutes"] = 100;
            config["stages"]![stage]!["patienceMinutes"] = 1;
            config["stages"]![stage]!["serviceMinutes"] = 2;
        }
        config["price"]!["minAcceptancePercent"] = 100;
        config["price"]!["referenceAcceptancePercent"] = 100;
        var engine = new GameEngine(EconomyConfig.Load(config.ToJsonString()));
        var world = engine.CreatePreparedNetwork(Save);
        foreach (var store in engine.SnapshotStores(world))
            engine.Execute(world, Cmd(GameCommands.Rule, store.Id) with
            {
                ProductId = "bread", Enabled = true, Threshold = 26, CoveragePercent = 150
            });

        var single = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        world.PendingOperations.Clear();
        engine.AdvanceTo(world, 1);
        var atOpen = world.PendingDemandEvents.Select(e => (e.Type, e.StoreId)).ToArray();
        Assert.Equal(new[] { ("accepted", "home"), ("accepted", "station"), ("sold", "home"), ("sold", "station") }, atOpen);
        Assert.Equal(new[] { ("sale", "home"), ("sale", "station"), ("order", "home"), ("order", "station") },
            world.PendingOperations.Select(e => (e.Type, e.StoreId)).ToArray());

        engine.AdvanceTo(world, Minute);
        engine.AdvanceTo(world, 2 * Minute);
        var atTwo = world.PendingDemandEvents.Where(e => e.EventGameTimeMilliseconds == 2 * Minute)
            .Select(e => (e.Type, e.StoreId)).ToArray();
        Assert.Equal(new[] { ("patience", "home"), ("patience", "station"), ("accepted", "home"),
            ("accepted", "station"), ("sold", "home"), ("sold", "station") }, atTwo);
        engine.AdvanceTo(single, 2 * Minute);
        Assert.Equal(single.PendingDemandEvents.ToArray(), world.PendingDemandEvents.ToArray());
        Assert.Equal(single.PendingRuleDecisions.ToArray(), world.PendingRuleDecisions.ToArray());
        Assert.Equal(single.PendingOperations.ToArray(), world.PendingOperations.ToArray());
        Assert.Equal(JsonSerializer.Serialize(single), JsonSerializer.Serialize(world));
    }

    [Fact]
    public void ValidatedFeeUsesThePinnedStageAtOpening()
    {
        const long kioskFee = 27_123, shopFee = 39_123;
        var config = JsonNode.Parse(Config)!;
        config["stages"]!["kiosk"]!["operatingCost"] = kioskFee;
        config["stages"]!["shop"]!["operatingCost"] = shopFee;
        config["startCash"] = 1_000_000;
        config["upgrade"]!["days"] = 0;
        config["upgrade"]!["unitsSold"] = 0;
        var engine = new GameEngine(EconomyConfig.Load(config.ToJsonString()));
        void CheckFee(GameState world, long expected, long damaged)
        {
            Assert.Equal(expected, world.Kiosk.Today.Fee);
            engine.ValidateState(world);
            var copy = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
            copy.Kiosk.Today.Fee = damaged;
            Assert.Throws<InvalidDataException>(() => engine.ValidateState(copy));
        }

        var morning = engine.Create(Save);
        CheckFee(morning, kioskFee, 0);
        engine.Execute(morning, Cmd(GameCommands.Upgrade));
        Assert.Equal(0L, morning.Kiosk.ShopUpgradeAt);
        CheckFee(morning, shopFee, kioskFee);
        var midday = engine.Create(Save);
        engine.AdvanceTo(midday, Minute);
        engine.Execute(midday, Cmd(GameCommands.Upgrade));
        Assert.Equal(Minute, midday.Kiosk.ShopUpgradeAt);
        CheckFee(midday, kioskFee, shopFee);
        engine.AdvanceTo(midday, Day);
        Assert.Equal(kioskFee, Assert.Single(midday.PendingDayResults).OperatingCost);
        CheckFee(midday, shopFee, kioskFee);
        CheckFee(engine.CreatePreparedNetwork(Save), shopFee, kioskFee);
    }

    [Fact]
    public void CompletedIntradaySlotCannotBeReplayedAndMorningSlotRemainsPending()
    {
        var engine = Engine();
        var world = engine.Create(Save, 4815);
        engine.AdvanceTo(world, 8 * Minute);
        Assert.Contains(world.PendingOperations, row => row.Type == "sale" && row.GameTimeMilliseconds == 8 * Minute);
        Assert.Null(world.Kiosk.PendingStartSlot);
        var copy = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        copy.Kiosk.NextSlot = 8 * Minute;
        Assert.Throws<InvalidDataException>(() => engine.ValidateState(copy));
        copy.Kiosk.PendingStartSlot = 8 * Minute;
        Assert.True(copy.Kiosk.Today.FullDay);
        Assert.Equal(15 * Minute, copy.Kiosk.ReadyAt);
        Assert.Throws<InvalidDataException>(() => engine.ValidateState(copy));
        engine.ValidateState(world);
        long events = world.LastDemandSequence;
        engine.AdvanceTo(world, 8 * Minute + 1);
        Assert.Equal(events, world.LastDemandSequence);
        engine.AdvanceTo(world, Day);
        var morning = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        Assert.Equal(Day, morning.Kiosk.NextSlot);
        engine.ValidateState(morning);
        engine.AdvanceTo(morning, Day + 1);
        Assert.Equal(Day + Minute, morning.Kiosk.NextSlot);
        engine.ValidateState(morning);
    }

    [Fact]
    public void ExactMinuteResumeLeavesFirstSlotPendingAcrossSaveUntilTimeMoves()
    {
        var config = JsonNode.Parse(Config)!;
        config["startCash"] = 1_000;
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 100;
        foreach (var p in config["products"]!.AsArray()) p!["openingStock"] = 0;
        config["price"]!["minAcceptancePercent"] = 100;
        config["price"]!["referenceAcceptancePercent"] = 100;
        // Allow the owner to open a branch on the very same intraday activation slot.
        config["stages"]!["shop"]!["visitsPer100Minutes"] = 100;
        config["stages"]!["branch"]!["visitsPer100Minutes"] = 100;
        foreach (string key in new[] { "days", "unitsSold", "expense", "minRemainingCash" }) config["upgrade"]![key] = 0;
        foreach (string key in new[] { "profitableShopDays", "chainUnitsSold", "expense", "minRemainingCash" }) config["network"]![key] = 0;
        config["network"]!["branchCapital"] = 100;
        var engine = new GameEngine(EconomyConfig.Load(config.ToJsonString()));
        var world = engine.Create(Save);
        engine.AdvanceTo(world, Day);
        engine.Execute(world, Cmd(GameCommands.OutsideWork));
        long now = Day + 60 * Minute;
        engine.AdvanceTo(world, now);
        long demandBefore = world.LastDemandSequence;
        engine.Execute(world, Cmd(GameCommands.Resume));
        engine.AdvanceTo(world, now);
        Assert.Equal(demandBefore, world.LastDemandSequence);
        Assert.Equal(now, world.Kiosk.PendingStartSlot);
        Assert.Equal(now, world.Kiosk.NextSlot);
        engine.ValidateState(world);
        engine.Execute(world, Cmd(GameCommands.Upgrade));
        engine.Execute(world, Cmd(GameCommands.OpenBranch));
        Assert.Equal(now, world.Station!.PendingStartSlot);
        Assert.Equal(demandBefore, world.LastDemandSequence);
        var copy = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(world))!;
        engine.ValidateState(copy);
        engine.AdvanceTo(copy, now + 1);
        Assert.Equal(new[] { "home", "station" }, copy.PendingDemandEvents
            .Where(e => e.Type == "accepted" && e.EventGameTimeMilliseconds == now).Select(e => e.StoreId).ToArray());
        Assert.Null(copy.Station!.PendingStartSlot);
        Assert.Equal(now + Minute, copy.Station.NextSlot);
        Assert.Null(copy.Kiosk.PendingStartSlot);
        Assert.Equal(now + Minute, copy.Kiosk.NextSlot);
        engine.ValidateState(copy);
    }

    [Fact]
    public void LegacyMigrationRetainsTheExactOrderAndQueuedPriceAcrossTheBoundary()
    {
        var engine = Engine();
        var world = engine.Create(Save);
        engine.PlaceOrder(world, "bread", 1, Guid.NewGuid());
        engine.AdvanceTo(world, 12 * Minute);
        var original = engine.SnapshotStore(world);
        var rows = world.PendingOperations.ToArray();
        var json = JsonNode.Parse(JsonSerializer.Serialize(world))!.AsObject();
        foreach (var key in new[] { "FormatVersion", "DeterminismId", "Station", "DetailedDemandSinceGameMilliseconds",
            "LastDemandSequence", "LastForecastSequence", "LastRuleSequence", "Wallet", "TotalWithdrawn", "TotalRedeposited" })
            json.Remove(key);
        var home = json["Kiosk"]!.AsObject();
        foreach (var key in new[] { "Stage", "Today", "Policies", "CompletedDays", "ProfitableShopDays", "WorkId", "WorkDue", "LastWorkDay", "OpenedDay", "PendingStartSlot", "ShopUpgradeAt" })
            home.Remove(key);
        var migrated = JsonSerializer.Deserialize<GameState>(json.ToJsonString())!;
        engine.UpgradeLegacy(migrated, rows);
        engine.ValidateState(migrated);
        Assert.Equal(original.Cash, migrated.Kiosk.Cash);
        Assert.Equal(original.Queue.ToArray(), migrated.Kiosk.Queue.ToArray());
        Assert.Equal(original.Orders.ToArray(), migrated.Kiosk.Orders.ToArray());
        Assert.Equal(world.LastOperationSequence, migrated.LastOperationSequence);
        Assert.Empty(migrated.PendingOperations);
        Assert.All(migrated.Kiosk.Policies.Values, policy => Assert.False(policy.Enabled));
        engine.AdvanceTo(migrated, Day);
        Assert.All(migrated.Kiosk.Policies.Values, policy => Assert.Equal(0, policy.SampleDays));
        Assert.Single(migrated.PendingOperations, o => o.Type == "delivery");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    [Fact]
    public async Task ClosureBothProgressionTransitionsRejectExactlyOneUnmetCondition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = new SaveFolder();
        using var configRoot = new SaveFolder();
        var config = ReadClosureEconomy();
        config["startCash"] = 5_000_000;
        config["upgrade"]!["days"] = 1;
        config["upgrade"]!["unitsSold"] = 0;
        config["network"]!["profitableShopDays"] = 1;
        config["network"]!["chainUnitsSold"] = 0;
        config["stages"]!["shop"]!["operatingCost"] = 0;
        WriteClosureEconomy(configRoot.Path, config);
        var clock = new ControlledClock();
        using var host = new ConfiguredAcceptanceHost(directory.Path, configRoot.Path, clock);
        using var client = host.CreateClient();

        var kiosk = await Snapshot(client);
        await AssertOnlyMissingCondition(client, kiosk, GameCommands.Upgrade, "Завершено торговых дней", ct);
        await EnableUnlockedRules(client);
        await Visible(client, Tab, true);
        await Speed(client, 1);
        await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
        await Speed(client, 0);
        var shop = await CommitProgressionOnce(client, await Snapshot(client), GameCommands.Upgrade, ct);
        await AssertOnlyMissingCondition(client, shop, GameCommands.OpenBranch, "Полных прибыльных дней магазина", ct);
        await EnableUnlockedRules(client);
        await Speed(client, 1);
        await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
        await Speed(client, 0);
        var network = await CommitProgressionOnce(client, await Snapshot(client), GameCommands.OpenBranch, ct);
        Assert.Equal(new[] { "shop", "branch" }, network.Stores.Select(store => store.Stage));
        output.WriteLine("upgrade: one missing completed day; open-branch: one missing profitable shop day; both passed after one completed shift each");
    }

    [Fact]
    public async Task ClosureNetworkReportReconcilesAllMoneyFlowsAndWithdrawalRespectsCashLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = new SaveFolder();
        using var configRoot = new SaveFolder();
        var config = ReadClosureEconomy();
        ConfigureImmediateNetwork(config);
        config["stages"]!["shop"]!["capacityUnits"] = 800;
        config["stages"]!["shop"]!["operatingCost"] = 10_000;
        WriteClosureEconomy(configRoot.Path, config);
        var clock = new ControlledClock();
        using var host = new ConfiguredAcceptanceHost(directory.Path, configRoot.Path, clock);
        using var client = host.CreateClient();

        var start = await Snapshot(client);
        var upgrade = await Submit(client, new(Guid.NewGuid(), start.Epoch, start.CommandVersion, GameCommands.Upgrade));
        var branch = await Submit(client, new(Guid.NewGuid(), start.Epoch, upgrade.CommandVersion, GameCommands.OpenBranch));
        await Submit(client, new(Guid.NewGuid(), start.Epoch, branch.CommandVersion, GameCommands.Order,
            ProductId: "bread", Quantity: 4));
        await Visible(client, Tab, true);
        await Speed(client, 1);
        await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
        await Speed(client, 0);
        var beforeMoves = await Snapshot(client);
        var withdrawal = new GameCommandDto(Guid.NewGuid(), beforeMoves.Epoch, beforeMoves.CommandVersion,
            GameCommands.Withdraw, Amount: 1_000);
        var withdrew = await Submit(client, withdrawal);
        var transfer = new GameCommandDto(Guid.NewGuid(), beforeMoves.Epoch, withdrew.CommandVersion,
            GameCommands.Transfer, Amount: 2_000, TargetStoreId: "station");
        await Submit(client, transfer);
        var moved = await Snapshot(client);
        Assert.Equal(1_000, moved.Wallet!.Balance);
        Assert.Equal(beforeMoves.Stores.Sum(store => store.Profit), moved.Stores.Sum(store => store.Profit));
        Assert.Equal(-1_000, SqlCount(directory.Path, $"SELECT CashDelta FROM Ledger WHERE Type='withdrawal' AND json_extract(Details,'$.relatedId')='{withdrawal.CommandId:D}'"));
        Assert.Equal(1_000, SqlCount(directory.Path, $"SELECT json_extract(Details,'$.walletDelta') FROM Ledger WHERE Type='withdrawal' AND json_extract(Details,'$.relatedId')='{withdrawal.CommandId:D}'"));
        Assert.Equal(0, SqlCount(directory.Path, $"SELECT sum(CashDelta) FROM Ledger WHERE json_extract(Details,'$.relatedId')='{transfer.CommandId:D}'"));

        var report = await RequireClosureJson<BusinessReportDto>(client, "/api/v1/reports?fromDay=1&toDay=2", ct);
        Assert.True(report.CashReconciles);
        Assert.True(report.ProfitReconciles);
        Assert.All(report.Stock, item => Assert.True(item.Reconciles));
        Assert.Equal(12_800, report.PurchasePayments);
        Assert.True(report.Revenue > 0 && report.CostOfGoods > 0 && report.OperatingCost > 0);
        Assert.Equal(1_000, report.Withdrawals);
        Assert.Equal(1_000, report.ClosingWallet);
        Assert.Equal(32_000, report.TransfersIn);
        Assert.Equal(report.TransfersIn, report.TransfersOut);
        Assert.Equal(SqlCount(directory.Path, "SELECT sum(CashDelta) FROM Ledger WHERE TradingDay BETWEEN 1 AND 2"), report.ClosingCash);
        Assert.Equal(SqlCount(directory.Path, "SELECT sum(RevenueDelta) FROM Ledger WHERE TradingDay BETWEEN 1 AND 2"), report.Revenue);
        Assert.Equal(SqlCount(directory.Path, "SELECT sum(ProfitDelta) FROM Ledger WHERE TradingDay BETWEEN 1 AND 2"), report.Profit);
        Assert.Equal(SqlCount(directory.Path, """
            SELECT sum(-json_extract(Details,'$.quantityDelta') * json_extract(Details,'$.unitCost'))
            FROM Ledger WHERE Type='sale' AND TradingDay BETWEEN 1 AND 2
            """), report.CostOfGoods);
        foreach (var line in report.Stock)
        {
            Assert.Equal(SqlCount(directory.Path, $"""
                SELECT coalesce(sum(json_extract(Json,'$.quantityDelta')),0) FROM History
                WHERE Stream='op' AND Site='{line.StoreId}' AND Sku='{line.ProductId}' AND Day BETWEEN 1 AND 2
                """), line.ClosingStock);
        }

        var coffee = moved.Stores.Single(store => store.Id == "home").Products.Single(product => product.Id == "coffee");
        Assert.True(coffee.MaximumOrderQuantity > 0);
        await Submit(client, new(Guid.NewGuid(), moved.Epoch, moved.CommandVersion, GameCommands.Order,
            ProductId: coffee.Id, Quantity: coffee.MaximumOrderQuantity));
        var reserved = await Snapshot(client);
        var source = reserved.Stores.Single(store => store.Id == "home");
        var cashLimit = Math.Max(0, source.FreeCash - source.Debt - source.CurrentDayFee);
        var remainingProfit = reserved.Stores.Sum(store => store.Profit) - reserved.Wallet!.TotalWithdrawn;
        Assert.True(remainingProfit > cashLimit);
        var amount = cashLimit + 1;
        var quote = await Body<MoneyPreviewDto>(await client.PostAsJsonAsync("/api/v1/game/money-preview",
            new MoneyPreviewRequestDto(GameCommands.Withdraw, amount), ct));
        Assert.False(quote.CanExecute);
        Assert.Equal(cashLimit, quote.MaximumAmount);
        Assert.Equal(0, cashLimit);
        Assert.Contains("0,00 ₽", quote.Reason);
        var history = ReadHistoryEvidence(directory.Path, Guid.Empty);
        using var denied = await Post(client, new(Guid.NewGuid(), reserved.Epoch, reserved.CommandVersion,
            GameCommands.Withdraw, Amount: amount));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
        var refusal = await denied.Content.ReadFromJsonAsync<ApiErrorDto>(ct);
        Assert.NotNull(refusal);
        Assert.Equal("money_limit", refusal.Code);
        Assert.Equal(quote.Reason, refusal.Message);
        var after = await Snapshot(client);
        Assert.Equal(reserved.Wallet, after.Wallet);
        Assert.Equal(reserved.CommandVersion, after.CommandVersion);
        Assert.Equal(history, ReadHistoryEvidence(directory.Path, Guid.Empty));
        foreach (var store in after.Stores)
        {
            Assert.Equal(reserved.Stores.Single(item => item.Id == store.Id).Cash, store.Cash);
            Assert.Equal(SqlCount(directory.Path, $"SELECT sum(Cash) FROM History WHERE Stream='op' AND Site='{store.Id}'"), store.Cash);
        }
        Assert.Equal(after.Wallet!.Balance, SqlCount(directory.Path,
            "SELECT sum(json_extract(Details,'$.walletDelta')) FROM Ledger"));
        output.WriteLine($"networkReportRows={report.OperationCount}; closingCashKopecks={report.ClosingCash}; " +
            $"networkProfitKopecks={report.Profit}; withdrawalDenied={amount}; cashLimit={cashLimit}; remainingProfit={remainingProfit}");
    }

    [Fact]
    public async Task ClosureDebtReportAndRecoveryUseOneContinuousHttpWorld()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = new SaveFolder();
        using var configRoot = new SaveFolder();
        var config = ReadClosureEconomy();
        config["startCash"] = 20_000;
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 0;
        WriteClosureEconomy(configRoot.Path, config);
        var clock = new ControlledClock();
        using var host = new ConfiguredAcceptanceHost(directory.Path, configRoot.Path, clock);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        await Speed(client, 1);
        var beforeOrder = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(590), ct);
        var order = new GameCommandDto(Guid.NewGuid(), beforeOrder.Epoch, beforeOrder.CommandVersion,
            GameCommands.Order, ProductId: "water", Quantity: 4);
        await Submit(client, order);
        var closed = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(10), ct);
        var suspended = closed.Stores.Single();
        Assert.True(suspended.TradingSuspended);
        Assert.Equal((7_200L, 7_200L, 9_200L), (suspended.Cash, suspended.Reserved, suspended.Debt));
        Assert.Equal(order.CommandId, Assert.Single(suspended.Orders).Id);
        var closedReport = await RequireClosureJson<BusinessReportDto>(client, "/api/v1/reports?storeId=home&fromDay=1&toDay=1", ct);
        Assert.True(closedReport.CashReconciles && closedReport.ProfitReconciles);
        Assert.Equal((22_000L, 12_800L, 9_200L, 0L, -22_000L),
            (closedReport.OperatingCost, closedReport.ExpensePayments, closedReport.ClosingDebt, closedReport.CostOfGoods, closedReport.Profit));
        Assert.Equal(0, closedReport.DebtPayments);
        Assert.Equal(7_200, closedReport.ClosingCash);
        Assert.Equal(0, closedReport.ClosingWallet);
        Assert.Equal(38, closedReport.Stock.Sum(item => item.ClosingStock));
        Assert.Equal(132_000, SqlCount(directory.Path, """
            SELECT sum(json_extract(Details,'$.quantityDelta') * json_extract(Details,'$.unitCost'))
            FROM Ledger WHERE Type='opening_stock'
            """));
        Assert.Equal(1, SqlCount(directory.Path, "SELECT count(*) FROM Ledger WHERE Type='operating_expense'"));
        Assert.Equal(1, SqlCount(directory.Path, "SELECT count(*) FROM Ledger WHERE Type='arrears_payment'"));

        var delivered = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(15), ct);
        Assert.Empty(delivered.Stores.Single().Orders);
        Assert.True(delivered.Stores.Single().TradingSuspended);
        Assert.Equal(12, StoreWater(delivered, "home").Stock);
        var oldDelivery = await RequireClosureJson<OperationPageDto>(client,
            $"/api/v1/operations?type=delivery&relatedId={order.CommandId}", ct);
        Assert.Equal(-7_200, Assert.Single(oldDelivery.Items).CashDelta);
        var inactiveDay = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(585), ct);
        Assert.Equal(3, inactiveDay.TradingDay);
        var dayTwo = await RequireClosureJson<BusinessReportDto>(client, "/api/v1/reports?storeId=home&fromDay=2&toDay=2", ct);
        Assert.False(Assert.Single(dayTwo.Days).HadTrading);
        Assert.Equal(0, dayTwo.OperatingCost);
        var work = new GameCommandDto(Guid.NewGuid(), inactiveDay.Epoch, inactiveDay.CommandVersion, GameCommands.OutsideWork);
        await Submit(client, work);
        var recovery = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(50), ct);
        Assert.True(recovery.Stores.Single().TradingSuspended);
        Assert.True(recovery.Stores.Single().Recovery!.CanResume);
        Assert.Equal((50_800L, 0L, 0L, -22_000L), (recovery.Stores[0].Cash, recovery.Stores[0].Debt,
            recovery.Stores[0].Revenue, recovery.Stores[0].Profit));
        var workRows = await RequireClosureJson<OperationPageDto>(client, $"/api/v1/operations?relatedId={work.CommandId}", ct);
        Assert.Equal(new[] { "arrears_payment", "external-contribution" }, workRows.Items.Select(item => item.Type));
        Assert.Equal(new[] { -9_200L, 60_000L }, workRows.Items.Select(item => item.CashDelta));
        Assert.All(workRows.Items, item => { Assert.Equal(0, item.RevenueDelta); Assert.Equal(0, item.ProfitDelta); });
        await Submit(client, new(Guid.NewGuid(), recovery.Epoch, recovery.CommandVersion, GameCommands.Resume));
        Assert.False((await Snapshot(client)).Stores.Single().TradingSuspended);
        output.WriteLine("debtReport: charged=22000 paid=12800 debt=9200 stockUnits=38 stockCost=132000; old delivery=4 units; day2Fee=0; work=60000 debtPayment=9200 available=50800; resumed");
    }

    [Fact]
    public async Task ClosureRestoredBasketAndOrderResolveOnceAndDeliveryPrecedesSameMinuteRule()
    {
        var ct = TestContext.Current.CancellationToken;
        using var directory = new SaveFolder();
        using var configRoot = new SaveFolder();
        var config = ReadClosureEconomy();
        var bread = config["products"]![0]!.DeepClone();
        bread["openingStock"] = 10;
        bread["cost"] = 5_000;
        bread["reference"] = 8_000;
        config["products"] = new JsonArray(bread);
        config["startCash"] = 100_000;
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 100;
        config["traffic"]!["periods"] = JsonNode.Parse("[[0,720,100]]");
        config["traffic"]!["twoUnitBasketPercent"] = 0;
        config["price"]!["minAcceptancePercent"] = 100;
        config["price"]!["referenceAcceptancePercent"] = 100;
        WriteClosureEconomy(configRoot.Path, config);

        var clock = new ControlledClock();
        GameSnapshotDto paused;
        CustomerDto waiting;
        Guid orderId;
        using (var host = new ConfiguredAcceptanceHost(directory.Path, configRoot.Path, clock))
        using (var client = host.CreateClient())
        {
            var initial = await Snapshot(client);
            var order = await Submit(client, new(Guid.NewGuid(), initial.Epoch, initial.CommandVersion,
                GameCommands.Order, ProductId: "bread", Quantity: 4));
            orderId = order.RelatedId!.Value;
            await Visible(client, Tab, true);
            await Speed(client, 1);
            await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(1), ct);
            await Speed(client, 0);
            var previous = await Snapshot(client);
            waiting = Assert.Single(previous.Stores.Single().Queue);
            Assert.Equal(8_000, waiting.QuotedPrice);

            var update = new GameCommandDto(Guid.NewGuid(), previous.Epoch, previous.CommandVersion,
                GameCommands.Price, ProductId: "bread", Price: 8_100);
            await Submit(client, update);
            var latest = await Snapshot(client);
            using var stale = await Post(client, update with { CommandId = Guid.NewGuid(), Price = 8_200 });
            await AssertAcceptanceError(stale, HttpStatusCode.Conflict, "command_version", ct);
            var requote = await RequireClosureJson<ProductDto[]>(client, "/api/v1/stock?storeId=home&q=bread", ct);
            Assert.Equal(8_100, Assert.Single(requote).Price);
            var afterStale = await Snapshot(client);
            Assert.Equal(latest.CommandVersion, afterStale.CommandVersion);
            AssertSavedBusinessState(latest, afterStale);
            await Submit(client, new(Guid.NewGuid(), latest.Epoch, latest.CommandVersion,
                GameCommands.Rule, ProductId: "bread", Enabled: true, Threshold: 0));
            paused = await Snapshot(client);
        }

        using var reboot = new ConfiguredAcceptanceHost(directory.Path, configRoot.Path, clock);
        using var reopened = reboot.CreateClient();
        AssertSavedBusinessState(paused, await Snapshot(reopened));
        await Visible(reopened, Tab, true);
        await Speed(reopened, 1);
        await AdvanceAcceptanceClock(reboot, reopened, clock, TimeSpan.FromSeconds(24), ct);

        var sale = await RequireClosureJson<OperationPageDto>(reopened,
            $"/api/v1/operations?type=sale&relatedId={waiting.Id}", ct);
        Assert.Equal((-waiting.Quantity, waiting.QuotedPrice),
            (Assert.Single(sale.Items).QuantityDelta, sale.Items[0].UnitPrice));
        Assert.Equal(1, SqlCount(directory.Path, $"""
            SELECT count(*) FROM History WHERE Stream='demand' AND Kind NOT IN ('accepted','price-refused')
                AND json_extract(Json,'$.basketId')='{waiting.Id:D}'
            """));
        var delivery = await RequireClosureJson<OperationPageDto>(reopened,
            $"/api/v1/operations?type=delivery&relatedId={orderId}", ct);
        var movement = Assert.Single(delivery.Items);
        Assert.Equal(1_800_000, movement.GameTimeMilliseconds);
        Assert.Equal(4, movement.QuantityDelta);
        var decisions = await RequireClosureJson<RuleDecisionPageDto>(reopened, "/api/v1/rule-decisions?storeId=home&productId=bread", ct);
        var atDelivery = Assert.Single(decisions.Items, item => item.GameTimeMilliseconds == movement.GameTimeMilliseconds);
        Assert.Equal(movement.StockAfter, atDelivery.Stock);
        Assert.Equal(0, atDelivery.Incoming);
        Assert.Equal(0, atDelivery.OrderedQuantity);
        Assert.Equal(1, SqlCount(directory.Path, $"SELECT count(*) FROM Ledger WHERE Type='delivery' AND json_extract(Details,'$.relatedId')='{orderId:D}'"));
        output.WriteLine($"restoredBasket={waiting.Id}; soldOnceAtPrice={waiting.QuotedPrice}; latestPrice=8100; stalePrice409; " +
            $"arrivalAndRuleMs={atDelivery.GameTimeMilliseconds}; stockSeenByRule={atDelivery.Stock}; incomingSeenByRule={atDelivery.Incoming}");
    }

    [Fact]
    public async Task ClosureLocalTimezoneDoesNotAffectReplayAndDifferentSeedChangesActualDemand()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new SaveFolder();
        using var alwaysUtc = new SaveFolder();
        using var changedTimezone = new SaveFolder();
        using var anotherSeed = new SaveFolder();
        using var configRoot = new SaveFolder();
        WriteClosureEconomy(configRoot.Path, ReadClosureEconomy());

        using (var baseline = new GameHost(source.Path, new ControlledClock(), manualTicks: true))
        using (var client = baseline.CreateClient())
            Assert.Equal(4815, (await Snapshot(client)).Seed);
        CopyAcceptanceDatabase(source.Path, alwaysUtc.Path);
        CopyAcceptanceDatabase(source.Path, changedTimezone.Path);
        CopyAcceptanceDatabase(source.Path, anotherSeed.Path);

        async Task<GameSnapshotDto> Trade(string directory, bool changeZone, int? seed)
        {
            var clock = new ControlledClock();
            var provider = new ClosureZoneClock(clock);
            using var host = new ConfiguredAcceptanceHost(directory, configRoot.Path, provider);
            using var client = host.CreateClient();
            if (seed is int replacement)
            {
                var start = await Snapshot(client);
                await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync("/api/v1/game/new",
                    new NewGameDto(Guid.NewGuid(), start.Epoch, replacement), ct));
            }
            await Visible(client, Tab, true);
            await Speed(client, 1);
            var halfway = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(5), ct);
            if (changeZone)
            {
                var beforeUtc = provider.GetUtcNow();
                Assert.Equal(TimeSpan.Zero, provider.GetLocalNow().Offset);
                provider.LocalZone = TimeZoneInfo.CreateCustomTimeZone("AcceptanceZone", TimeSpan.FromHours(9),
                    "Acceptance UTC+09", "Acceptance UTC+09");
                Assert.Equal(TimeSpan.FromHours(9), provider.GetLocalNow().Offset);
                Assert.Equal(beforeUtc, provider.GetUtcNow());
                Assert.Equal(halfway.GameTimeMilliseconds, (await Snapshot(client)).GameTimeMilliseconds);
            }
            return await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(5), ct);
        }

        var reference = await Trade(alwaysUtc.Path, changeZone: false, seed: null);
        var local = await Trade(changedTimezone.Path, changeZone: true, seed: null);
        var otherSeed = await Trade(anotherSeed.Path, changeZone: false, seed: 4816);
        Assert.Equal(AcceptanceDay, reference.GameTimeMilliseconds);
        Assert.Equal(reference.GameTimeMilliseconds, local.GameTimeMilliseconds);
        Assert.Equal(reference.Clock, local.Clock);
        Assert.Equal(reference.Stores.Single().Cash, local.Stores.Single().Cash);
        Assert.Equal(BreadForecast(reference), BreadForecast(local));
        var utcHistory = ReadHistoryEvidence(alwaysUtc.Path, Guid.Empty);
        Assert.Equal(utcHistory, ReadHistoryEvidence(changedTimezone.Path, Guid.Empty));
        Assert.Equal(reference.GameTimeMilliseconds, otherSeed.GameTimeMilliseconds);
        Assert.Equal(4816, otherSeed.Seed);
        var observations = ReadDemandSignature(alwaysUtc.Path);
        var changed = ReadDemandSignature(anotherSeed.Path);
        Assert.NotEmpty(observations);
        Assert.NotEmpty(changed);
        Assert.False(observations.SequenceEqual(changed));
        output.WriteLine($"timezone UTC→UTC+09:00 with unchanged UTC clock; digest={utcHistory.Digest}; " +
            $"demand sequences differ by event time/SKU/type/quantity: seed 4815 rows={observations.Length}, seed 4816 rows={changed.Length}");
    }

    private static async Task AssertOnlyMissingCondition(HttpClient client, GameSnapshotDto state, string kind,
        string label, CancellationToken ct)
    {
        var option = Assert.Single(state.Progression!);
        var missing = Assert.Single(option.Conditions, condition => !condition.Met);
        Assert.Equal((label, 0L, 1L), (missing.Label, missing.Current, missing.Required));
        var refused = new GameCommandDto(Guid.NewGuid(), state.Epoch, state.CommandVersion, kind);
        using var response = await Post(client, refused);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiErrorDto>(ct);
        Assert.NotNull(error);
        Assert.Equal("progression_limit", error.Code);
        Assert.Contains(label, error.Message);
        var after = await Snapshot(client);
        Assert.Equal(state.CommandVersion, after.CommandVersion);
        AssertSavedBusinessState(state, after);
    }

    private static JsonNode ReadClosureEconomy() => JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json")))!;

    private static void WriteClosureEconomy(string root, JsonNode config)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "Data"));
        File.WriteAllText(Path.Combine(directory.FullName, "economy.json"), config.ToJsonString());
    }

    private static void ConfigureImmediateNetwork(JsonNode config)
    {
        var upgrade = config["upgrade"]!;
        upgrade["days"] = 0;
        upgrade["unitsSold"] = 0;
        upgrade["expense"] = 0;
        upgrade["minRemainingCash"] = 0;
        var branch = config["network"]!;
        branch["profitableShopDays"] = 0;
        branch["chainUnitsSold"] = 0;
        branch["expense"] = 0;
        branch["branchCapital"] = 30_000;
        branch["minRemainingCash"] = 0;
        config["stages"]!["branch"]!["operatingCost"] = 0;
    }

    private static async Task<T> RequireClosureJson<T>(HttpClient client, string path, CancellationToken ct) where T : class =>
        await client.GetFromJsonAsync<T>(path, ct) ?? throw new InvalidDataException($"Пустой ответ: {path}");

    private static (long Time, string Product, string Outcome, int Quantity)[] ReadDemandSignature(string directory)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "lavka.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT TimeMs, Sku, Kind, json_extract(Json,'$.quantity') FROM History WHERE Stream='demand' ORDER BY Seq";
        using var reader = query.ExecuteReader();
        var demand = new List<(long, string, string, int)>();
        while (reader.Read()) demand.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        return demand.ToArray();
    }

    private sealed class ClosureZoneClock(ControlledClock source) : TimeProvider
    {
        public TimeZoneInfo LocalZone { get; set; } = TimeZoneInfo.Utc;
        public override TimeZoneInfo LocalTimeZone => LocalZone;
        public override long TimestampFrequency => source.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => source.GetUtcNow();
        public override long GetTimestamp() => source.GetTimestamp();
    }
}

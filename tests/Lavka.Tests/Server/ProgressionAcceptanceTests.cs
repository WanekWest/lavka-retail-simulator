using System.Net;
using System.Net.Http.Json;
using Lavka.Contracts;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    [Fact]
    public async Task DefaultKioskGrowsThroughBothHttpTransitionsAndKeepsIndependentStoreStateOnRestart()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        var fixtureRoot = Environment.GetEnvironmentVariable("LAVKA_ACCEPTANCE_FIXTURES");
        GameSnapshotDto beforeRestart;
        HistoryEvidence persistedHistory;

        using (var host = new GameHost(folder.Path, clock, manualTicks: true))
        using (var client = host.CreateClient())
        {
            var initial = await Snapshot(client);
            Assert.Equal(("kiosk", 220_000L, 4815), (initial.Stores.Single().Stage, initial.Stores.Single().Cash, initial.Seed));
            ExportProgressionFixture(folder.Path, fixtureRoot, "kiosk");
            await AssertProgressionBlocked(client, initial, GameCommands.Upgrade, ct);
            await EnableUnlockedRules(client);
            await Visible(client, Tab, true);
            await Speed(client, 1);

            async Task<GameSnapshotDto> ReachThreshold(string kind)
            {
                const int maxDaysPerStage = 30;
                var world = await Snapshot(client);
                for (var day = 0; day < maxDaysPerStage; day++)
                {
                    var option = Assert.Single(world.Progression!);
                    Assert.Equal(kind, option.Kind);
                    if (option.CanExecute) return world;
                    var target = world.GameTimeMilliseconds + AcceptanceDay;
                    world = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
                    Assert.Equal(target, world.GameTimeMilliseconds);
                }
                var last = Assert.Single(world.Progression!);
                Assert.True(last.CanExecute,
                    $"Не достигли {kind} за {maxDaysPerStage} полных смен: день {world.TradingDay}. " +
                    string.Join("; ", last.Conditions.Select(item => $"{item.Label}: {item.Current}/{item.Required}")));
                return world;
            }

            var upgradeReady = await ReachThreshold(GameCommands.Upgrade);
            await Speed(client, 0);
            upgradeReady = await Snapshot(client);
            var upgraded = await CommitProgressionOnce(client, upgradeReady, GameCommands.Upgrade, ct);
            var shop = upgraded.Stores.Single();
            Assert.Equal("shop", shop.Stage);
            Assert.Equal(10, shop.Products.Count(product => product.Unlocked));
            Assert.Equal(upgradeReady.Stores[0].Orders.ToArray(), shop.Orders.ToArray());
            foreach (var original in upgradeReady.Stores[0].Products.Where(product => product.Unlocked))
            {
                var kept = shop.Products.Single(product => product.Id == original.Id);
                Assert.Equal((original.Stock, original.Price, original.Forecast), (kept.Stock, kept.Price, kept.Forecast));
            }
            ExportProgressionFixture(folder.Path, fixtureRoot, "shop");
            output.WriteLine($"shopDay={upgraded.TradingDay}; soldUnits={shop.SoldUnits}; cashKopecks={shop.Cash}; " +
                $"reservedKopecks={shop.Reserved}; completedDays={shop.CompletedDays}");

            await AssertProgressionBlocked(client, upgraded, GameCommands.OpenBranch, ct);
            await EnableUnlockedRules(client);
            await Speed(client, 1);
            var branchReady = await ReachThreshold(GameCommands.OpenBranch);
            await Speed(client, 0);
            branchReady = await Snapshot(client);
            var network = await CommitProgressionOnce(client, branchReady, GameCommands.OpenBranch, ct);
            var home = network.Stores.Single(store => store.Id == "home");
            var branch = network.Stores.Single(store => store.Id == "station");
            Assert.Equal("branch", branch.Stage);
            Assert.Equal(300_000, branch.Cash);
            Assert.All(branch.Products, product =>
            {
                Assert.Equal(0, product.Stock);
                Assert.False(product.Rule!.Enabled);
            });
            output.WriteLine($"branchDay={network.TradingDay}; homeSoldUnits={home.SoldUnits}; homeCashKopecks={home.Cash}; " +
                $"branchCashKopecks={branch.Cash}; profitableShopDays={home.ProfitableShopDays}");

            var homePrice = await Submit(client, new(Guid.NewGuid(), network.Epoch, network.CommandVersion,
                GameCommands.Price, StoreId: "home", ProductId: "water", Price: 4_000));
            Assert.Equal(3_900, StoreWater(await Snapshot(client), "station").Price);
            var branchPrice = await Submit(client, new(Guid.NewGuid(), network.Epoch, homePrice.CommandVersion,
                GameCommands.Price, StoreId: "station", ProductId: "water", Price: 4_200));
            var order = await Submit(client, new(Guid.NewGuid(), network.Epoch, branchPrice.CommandVersion,
                GameCommands.Order, StoreId: "station", ProductId: "water", Quantity: 20));
            var ordered = await Snapshot(client);
            Assert.Equal(36_000, ordered.Stores.Single(store => store.Id == "station").Reserved);
            Assert.Equal(20, StoreWater(ordered, "station").Incoming);
            Assert.Equal(StoreWater(network, "home").Incoming, StoreWater(ordered, "home").Incoming);

            await Speed(client, 1);
            await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(25), ct);
            await Speed(client, 0);
            beforeRestart = await Snapshot(client);
            var deliveries = await client.GetFromJsonAsync<OperationPageDto>(
                $"/api/v1/operations?storeId=station&productId=water&type=delivery&relatedId={order.RelatedId}", ct);
            Assert.NotNull(deliveries);
            var delivery = Assert.Single(deliveries.Items);
            Assert.Equal((20, -36_000L), (delivery.QuantityDelta, delivery.CashDelta));
            Assert.Equal(0, StoreWater(beforeRestart, "station").Incoming);
            Assert.True(StoreWater(beforeRestart, "station").Stock > 0);
            Assert.Equal(4_000, StoreWater(beforeRestart, "home").Price);
            Assert.Equal(4_200, StoreWater(beforeRestart, "station").Price);
            foreach (var store in beforeRestart.Stores)
                Assert.Equal(StoreWater(beforeRestart, store.Id).Stock, SqlCount(folder.Path, $"""
                    SELECT coalesce(sum(json_extract(Json, '$.quantityDelta')),0) FROM History
                    WHERE Scope = '00000000-0000-0000-0000-000000000000' AND Stream = 'op'
                      AND Site = '{store.Id}' AND Sku = 'water'
                    """));
            var report = await client.GetFromJsonAsync<BusinessReportDto>("/api/v1/reports", ct);
            Assert.NotNull(report);
            Assert.True(report.CashReconciles);
            Assert.All(report.Stock, item => Assert.True(item.Reconciles));
            Assert.Equal(new[] { "home", "station" }, report.Stock.Select(item => item.StoreId).Distinct().Order());
            persistedHistory = ReadHistoryEvidence(folder.Path, Guid.Empty);
        }

        using (var reopened = new GameHost(folder.Path, clock, manualTicks: true))
        using (var client = reopened.CreateClient())
        {
            var restarted = await Snapshot(client);
            Assert.Equal(beforeRestart.Epoch, restarted.Epoch);
            Assert.Equal(beforeRestart.GameTimeMilliseconds, restarted.GameTimeMilliseconds);
            Assert.Equal(0, restarted.Speed);
            Assert.Equal(beforeRestart.Stores.Select(store => (store.Id, store.Cash, store.Reserved)).ToArray(),
                restarted.Stores.Select(store => (store.Id, store.Cash, store.Reserved)).ToArray());
            foreach (var id in new[] { "home", "station" })
                Assert.Equal(StoreWater(beforeRestart, id), StoreWater(restarted, id));
            Assert.Equal(persistedHistory, ReadHistoryEvidence(folder.Path, Guid.Empty));
        }
        ExportProgressionFixture(folder.Path, fixtureRoot, "branch");
    }

    private static ProductDto StoreWater(GameSnapshotDto world, string storeId) =>
        world.Stores.Single(store => store.Id == storeId).Products.Single(product => product.Id == "water");

    private static async Task EnableUnlockedRules(HttpClient client)
    {
        var state = await Snapshot(client);
        var version = state.CommandVersion;
        foreach (var product in state.Stores.Single().Products.Where(product => product.Unlocked && !product.Rule!.Enabled))
        {
            var receipt = await Submit(client, new(Guid.NewGuid(), state.Epoch, version, GameCommands.Rule,
                ProductId: product.Id, Enabled: true, Threshold: product.Rule!.RecommendedThreshold));
            version = receipt.CommandVersion;
        }
    }

    private static async Task AssertProgressionBlocked(HttpClient client, GameSnapshotDto before, string kind, CancellationToken ct)
    {
        var option = Assert.Single(before.Progression!);
        Assert.Equal(kind, option.Kind);
        Assert.False(option.CanExecute);
        using var refusal = await Post(client, new(Guid.NewGuid(), before.Epoch, before.CommandVersion, kind));
        await AssertAcceptanceError(refusal, HttpStatusCode.UnprocessableEntity, "progression_limit", ct);
        var after = await Snapshot(client);
        Assert.Equal(before.CommandVersion, after.CommandVersion);
        AssertSavedBusinessState(before, after);
    }

    private static async Task<GameSnapshotDto> CommitProgressionOnce(HttpClient client, GameSnapshotDto before,
        string kind, CancellationToken ct)
    {
        var option = Assert.Single(before.Progression!);
        Assert.Equal(kind, option.Kind);
        Assert.True(option.CanExecute);
        var command = new GameCommandDto(Guid.NewGuid(), before.Epoch, before.CommandVersion, kind);
        var receipt = await Submit(client, command);
        Assert.Equal(receipt, await Submit(client, command));
        var after = await Snapshot(client);
        Assert.Equal(before.CommandVersion + 1, after.CommandVersion);
        Assert.Equal(before.Stores[0].Cash - option.Expense - option.TransferCapital,
            after.Stores.Single(store => store.Id == "home").Cash);
        var operations = await client.GetFromJsonAsync<OperationPageDto>($"/api/v1/operations?relatedId={command.CommandId}", ct);
        Assert.NotNull(operations);
        var expenseType = kind == GameCommands.Upgrade ? "upgrade" : "branch-setup";
        var expense = Assert.Single(operations.Items, row => row.Type == expenseType);
        Assert.Equal(-option.Expense, expense.CashDelta);
        Assert.Equal("home", expense.StoreId);
        return after;
    }

    private void ExportProgressionFixture(string databaseDirectory, string? fixtureRoot, string stage)
    {
        if (string.IsNullOrWhiteSpace(fixtureRoot)) return;
        var outputDirectory = Path.GetFullPath(Path.Combine(fixtureRoot, stage));
        Directory.CreateDirectory(outputDirectory);
        CopyAcceptanceDatabase(databaseDirectory, outputDirectory);
        output.WriteLine($"browserFixtureStage={stage}; database={Path.Combine(outputDirectory, "lavka.db")}");
    }
}

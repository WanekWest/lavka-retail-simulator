using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Server;
using Microsoft.Extensions.DependencyInjection;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    private const int AbsenceSetupWallSeconds = 2;

    [Fact]
    public async Task TwentyMinutesAwayAtFourfoldSpeedMatchAcrossLiveAndRestartedProcesses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var template = new SaveFolder();
        using var live = new SaveFolder();
        using var restarted = new SaveFolder();
        var departure = await SaveExplicitDeparture(template.Path);
        CopyAcceptanceDatabase(template.Path, live.Path);
        CopyAcceptanceDatabase(template.Path, restarted.Path);

        var liveClock = AbsenceClock();
        GameSnapshotDto liveReturn;
        using (var liveHost = new GameHost(live.Path, liveClock, manualTicks: true))
        using (var liveClient = liveHost.CreateClient())
        {
            var session = liveHost.Services.GetRequiredService<GameSession>();
            for (var slice = 0; slice < 5; slice++)
            {
                liveClock.Advance(TimeSpan.FromMinutes(4));
                await session.TickAsync(ct);
                await DrainRecovery(session, ct);
            }
            await Visible(liveClient, Tab, true);
            await DrainRecovery(session, ct);
            liveReturn = await Snapshot(liveClient);
        }

        var stoppedClock = AbsenceClock();
        stoppedClock.Advance(TimeSpan.FromMinutes(20));
        using var reboot = new GameHost(restarted.Path, stoppedClock, manualTicks: true);
        using var second = reboot.CreateClient();
        await Visible(second, Tab, true);
        await DrainRecovery(reboot.Services.GetRequiredService<GameSession>(), ct);
        var restartedReturn = await Snapshot(second);

        AssertReturnInterval(departure, liveReturn, absentMinutes: 20, creditedMinutes: 20);
        AssertReturnInterval(departure, restartedReturn, absentMinutes: 20, creditedMinutes: 20);
        AssertEquivalentReturn(liveReturn, restartedReturn);
        var history = ReadHistoryEvidence(live.Path, Guid.Empty);
        Assert.Equal(history, ReadHistoryEvidence(restarted.Path, Guid.Empty));
        output.WriteLine($"absenceMinutes=20; elapsedGameDays=2; restoredSpeed={liveReturn.Speed}; " +
            $"rows={history.AllRows}; historySha256={history.Digest}; revenueKopecks={liveReturn.ReturnSummary!.RevenueChange}");
    }

    [Fact]
    public async Task OneTwoAndFiveRestartsDuringTheSameAbsenceCreditOnlySixtyOfEightyMinutes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var template = new SaveFolder();
        var departure = await SaveExplicitDeparture(template.Path);
        HistoryEvidence? referenceHistory = null;
        GameSnapshotDto? referenceReturn = null;
        foreach (var restarts in new[] { 1, 2, 5 })
        {
            using var folder = new SaveFolder();
            CopyAcceptanceDatabase(template.Path, folder.Path);
            var clock = AbsenceClock();
            using (var beforeRestarts = new GameHost(folder.Path, clock, manualTicks: true))
            using (var beforeClient = beforeRestarts.CreateClient())
                Assert.Equal(departure.GameTimeMilliseconds, (await Snapshot(beforeClient)).GameTimeMilliseconds);

            for (var boot = 1; boot <= restarts; boot++)
            {
                clock.Advance(TimeSpan.FromMinutes(80 / restarts));
                using var host = new GameHost(folder.Path, clock, manualTicks: true);
                using var client = host.CreateClient();
                await DrainRecovery(host.Services.GetRequiredService<GameSession>(), ct);
                var credited = Math.Min(80 * boot / restarts, 60);
                Assert.Equal(credited * 60_000L,
                    SqlCount(folder.Path, "SELECT json_extract(Clock, '$.away.creditedMs') FROM Saves"));
                if (boot != restarts) continue;

                await Visible(client, Tab, true);
                var returned = await Snapshot(client);
                AssertReturnInterval(departure, returned, absentMinutes: 80, creditedMinutes: 60);
                referenceReturn ??= returned;
                AssertEquivalentReturn(referenceReturn, returned);
                var history = ReadHistoryEvidence(folder.Path, Guid.Empty);
                referenceHistory ??= history;
                Assert.Equal(referenceHistory, history);

                var summary = Assert.IsType<ReturnSummaryDto>(returned.ReturnSummary);
                for (var read = 0; read < 2; read++)
                {
                    var unchanged = await Snapshot(client);
                    Assert.Equal(summary.Id, unchanged.ReturnSummary!.Id);
                    Assert.Equal(returned.LastOperationSequence, unchanged.LastOperationSequence);
                }
                Assert.Equal(1, SqlCount(folder.Path, "SELECT json_array_length(Clock, '$.returns') FROM Saves"));
                var ack = new GameCommandDto(Guid.NewGuid(), returned.Epoch, returned.CommandVersion,
                    GameCommands.AcknowledgeReturn, SummaryId: summary.Id);
                Assert.Equal(await Submit(client, ack), await Submit(client, ack));
                var acknowledged = await Snapshot(client);
                Assert.Null(acknowledged.ReturnSummary);
                Assert.Equal(returned.GameTimeMilliseconds, acknowledged.GameTimeMilliseconds);
                Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));
                Assert.Equal(0, SqlCount(folder.Path, "SELECT json_array_length(Clock, '$.returns') FROM Saves"));
                output.WriteLine($"restarts={restarts}; absenceMinutes=80; credited=60; omitted=20; " +
                    $"summaryCountBeforeAck=1; summaryCountAfterAck=0; historySha256={history.Digest}");
            }
        }
    }

    [Theory]
    [InlineData(GameCommands.Order)]
    [InlineData(GameCommands.Rule)]
    public async Task ConcurrentValidCommandsAtTheSameVersionHaveOnlyOneEffect(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var host = new GameHost(folder.Path, new ControlledClock(), manualTicks: true);
        using var clientA = host.CreateClient();
        using var clientB = host.CreateClient();
        var before = await Snapshot(clientA);
        var basis = new GameCommandDto(Guid.NewGuid(), before.Epoch, before.CommandVersion, kind, ProductId: "water");
        var first = kind == GameCommands.Order ? basis with { Quantity = 100 } : basis with { Enabled = true, Threshold = 5 };
        var second = kind == GameCommands.Order ? basis with { CommandId = Guid.NewGuid(), Quantity = 110 }
            : basis with { CommandId = Guid.NewGuid(), Enabled = true, Threshold = 7 };
        if (kind == GameCommands.Order)
            foreach (var command in new[] { first, second })
            {
                var quote = await Body<OrderPreviewDto>(await clientA.PostAsJsonAsync("/api/v1/game/preview",
                    new OrderPreviewRequestDto("water", command.Quantity), ct));
                Assert.True(quote.CanOrder);
            }

        var requests = await Task.WhenAll(clientA.PostAsJsonAsync("/api/v1/game/commands", first, ct),
            clientB.PostAsJsonAsync("/api/v1/game/commands", second, ct));
        using var firstResponse = requests[0];
        using var secondResponse = requests[1];
        var success = Assert.Single(requests, response => response.StatusCode == HttpStatusCode.OK);
        var rejected = Assert.Single(requests, response => response.StatusCode == HttpStatusCode.Conflict);
        await AssertAcceptanceError(rejected, HttpStatusCode.Conflict, "command_version", ct);
        var receipt = await success.Content.ReadFromJsonAsync<CommandReceiptDto>(ct);
        Assert.NotNull(receipt);
        var winner = ReferenceEquals(success, firstResponse) ? first : second;
        Assert.Equal(winner.CommandId, receipt.CommandId);

        var after = await Snapshot(clientB);
        var originalStore = before.Stores.Single();
        var store = after.Stores.Single();
        var water = StoreWater(after, "home");
        Assert.Equal(before.CommandVersion + 1, after.CommandVersion);
        Assert.Equal(before.GameTimeMilliseconds, after.GameTimeMilliseconds);
        Assert.Equal(before.Wallet, after.Wallet);
        Assert.Equal(originalStore.Cash, store.Cash);
        Assert.Equal(StoreWater(before, "home").Stock, water.Stock);
        Assert.Equal(1, SqlCount(folder.Path, "SELECT count(*) FROM Receipts"));
        if (kind == GameCommands.Order)
        {
            var order = Assert.Single(store.Orders);
            Assert.Equal((winner.CommandId, winner.Quantity), (order.Id, order.Quantity));
            Assert.Equal(winner.Quantity * water.Cost, store.Reserved);
            Assert.InRange(store.Reserved, 0, store.Cash);
            Assert.Equal(1, SqlCount(folder.Path, "SELECT count(*) FROM Ledger WHERE Type = 'order'"));
        }
        else
        {
            Assert.True(water.Rule!.Enabled);
            Assert.Equal(winner.Threshold, water.Rule.Threshold);
            Assert.Equal(originalStore.Reserved, store.Reserved);
            Assert.Equal(before.LastOperationSequence, after.LastOperationSequence);
            Assert.Empty(store.Orders);
        }
    }

    [Fact]
    public async Task MoneyReferenceReconcilesReservationDeliveryAndThreeSalesInHttpSqliteAndReport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var configFolder = new SaveFolder();
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json")))!;
        var bread = config["products"]![0]!.DeepClone();
        bread["openingStock"] = 10;
        bread["cost"] = 5_000;
        bread["reference"] = 8_000;
        config["products"] = new JsonArray(bread);
        config["stages"]!["kiosk"]!["visitsPer100Minutes"] = 100;
        config["stages"]!["kiosk"]!["serviceMinutes"] = 1;
        config["traffic"]!["periods"] = JsonNode.Parse("[[0,31,0],[31,720,100]]");
        config["traffic"]!["twoUnitBasketPercent"] = 0;
        config["price"]!["minAcceptancePercent"] = 100;
        config["price"]!["referenceAcceptancePercent"] = 100;
        config["startCash"] = 100_000;
        Directory.CreateDirectory(Path.Combine(configFolder.Path, "Data"));
        File.WriteAllText(Path.Combine(configFolder.Path, "Data", "economy.json"), config.ToJsonString());

        var clock = new ControlledClock();
        using var host = new ConfiguredAcceptanceHost(folder.Path, configFolder.Path, clock);
        using var client = host.CreateClient();
        var before = await Snapshot(client);
        var quote = await Body<OrderPreviewDto>(await client.PostAsJsonAsync("/api/v1/game/preview",
            new OrderPreviewRequestDto("bread", 4), ct));
        Assert.True(quote.CanOrder);
        Assert.Equal(20_000, quote.TotalCost);
        var command = new GameCommandDto(Guid.NewGuid(), before.Epoch, before.CommandVersion,
            GameCommands.Order, ProductId: "bread", Quantity: 4);
        await Submit(client, command);
        var ordered = (await Snapshot(client)).Stores.Single();
        Assert.Equal((100_000L, 20_000L, 10, 4),
            (ordered.Cash, ordered.Reserved, ordered.Products.Single().Stock, ordered.Products.Single().Incoming));
        Assert.Equal(100_000, SqlCount(folder.Path, "SELECT sum(CashDelta) FROM Ledger"));
        Assert.Equal(4, SqlCount(folder.Path, "SELECT json_extract(Details, '$.orderedQuantity') FROM Ledger WHERE Type='order'"));

        await Visible(client, Tab, true);
        await Speed(client, 1);
        var delivered = (await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromSeconds(25), ct)).Stores.Single();
        Assert.Equal((80_000L, 0L, 14), (delivered.Cash, delivered.Reserved, delivered.Products.Single().Stock));
        Assert.Equal(-20_000, SqlCount(folder.Path, "SELECT CashDelta FROM Ledger WHERE Type='delivery'"));
        Assert.Equal(4, SqlCount(folder.Path, "SELECT json_extract(Json, '$.quantityDelta') FROM History WHERE Stream='op' AND Kind='delivery'"));
        var sold = (await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMilliseconds(2_500), ct)).Stores.Single();
        Assert.Equal((104_000L, 11, 24_000L, 9_000L), (sold.Cash, sold.Products.Single().Stock, sold.Revenue, sold.Profit));
        Assert.Equal(3, SqlCount(folder.Path, "SELECT count(*) FROM Ledger WHERE Type='sale'"));
        Assert.Equal(24_000, SqlCount(folder.Path, "SELECT sum(RevenueDelta) FROM Ledger WHERE Type='sale'"));
        Assert.Equal(9_000, SqlCount(folder.Path, "SELECT sum(ProfitDelta) FROM Ledger WHERE Type='sale'"));
        Assert.Equal(104_000, SqlCount(folder.Path, "SELECT sum(CashDelta) FROM Ledger"));
        Assert.Equal(15_000, SqlCount(folder.Path, """
            SELECT sum(-json_extract(Json, '$.quantityDelta') * json_extract(Json, '$.unitCost'))
            FROM History WHERE Stream='op' AND Kind='sale'
            """));
        Assert.Equal(11, SqlCount(folder.Path, """
            SELECT sum(json_extract(Json, '$.quantityDelta')) FROM History WHERE Stream='op' AND Sku='bread'
            """));

        var report = await client.GetFromJsonAsync<BusinessReportDto>("/api/v1/reports?storeId=home&fromDay=1&toDay=1", ct);
        Assert.NotNull(report);
        Assert.True(report.CashReconciles);
        Assert.True(report.ProfitReconciles);
        Assert.Equal((104_000L, 24_000L, 15_000L, 9_000L, 20_000L),
            (report.ClosingCash, report.Revenue, report.CostOfGoods, report.Profit, report.PurchasePayments));
        var stock = Assert.Single(report.Stock);
        Assert.True(stock.Reconciles);
        Assert.Equal(11, stock.ClosingStock);
        output.WriteLine("cashKopecks=100000→80000→104000; reservedKopecks=20000→0; stock=10→14→11; " +
            "sales=3; revenueKopecks=24000; costKopecks=15000; profitKopecks=9000");
    }

    private static ControlledClock AbsenceClock()
    {
        var clock = new ControlledClock();
        clock.Advance(TimeSpan.FromSeconds(AbsenceSetupWallSeconds));
        return clock;
    }

    private static async Task<GameSnapshotDto> SaveExplicitDeparture(string directory)
    {
        var clock = new ControlledClock();
        using var host = new GameHost(directory, clock, manualTicks: true);
        using var client = host.CreateClient();
        await EnableUnlockedRules(client);
        var original = await Snapshot(client);
        await Submit(client, new(Guid.NewGuid(), original.Epoch, original.CommandVersion, GameCommands.Order,
            ProductId: "water", Quantity: 2));
        await Visible(client, Tab, true);
        await Speed(client, 4);
        clock.Advance(TimeSpan.FromSeconds(AbsenceSetupWallSeconds));
        await Visible(client, Tab, false);
        var departure = await Snapshot(client);
        Assert.Equal(AbsenceSetupWallSeconds * 4 * 72_000L, departure.GameTimeMilliseconds);
        Assert.Null(departure.ReturnSummary);
        return departure;
    }

    private static void AssertReturnInterval(GameSnapshotDto departure, GameSnapshotDto returned,
        int absentMinutes, int creditedMinutes)
    {
        var summary = Assert.IsType<ReturnSummaryDto>(returned.ReturnSummary);
        Assert.Equal(absentMinutes * 60_000L, summary.AbsentWallMilliseconds);
        Assert.Equal(creditedMinutes * 60_000L, summary.CreditedWallMilliseconds);
        Assert.Equal((absentMinutes - creditedMinutes) * 60_000L, summary.OmittedWallMilliseconds);
        Assert.Equal(creditedMinutes * 60_000L * 72, summary.AdvancedGameMilliseconds);
        Assert.Equal(departure.GameTimeMilliseconds, summary.StartedGameTimeMilliseconds);
        Assert.Equal(departure.GameTimeMilliseconds + summary.AdvancedGameMilliseconds, returned.GameTimeMilliseconds);
        Assert.Equal(returned.GameTimeMilliseconds, summary.EndedGameTimeMilliseconds);
        Assert.Equal(departure.CommandVersion, returned.CommandVersion);
        Assert.Equal(4, returned.Speed);
        Assert.False(summary.WasPaused);
        var details = Assert.Single(summary.Stores!);
        var before = departure.Stores.Single();
        var after = returned.Stores.Single();
        Assert.Equal(after.Cash - before.Cash, summary.CashChange);
        Assert.Equal(after.Revenue - before.Revenue, summary.RevenueChange);
        Assert.Equal(summary.CashChange, details.CashChange);
        Assert.Equal(summary.RevenueChange, details.Revenue);
    }

    private static void AssertEquivalentReturn(GameSnapshotDto left, GameSnapshotDto right)
    {
        var firstSummary = Assert.IsType<ReturnSummaryDto>(left.ReturnSummary);
        var secondSummary = Assert.IsType<ReturnSummaryDto>(right.ReturnSummary);
        Assert.Equal(firstSummary with { Id = secondSummary.Id, Stores = null }, secondSummary with { Stores = null });
        Assert.Equal(firstSummary.Stores!.ToArray(), secondSummary.Stores!.ToArray());
        Assert.Equal(left.LastOperationSequence, right.LastOperationSequence);
        Assert.Equal(left.Wallet, right.Wallet);
        Assert.Equal(left.Stores.Single().Products.ToArray(), right.Stores.Single().Products.ToArray());
        Assert.Equal(left.Stores.Single().Orders.ToArray(), right.Stores.Single().Orders.ToArray());
        Assert.Equal(left.Stores.Single().Queue.ToArray(), right.Stores.Single().Queue.ToArray());
    }
}

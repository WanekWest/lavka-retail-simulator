using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    private const long AcceptanceDay = 43_200_000;

    [Fact]
    public async Task RestartUsesPinnedEconomyAndNewWorldUsesChangedInstalledEconomy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var configFolder = new SaveFolder();
        var configFile = new FileInfo(Path.Combine(configFolder.Path, "Data", "economy.json"));
        configFile.Directory!.Create();
        var original = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json"));
        File.WriteAllText(configFile.FullName, original);
        var clock = new ControlledClock();
        GameSnapshotDto before;
        HistoryEvidence history;
        using (var host = new ConfiguredAcceptanceHost(folder.Path, configFolder.Path, clock))
        using (var client = host.CreateClient())
        {
            var start = await Snapshot(client);
            Assert.Equal(EconomyDigest(original), start.EconomyHash);
            await Visible(client, Tab, true);
            await Speed(client, 1);
            await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
            await Speed(client, 0);
            var paused = await Snapshot(client);
            await Submit(client, new(Guid.NewGuid(), paused.Epoch, paused.CommandVersion,
                GameCommands.Order, ProductId: "bread", Quantity: 3));
            before = await Snapshot(client);
            Assert.Equal(3_200, Assert.Single(before.Stores.Single().Orders).UnitCost);
            history = ReadHistoryEvidence(folder.Path, Guid.Empty);
        }

        var replacement = JsonNode.Parse(original)!;
        replacement["version"] = "1.1";
        replacement["startCash"] = 300_000;
        replacement["products"]![0]!["cost"] = 3_300;
        var installed = replacement.ToJsonString();
        File.WriteAllText(configFile.FullName, installed);
        using var restarted = new ConfiguredAcceptanceHost(folder.Path, configFolder.Path, clock);
        using var active = restarted.CreateClient();
        var loaded = await Snapshot(active);
        AssertSavedBusinessState(before, loaded);
        Assert.Equal(before.EconomyHash, loaded.EconomyHash);
        Assert.Equal(before.EconomyVersion, loaded.EconomyVersion);
        Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));
        var oldQuote = await Body<OrderPreviewDto>(await active.PostAsJsonAsync("/api/v1/game/preview",
            new OrderPreviewRequestDto("bread", 1), ct));
        Assert.Equal(3_200, oldQuote.UnitCost);

        var result = await Body<WorldChangeReceiptDto>(await active.PostAsJsonAsync("/api/v1/game/new",
            new NewGameDto(Guid.NewGuid(), loaded.Epoch), ct));
        var fresh = await Snapshot(active);
        Assert.Equal("1.1", fresh.EconomyVersion);
        Assert.Equal(EconomyDigest(installed), fresh.EconomyHash);
        Assert.NotEqual(loaded.EconomyHash, fresh.EconomyHash);
        Assert.Equal(300_000, fresh.Stores.Single().Cash);
        Assert.Equal(3_300, fresh.Stores.Single().Products.Single(p => p.Id == "bread").Cost);
        Assert.Empty(fresh.Stores.Single().Orders);

        await Body<WorldChangeReceiptDto>(await active.PostAsJsonAsync($"/api/v1/backups/{result.BackupId}/restore",
            new RestoreBackupDto(Guid.NewGuid(), fresh.Epoch), ct));
        var restored = await Snapshot(active);
        Assert.Equal(before.EconomyHash, restored.EconomyHash);
        AssertSavedBusinessState(before, restored);
        Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));
    }

    [Fact]
    public async Task FailureOnIncomingTransferRollsBackBothStoresThenRetryPaysRecipientDebt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var configFolder = new SaveFolder();
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "economy.json")))!;
        config["startCash"] = 5_000_000;
        config["upgrade"]!["days"] = 0;
        config["upgrade"]!["unitsSold"] = 0;
        config["network"]!["profitableShopDays"] = 0;
        config["network"]!["chainUnitsSold"] = 0;
        config["stages"]!["branch"]!["operatingCost"] = 300_500;
        Directory.CreateDirectory(Path.Combine(configFolder.Path, "Data"));
        File.WriteAllText(Path.Combine(configFolder.Path, "Data", "economy.json"), config.ToJsonString());

        var clock = new ControlledClock();
        using var host = new ConfiguredAcceptanceHost(folder.Path, configFolder.Path, clock);
        using var client = host.CreateClient();
        var start = await Snapshot(client);
        var upgraded = await Submit(client, new(Guid.NewGuid(), start.Epoch, start.CommandVersion, GameCommands.Upgrade));
        await Submit(client, new(Guid.NewGuid(), start.Epoch, upgraded.CommandVersion, GameCommands.OpenBranch));
        await Visible(client, Tab, true);
        await Speed(client, 1);
        await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), ct);
        await Speed(client, 0);
        var before = await Snapshot(client);
        var source = before.Stores.Single(s => s.Id == "home");
        var recipient = before.Stores.Single(s => s.Id == "station");
        Assert.Equal(500, recipient.Debt);
        Assert.True(recipient.TradingSuspended);
        var history = ReadHistoryEvidence(folder.Path, Guid.Empty);
        var receiptCount = SqlCount(folder.Path, "SELECT count(*) FROM Receipts");
        var cmd = new GameCommandDto(Guid.NewGuid(), before.Epoch, before.CommandVersion, GameCommands.Transfer,
            StoreId: "home", Amount: 20_000, TargetStoreId: "station");
        ExecuteSql(folder.Path, """
            CREATE TRIGGER reject_transfer_in BEFORE INSERT ON Ledger WHEN NEW.Type = 'transfer-in'
            BEGIN SELECT RAISE(ABORT, 'simulated failure on incoming transfer'); END;
            """);
        using var failure = await Post(client, cmd);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Equal("storage", (await failure.Content.ReadFromJsonAsync<ApiErrorDto>(ct))!.Code);
        var uncommitted = await Snapshot(client);
        Assert.Equal(before.LastOperationSequence, uncommitted.LastOperationSequence);
        Assert.Equal(before.CommandVersion, uncommitted.CommandVersion);
        Assert.Equal(source.Cash, uncommitted.Stores.Single(s => s.Id == source.Id).Cash);
        Assert.Equal(recipient.Cash, uncommitted.Stores.Single(s => s.Id == recipient.Id).Cash);
        Assert.Equal(recipient.Debt, uncommitted.Stores.Single(s => s.Id == recipient.Id).Debt);
        Assert.Equal(receiptCount, SqlCount(folder.Path, "SELECT count(*) FROM Receipts"));
        Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));

        ExecuteSql(folder.Path, "DROP TRIGGER reject_transfer_in");
        var successful = await Submit(client, cmd);
        Assert.Equal(successful, await Submit(client, cmd));
        var after = await Snapshot(client);
        var moved = await client.GetFromJsonAsync<OperationPageDto>($"/api/v1/operations?relatedId={cmd.CommandId}", ct);
        Assert.NotNull(moved);
        Assert.Equal(3, moved.TotalCount);
        var outgoing = Assert.Single(moved.Items, row => row.Type == "transfer-out");
        var incoming = Assert.Single(moved.Items, row => row.Type == "transfer-in");
        var repayment = Assert.Single(moved.Items, row => row.Type == "arrears_payment");
        Assert.Equal(("home", -20_000L), (outgoing.StoreId, outgoing.CashDelta));
        Assert.Equal(("station", 20_000L), (incoming.StoreId, incoming.CashDelta));
        Assert.Equal(("station", -500L, -500L), (repayment.StoreId, repayment.CashDelta, repayment.DebtDelta));
        Assert.Equal(source.Cash - 20_000, after.Stores.Single(s => s.Id == source.Id).Cash);
        Assert.Equal(recipient.Cash + 19_500, after.Stores.Single(s => s.Id == recipient.Id).Cash);
        Assert.Equal(0, after.Stores.Single(s => s.Id == recipient.Id).Debt);
        Assert.Equal(before.Stores.Sum(s => s.Revenue), after.Stores.Sum(s => s.Revenue));
        Assert.Equal(3, SqlCount(folder.Path, $"""
            SELECT count(*) FROM Ledger WHERE json_extract(Details, '$.relatedId') = '{cmd.CommandId:D}'
            """));
    }

    [Fact]
    public async Task FailedCatchUpClosingBatchAndRestartReplayTheSameHistoryAsUninterruptedRecovery()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        using var interruptedFolder = new SaveFolder();
        using var uninterruptedFolder = new SaveFolder();
        var clock = new ControlledClock();
        using (var host = new GameHost(interruptedFolder.Path, clock, manualTicks: true))
        using (var client = host.CreateClient())
        {
            var initial = await Snapshot(client);
            var rule = await Submit(client, new(Guid.NewGuid(), initial.Epoch, initial.CommandVersion, GameCommands.Rule,
                ProductId: "bread", Enabled: true, Threshold: 7));
            await Submit(client, new(Guid.NewGuid(), initial.Epoch, rule.CommandVersion, GameCommands.Order,
                ProductId: "water", Quantity: 2));
            await Visible(client, Tab, true);
            await Speed(client, 1);
            await Visible(client, Tab, false);
        }
        CopyAcceptanceDatabase(interruptedFolder.Path, uninterruptedFolder.Path);

        using (var host = new GameHost(interruptedFolder.Path, clock, manualTicks: true))
        using (var client = host.CreateClient())
        {
            ExecuteSql(interruptedFolder.Path, """
                CREATE TRIGGER reject_day_one BEFORE INSERT ON History WHEN NEW.Stream = 'forecast' AND NEW.Day = 1
                BEGIN SELECT RAISE(ABORT, 'simulated catch-up failure before day one commit'); END;
                """);
            clock.Advance(TimeSpan.FromMinutes(20));
            await Visible(client, Tab, true);
            var session = host.Services.GetRequiredService<GameSession>();
            Assert.True(session.Progress().IsRunning);
            await Assert.ThrowsAsync<DbUpdateException>(() => DrainRecovery(session, ct));
            var failed = await client.GetFromJsonAsync<GameSnapshotDto>("/api/v1/game", ct);
            Assert.NotNull(failed);
            Assert.True(failed.CatchUp!.IsRunning);
            Assert.Equal(AcceptanceDay - 900_000, failed.GameTimeMilliseconds);
            Assert.Equal(failed.GameTimeMilliseconds,
                SqlCount(interruptedFolder.Path, "SELECT json_extract(World, '$.gameTimeMilliseconds') FROM Saves"));
            Assert.Equal(0, SqlCount(interruptedFolder.Path, "SELECT count(*) FROM History WHERE Stream IN ('day', 'forecast')"));
            Assert.Equal(failed.LastOperationSequence, SqlCount(interruptedFolder.Path, "SELECT count(*) FROM Ledger"));
            Assert.Equal(failed.GameTimeMilliseconds / 72,
                SqlCount(interruptedFolder.Path, "SELECT json_extract(Clock, '$.away.creditedMs') FROM Saves"));
            ExecuteSql(interruptedFolder.Path, "DROP TRIGGER reject_day_one");
            await session.TickAsync(ct);
            Assert.True(SqlCount(interruptedFolder.Path,
                "SELECT json_extract(World, '$.gameTimeMilliseconds') FROM Saves") >= AcceptanceDay);
            Assert.Equal(1, SqlCount(interruptedFolder.Path, """
                SELECT count(*) FROM History WHERE Stream = 'forecast' AND Day = 1 AND Site = 'home' AND Sku = 'bread'
                """));
            // Simulate interruption after commit, before fetching another client snapshot.
        }

        using var restarted = new GameHost(interruptedFolder.Path, clock, manualTicks: true);
        using var recoveredClient = restarted.CreateClient();
        await DrainRecovery(restarted.Services.GetRequiredService<GameSession>(), ct);
        var recovered = await Snapshot(recoveredClient);
        using var uninterrupted = new GameHost(uninterruptedFolder.Path, clock, manualTicks: true);
        using var directClient = uninterrupted.CreateClient();
        await Visible(directClient, Tab, true);
        await DrainRecovery(uninterrupted.Services.GetRequiredService<GameSession>(), ct);
        var direct = await Snapshot(directClient);
        Assert.Equal(2 * AcceptanceDay, recovered.GameTimeMilliseconds);
        Assert.Equal(direct.GameTimeMilliseconds, recovered.GameTimeMilliseconds);
        Assert.Equal(direct.LastOperationSequence, recovered.LastOperationSequence);
        Assert.Equal(direct.Stores.Single().Cash, recovered.Stores.Single().Cash);
        Assert.Equal(BreadForecast(direct), BreadForecast(recovered));
        var recoveredSummary = Assert.IsType<ReturnSummaryDto>(recovered.ReturnSummary);
        var directSummary = Assert.IsType<ReturnSummaryDto>(direct.ReturnSummary);
        Assert.Equal(1_200_000, recoveredSummary.CreditedWallMilliseconds);
        Assert.Equal(directSummary with { Id = recoveredSummary.Id, Stores = null }, recoveredSummary with { Stores = null });
        Assert.Equal(directSummary.Stores!.ToArray(), recoveredSummary.Stores!.ToArray());
        Assert.Equal(ReadHistoryEvidence(uninterruptedFolder.Path, Guid.Empty),
            ReadHistoryEvidence(interruptedFolder.Path, Guid.Empty));
    }

    [Fact]
    public async Task ForegroundSpeedsAndMidshiftChangeCloseTheSameTradingDay()
    {
        var ct = TestContext.Current.CancellationToken;
        using var template = new SaveFolder();
        using (var host = new GameHost(template.Path, new ControlledClock(), manualTicks: true))
        using (var client = host.CreateClient())
        {
            var start = await Snapshot(client);
            await Submit(client, new(Guid.NewGuid(), start.Epoch, start.CommandVersion, GameCommands.Rule,
                ProductId: "bread", Enabled: true, Threshold: 7));
        }

        var schedules = new (int Speed, int WallSeconds)[][]
        {
            [(1, 600)], [(2, 300)], [(4, 150)], [(1, 200), (4, 100)]
        };
        HistoryEvidence? reference = null;
        foreach (var schedule in schedules)
        {
            using var folder = new SaveFolder();
            CopyAcceptanceDatabase(template.Path, folder.Path);
            var clock = new ControlledClock();
            using var host = new GameHost(folder.Path, clock, manualTicks: true);
            using var client = host.CreateClient();
            await Visible(client, Tab, true);
            long expected = 0;
            foreach (var (speed, wallSeconds) in schedule)
            {
                await Speed(client, speed);
                // Keep the lease active without introducing absence into the timed interval.
                for (int elapsed = 0; elapsed < wallSeconds; elapsed += 5)
                {
                    ct.ThrowIfCancellationRequested();
                    clock.Advance(TimeSpan.FromSeconds(5));
                    await Visible(client, Tab, true);
                }
                expected += wallSeconds * speed * 72_000L;
                Assert.Equal(expected, (await Snapshot(client)).GameTimeMilliseconds);
            }
            var end = await Snapshot(client);
            Assert.Equal(AcceptanceDay, end.GameTimeMilliseconds);
            Assert.Equal(2, end.TradingDay);
            Assert.Equal("08:00", end.Clock);
            Assert.Null(end.ReturnSummary);
            Assert.Equal(1, SqlCount(folder.Path, "SELECT count(*) FROM History WHERE Stream = 'day'"));
            var history = ReadHistoryEvidence(folder.Path, Guid.Empty);
            reference ??= history;
            Assert.Equal(reference, history);
        }
    }

    [Fact]
    public async Task InvalidRequestsAndStaleQuoteCannotMutateTheSavedWorld()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var host = new GameHost(folder.Path, new ControlledClock(), manualTicks: true);
        using var client = host.CreateClient();
        var start = await Snapshot(client);
        var basis = new GameCommandDto(Guid.NewGuid(), start.Epoch, start.CommandVersion,
            GameCommands.Order, ProductId: "bread", Quantity: 1);
        var history = ReadHistoryEvidence(folder.Path, Guid.Empty);
        var invalid = new (GameCommandDto Command, HttpStatusCode Status, string? Code)[]
        {
            (basis with { ProductId = null, Quantity = 0 }, HttpStatusCode.BadRequest, "parameters"),
            (basis with { Quantity = -1 }, HttpStatusCode.UnprocessableEntity, null),
            (basis with { StoreId = "unknown" }, HttpStatusCode.BadRequest, "store"),
            (basis with { ProductId = "unknown" }, HttpStatusCode.UnprocessableEntity, "unknown_product"),
            (basis with { Kind = GameCommands.Withdraw, ProductId = null, Quantity = 0, Amount = -1 },
                HttpStatusCode.UnprocessableEntity, "money_limit"),
            (basis with { Kind = GameCommands.Price, Quantity = 0, Price = long.MaxValue },
                HttpStatusCode.UnprocessableEntity, "price_range")
        };
        foreach (var (command, status, code) in invalid)
        {
            using var response = await Post(client, command with { CommandId = Guid.NewGuid() });
            await AssertAcceptanceError(response, status, code, ct);
        }
        using var overflow = new StringContent($$"""
            {"commandId":"{{Guid.NewGuid()}}","epoch":"{{start.Epoch}}","expectedCommandVersion":{{start.CommandVersion}},
             "kind":"price","productId":"bread","price":9223372036854775808}
            """, Encoding.UTF8, "application/json");
        using var badJson = await client.PostAsync("/api/v1/game/commands", overflow, ct);
        await AssertAcceptanceError(badJson, HttpStatusCode.BadRequest, "input", ct);
        Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));
        var clean = await Snapshot(client);
        AssertSavedBusinessState(start, clean);
        Assert.Equal(start.CommandVersion, clean.CommandVersion);

        var quote = await Body<MoneyPreviewDto>(await client.PostAsJsonAsync("/api/v1/game/money-preview",
            new MoneyPreviewRequestDto(GameCommands.Withdraw, 1), ct));
        await Submit(client, basis with { Kind = GameCommands.Price, Quantity = 0, Price = 5_600 });
        var priced = await Snapshot(client);
        using var stale = await Post(client, new(Guid.NewGuid(), start.Epoch, quote.CommandVersion,
            GameCommands.Withdraw, Amount: 1));
        await AssertAcceptanceError(stale, HttpStatusCode.Conflict, "command_version", ct);
        var updated = await Body<MoneyPreviewDto>(await client.PostAsJsonAsync("/api/v1/game/money-preview",
            new MoneyPreviewRequestDto(GameCommands.Withdraw, 1), ct));
        Assert.Equal(quote.CommandVersion + 1, updated.CommandVersion);
        var afterStale = await Snapshot(client);
        Assert.Equal(5_600, afterStale.Stores.Single().Products.Single(p => p.Id == "bread").Price);
        Assert.Equal(priced.CommandVersion, afterStale.CommandVersion);
        AssertSavedBusinessState(priced, afterStale);
        Assert.Equal(history, ReadHistoryEvidence(folder.Path, Guid.Empty));
    }

    private static async Task AssertAcceptanceError(HttpResponseMessage response, HttpStatusCode status, string? code,
        CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiErrorDto>(ct);
        Assert.NotNull(error);
        Assert.False(string.IsNullOrWhiteSpace(error.Code));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        if (code is not null) Assert.Equal(code, error.Code);
    }

    private static async Task DrainRecovery(GameSession session, CancellationToken ct)
    {
        while (session.Progress().IsRunning) await session.TickAsync(ct);
    }

    private static string EconomyDigest(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private static void CopyAcceptanceDatabase(string from, string to)
    {
        using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(from, "lavka.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        using var target = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(to, "lavka.db"), Pooling = false
        }.ToString());
        source.Open();
        target.Open();
        source.BackupDatabase(target);
    }

    private sealed class ConfiguredAcceptanceHost(string directory, string contentRoot, TimeProvider clock)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseContentRoot(contentRoot);
            builder.UseSetting("Lavka:DataDirectory", directory);
            builder.ConfigureServices(services =>
            {
                var worker = services.Single(d => d.ServiceType == typeof(IHostedService)
                    && d.ImplementationType == typeof(GameWorker));
                services.Remove(worker);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(clock);
            });
        }
    }
}

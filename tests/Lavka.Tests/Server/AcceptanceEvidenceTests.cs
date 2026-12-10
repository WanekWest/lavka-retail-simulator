using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Lavka.Contracts;
using Lavka.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PausedSixtyDayCopySurvivesRestartAndReplaysAllPersistedBusinessHistory()
    {
        using var folder = new SaveFolder();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var clock = new ControlledClock();
        var stopwatch = Stopwatch.StartNew();
        GameSnapshotDto live;
        ScenarioDto paused;
        using (var host = new GameHost(folder.Path, clock))
        using (var client = host.CreateClient())
        {
            live = await Snapshot(client);
            var started = await Body<ScenarioDto>(await client.PostAsJsonAsync("/api/v1/scenarios",
                new ScenarioStartDto(Guid.NewGuid(), live.Epoch, 60), deadline.Token));
            Assert.Equal(4815, started.Seed);
            Assert.Equal("prepared-network", started.Source);
            await WaitForScenario(client, started.Id, s => s.OperationCount > 0, deadline.Token);
            paused = await Body<ScenarioDto>(await client.PostAsJsonAsync($"/api/v1/scenarios/{started.Id}/control",
                new ScenarioControlDto(Guid.NewGuid(), "pause"), deadline.Token));
            Assert.Equal("paused", paused.Status);
            Assert.InRange(paused.OperationCount, 1, int.MaxValue);
            Assert.True(paused.CurrentGameTimeMilliseconds < paused.TargetGameTimeMilliseconds);
        }

        using var reopened = new GameHost(folder.Path, clock);
        using var afterRestart = reopened.CreateClient();
        Assert.Equal(paused, await WaitForScenario(afterRestart, paused.Id, _ => true, deadline.Token));
        var resumed = await Body<ScenarioDto>(await afterRestart.PostAsJsonAsync($"/api/v1/scenarios/{paused.Id}/control",
            new ScenarioControlDto(Guid.NewGuid(), "resume"), deadline.Token));
        Assert.Equal("queued", resumed.Status);
        Assert.Equal(paused.CurrentGameTimeMilliseconds, resumed.CurrentGameTimeMilliseconds);
        var finished = await WaitForScenario(afterRestart, paused.Id, s => s.Status == "completed", deadline.Token);
        var firstWallTime = stopwatch.ElapsedMilliseconds;
        Assert.Equal(100, finished.Percent);
        Assert.Equal(60L * 43_200_000, finished.CurrentGameTimeMilliseconds - finished.StartGameTimeMilliseconds);

        var repeat = await Body<ScenarioDto>(await afterRestart.PostAsJsonAsync("/api/v1/scenarios",
            new ScenarioStartDto(Guid.NewGuid(), live.Epoch, 60, RepeatScenarioId: paused.Id), deadline.Token));
        Assert.NotEqual(paused.Id, repeat.Id);
        var repeated = await WaitForScenario(afterRestart, repeat.Id, s => s.Status == "completed", deadline.Token);
        var firstHistory = ReadHistoryEvidence(folder.Path, finished.Id);
        var repeatHistory = ReadHistoryEvidence(folder.Path, repeated.Id);
        Assert.True(firstHistory.FinancialOrStockRows >= 10_000,
            $"За 60 дней сохранено {firstHistory.FinancialOrStockRows} финансовых и товарных строк.");
        Assert.Equal(firstHistory, repeatHistory);
        Assert.Equal(finished.OperationCount, repeated.OperationCount);
        Assert.Equal(finished.EconomyHash, repeated.EconomyHash);
        Assert.Equal(finished.SourceSaveId, repeated.SourceSaveId);
        Assert.Equal(finished.Seed, repeated.Seed);

        var after = await Snapshot(afterRestart);
        Assert.Equal(live.SaveId, after.SaveId);
        Assert.Equal(live.Epoch, after.Epoch);
        Assert.Equal(live.Revision, after.Revision);
        Assert.Equal(live.GameTimeMilliseconds, after.GameTimeMilliseconds);
        Assert.Equal(live.Wallet, after.Wallet);
        Assert.Equal(live.LastOperationSequence, after.LastOperationSequence);
        Assert.Equal((long)live.LastOperationSequence, SqlCount(folder.Path, "SELECT count(*) FROM Ledger"));

        var database = Path.Combine(folder.Path, "lavka.db");
        var wal = new FileInfo(database + "-wal");
        output.WriteLine($"seed={finished.Seed}; days={finished.Days}; businessRows={firstHistory.FinancialOrStockRows}; " +
            $"allHistoryRowsPerRun={firstHistory.AllRows}; hash={firstHistory.Digest}; firstWallMs={firstWallTime}; " +
            $"firstSimulationMs={finished.ElapsedMilliseconds}; repeatSimulationMs={repeated.ElapsedMilliseconds}; " +
            $"dbBytesAfterTwoRuns={new FileInfo(database).Length}; walBytes={(wal.Exists ? wal.Length : 0)}; " +
            $"runtime={Environment.Version}; os={Environment.OSVersion}; cpuCount={Environment.ProcessorCount}");
    }

    [Fact]
    public async Task ForecastResetAndBackupPreserveQueueOrdersAndHistoryThroughRestoreAndRestart()
    {
        using var folder = new SaveFolder();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var clock = new ControlledClock();
        const long day = 43_200_000;
        const string sku = "bread";
        GameSnapshotDto saved;
        GameSnapshotDto recovered;
        HistoryEvidence beforeReset;
        ForecastChangeDto originalSample;
        var liveScope = Guid.Empty;

        using (var host = new GameHost(folder.Path, clock, manualTicks: true))
        using (var client = host.CreateClient())
        {
            var state = await Snapshot(client);
            foreach (var product in state.Stores.Single().Products.Where(p => p.Unlocked))
            {
                await Submit(client, new(Guid.NewGuid(), state.Epoch, state.CommandVersion, GameCommands.Rule,
                    ProductId: product.Id, Enabled: true, Threshold: product.Rule!.RecommendedThreshold));
                state = await Snapshot(client);
            }
            await Visible(client, Tab, true);
            await Speed(client, 1);
            state = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMinutes(10), deadline.Token);
            originalSample = Assert.Single(await BreadForecastHistory(client, deadline.Token), f => f.Type == "sample");
            var firstObserved = ObservedBreadDemand(folder.Path, 1);
            Assert.Equal(firstObserved, originalSample.ObservedUnits);
            Assert.Equal((3 * originalSample.PreviousHundredths + 100 * firstObserved + 2) / 4, originalSample.CurrentHundredths);
            Assert.NotEqual(originalSample.PreviousHundredths, originalSample.CurrentHundredths);

            for (var step = 0; step < 180 && state.Stores.Single().Queue.Count == 0; step++)
                state = await AdvanceAcceptanceClock(host, client, clock, TimeSpan.FromMilliseconds(500), deadline.Token);
            Assert.NotEmpty(state.Stores.Single().Queue);
            Assert.Equal(2, state.TradingDay);
            await Speed(client, 0);
            state = await Snapshot(client);
            var order = await Submit(client, new(Guid.NewGuid(), state.Epoch, state.CommandVersion, GameCommands.Order,
                ProductId: "water", Quantity: 1));
            state = await Snapshot(client);
            beforeReset = ReadHistoryEvidence(folder.Path, liveScope, omitForecast: true);
            await Submit(client, new(Guid.NewGuid(), state.Epoch, state.CommandVersion, GameCommands.ResetForecast,
                ProductId: sku));
            saved = await Snapshot(client);
            Assert.Equal(beforeReset, ReadHistoryEvidence(folder.Path, liveScope, omitForecast: true));
            Assert.Equal(state.Stores.Single().Orders.ToArray(), saved.Stores.Single().Orders.ToArray());
            Assert.Equal(state.Stores.Single().Queue.ToArray(), saved.Stores.Single().Queue.ToArray());
            Assert.Contains(saved.Stores.Single().Orders, item => item.Id == order.RelatedId);
            var reset = Assert.Single(await BreadForecastHistory(client, deadline.Token), f => f.Type == "reset");
            var forecast = BreadForecast(saved);
            Assert.Equal(forecast.BaselineHundredths, forecast.CurrentHundredths);
            Assert.Equal(originalSample.CurrentHundredths, reset.PreviousHundredths);
            Assert.Equal(originalSample.Version + 1, reset.Version);
            Assert.Equal(0, forecast.FullDaysUsed);
            Assert.Equal(3, forecast.LearnFromDay);

            var backup = await Body<SaveBackupDto>(await client.PostAsJsonAsync("/api/v1/backups",
                new BackupRequestDto(Guid.NewGuid(), saved.Epoch), deadline.Token));
            var newRequest = new NewGameDto(Guid.NewGuid(), saved.Epoch, Seed: 77);
            var fresh = await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync("/api/v1/game/new", newRequest, deadline.Token));
            Assert.Equal(fresh, await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync("/api/v1/game/new", newRequest, deadline.Token)));
            var backups = await client.GetFromJsonAsync<SaveBackupDto[]>("/api/v1/backups", deadline.Token);
            Assert.Equal(2, backups!.Length);
            Assert.Contains(backups, item => item.Id == fresh.BackupId && item.SaveId == saved.SaveId);
            var route = $"/api/v1/backups/{backup.Id}/restore";
            var restore = new RestoreBackupDto(Guid.NewGuid(), fresh.Epoch);
            var restored = await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync(route, restore, deadline.Token));
            Assert.Equal(restored, await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync(route, restore, deadline.Token)));
            recovered = await Snapshot(client);
            Assert.NotEqual(saved.Epoch, recovered.Epoch);
            Assert.NotEqual(fresh.Epoch, recovered.Epoch);
            using var stale = await Post(client, new(Guid.NewGuid(), saved.Epoch, saved.CommandVersion,
                GameCommands.Order, ProductId: sku, Quantity: 1));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("epoch", (await stale.Content.ReadFromJsonAsync<ApiErrorDto>(deadline.Token))!.Code);
            Assert.Equal(beforeReset, ReadHistoryEvidence(folder.Path, liveScope, omitForecast: true));
            AssertSavedBusinessState(saved, recovered);
            var restoredForecastHistory = await BreadForecastHistory(client, deadline.Token);
            Assert.Contains(originalSample, restoredForecastHistory);
            Assert.Contains(reset, restoredForecastHistory);
        }

        clock.Advance(TimeSpan.FromDays(2));
        using var reopened = new GameHost(folder.Path, clock, manualTicks: true);
        using var second = reopened.CreateClient();
        var loaded = await Snapshot(second);
        Assert.Equal(recovered.Epoch, loaded.Epoch);
        AssertSavedBusinessState(saved, loaded);
        Assert.Equal(beforeReset, ReadHistoryEvidence(folder.Path, liveScope, omitForecast: true));
        Assert.Contains(originalSample, await BreadForecastHistory(second, deadline.Token));

        await Visible(second, Tab, true);
        await Speed(second, 1);
        var throughPartialDay = await AdvanceAcceptanceClock(reopened, second, clock,
            TimeSpan.FromMilliseconds((2 * day - loaded.GameTimeMilliseconds) / 72), deadline.Token);
        Assert.Equal(2 * day, throughPartialDay.GameTimeMilliseconds);
        var partialForecast = BreadForecast(throughPartialDay);
        Assert.Equal(partialForecast.BaselineHundredths, partialForecast.CurrentHundredths);
        Assert.Equal(0, partialForecast.FullDaysUsed);
        Assert.DoesNotContain(await BreadForecastHistory(second, deadline.Token), row => row.Type == "sample" && row.TradingDay == 2);

        var throughFullDay = await AdvanceAcceptanceClock(reopened, second, clock, TimeSpan.FromMinutes(10), deadline.Token);
        Assert.Equal(3 * day, throughFullDay.GameTimeMilliseconds);
        var learned = BreadForecast(throughFullDay);
        Assert.Equal(1, learned.FullDaysUsed);
        Assert.Equal(3, learned.LastSampleDay);
        Assert.Equal(partialForecast.Version + 1, learned.Version);
        var newSample = Assert.Single(await BreadForecastHistory(second, deadline.Token), row => row.Type == "sample" && row.TradingDay == 3);
        var observed = ObservedBreadDemand(folder.Path, 3);
        Assert.Equal(observed, newSample.ObservedUnits);
        Assert.Equal((3 * partialForecast.BaselineHundredths + 100 * observed + 2) / 4, learned.CurrentHundredths);
        Assert.Equal(learned.CurrentHundredths, newSample.CurrentHundredths);
        output.WriteLine($"day1Observed={ObservedBreadDemand(folder.Path, 1)}; day3Observed={observed}; " +
            $"day3ForecastHundredths={learned.CurrentHundredths}; preservedRows={beforeReset.AllRows}; " +
            $"restoredPendingOrders={saved.Stores.Single().Orders.Count}; restoredQueue={saved.Stores.Single().Queue.Count}");
    }

    private static async Task<ScenarioDto> WaitForScenario(HttpClient client, Guid id,
        Predicate<ScenarioDto> ready, CancellationToken ct)
    {
        while (true)
        {
            var scenario = await client.GetFromJsonAsync<ScenarioDto>($"/api/v1/scenarios/{id}", ct)
                ?? throw new InvalidDataException("Не удалось получить состояние учебной копии.");
            Assert.True(scenario.Status != "failed", scenario.Error);
            if (ready(scenario)) return scenario;
            await Task.Delay(50, ct);
        }
    }

    private static async Task<GameSnapshotDto> AdvanceAcceptanceClock(WebApplicationFactory<Program> host, HttpClient client,
        ControlledClock clock, TimeSpan advance, CancellationToken ct)
    {
        clock.Advance(advance);
        await Visible(client, Tab, true);
        var session = host.Services.GetRequiredService<GameSession>();
        while (session.Progress().IsRunning) await session.TickAsync(ct);
        return await Snapshot(client);
    }

    private static async Task<ForecastChangeDto[]> BreadForecastHistory(HttpClient client, CancellationToken ct)
    {
        var page = await client.GetFromJsonAsync<ForecastChangePageDto>("/api/v1/forecast-changes?storeId=home&productId=bread", ct);
        Assert.NotNull(page);
        Assert.Null(page.NextBeforeSequence);
        return page.Items.ToArray();
    }

    private static int ObservedBreadDemand(string directory, int day) => checked((int)SqlCount(directory, $"""
        SELECT coalesce(sum(json_extract(Json, '$.quantity')), 0) FROM History
        WHERE Scope = '00000000-0000-0000-0000-000000000000' AND Stream = 'demand' AND Site = 'home'
          AND Sku = 'bread' AND Day = {day} AND Kind = 'accepted'
        """));

    private static ForecastDto BreadForecast(GameSnapshotDto snapshot) =>
        snapshot.Stores.Single().Products.Single(product => product.Id == "bread").Forecast!;

    private static void AssertSavedBusinessState(GameSnapshotDto expected, GameSnapshotDto actual)
    {
        Assert.Equal(expected.SaveId, actual.SaveId);
        Assert.Equal(expected.GameTimeMilliseconds, actual.GameTimeMilliseconds);
        Assert.Equal(expected.LastOperationSequence, actual.LastOperationSequence);
        Assert.Equal(expected.Wallet, actual.Wallet);
        Assert.Equal(0, actual.Speed);
        var expectedStore = expected.Stores.Single();
        var actualStore = actual.Stores.Single();
        Assert.Equal(expectedStore.Cash, actualStore.Cash);
        Assert.Equal(expectedStore.Reserved, actualStore.Reserved);
        Assert.Equal(expectedStore.Products.ToArray(), actualStore.Products.ToArray());
        Assert.Equal(expectedStore.Orders.ToArray(), actualStore.Orders.ToArray());
        Assert.Equal(expectedStore.Queue.ToArray(), actualStore.Queue.ToArray());
    }

    private sealed record HistoryEvidence(long AllRows, long FinancialOrStockRows, string Digest);

    private static HistoryEvidence ReadHistoryEvidence(string directory, Guid scope, bool omitForecast = false)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "lavka.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        // Scope identifies the run. Persisted sequence, JSON and all causal IDs must agree across runs.
        command.CommandText = """
            SELECT Stream, Seq, Kind, Json FROM History
            WHERE Scope = $scope AND ($omitForecast = 0 OR Stream <> 'forecast')
            ORDER BY Stream, Seq
            """;
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$omitForecast", omitForecast);
        using var rows = command.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;
        long business = 0;
        while (rows.Read())
        {
            var stream = rows.GetString(0);
            var kind = rows.GetString(2);
            hash.AppendData(Encoding.UTF8.GetBytes($"{stream}\t{rows.GetInt64(1)}\t{kind}\t{rows.GetString(3)}\n"));
            count++;
            if (stream == "op" && kind is "sale" or "delivery" or "operating_expense" or "arrears_payment") business++;
        }
        return new(count, business, Convert.ToHexString(hash.GetHashAndReset()));
    }
}

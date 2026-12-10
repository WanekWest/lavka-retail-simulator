using System.Net;
using System.Net.Http.Json;
using Lavka.Contracts;
using Lavka.Server;
using Lavka.Server.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    private static readonly Guid Tab = Guid.Parse("670dcb64-13c1-4e00-ad08-79e0f9bd0b19");

    [Fact]
    public async Task OrderIsAtomicIdempotentAndRestoredAfterRestart()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        Guid epoch;
        Guid orderId;
        long openingCash;
        int openingStock;
        using (var host = new GameHost(folder.Path, clock))
        using (var client = host.CreateClient())
        {
            var original = await Snapshot(client);
            var dbFactory = host.Services.GetRequiredService<IDbContextFactory<GameDatabase>>();
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                Assert.False(db.Database.HasPendingModelChanges());
                Assert.Contains("20261209000100_InitialGame", await db.Database.GetAppliedMigrationsAsync(cancellationToken));
            }
            epoch = original.Epoch;
            openingCash = original.Stores.Single().Cash;
            var bread = original.Stores.Single().Products.Single(p => p.Id == "bread");
            openingStock = bread.Stock;
            Assert.Equal(0, original.Speed);
            var previewResponse = await client.PostAsJsonAsync("/api/v1/game/preview", new OrderPreviewRequestDto("bread", 4), cancellationToken);
            var preview = await Body<OrderPreviewDto>(previewResponse);
            Assert.True(preview.CanOrder);
            Assert.Equal(4 * bread.Cost, preview.TotalCost);

            var request = new GameCommandDto(Guid.NewGuid(), epoch, original.CommandVersion,
                GameCommands.Order, ProductId: "bread", Quantity: 4);
            var receipt = await Submit(client, request);
            orderId = receipt.RelatedId!.Value;
            Assert.Equal(receipt, await Submit(client, request));
            Assert.Equal(HttpStatusCode.Conflict, (await Post(client, request with { Quantity = 3 })).StatusCode);
            var changed = await Snapshot(client);
            Assert.Equal(original.CommandVersion + 1, changed.CommandVersion);
            Assert.Equal(openingCash, changed.Stores.Single().Cash);
            Assert.Equal(preview.TotalCost, changed.Stores.Single().Reserved);
            Assert.Equal(openingStock, changed.Stores.Single().Products.Single(p => p.Id == "bread").Stock);
            Assert.Single(changed.Stores.Single().Orders, x => x.Id == orderId);
            Assert.Equal(1L, SqlCount(folder.Path, "SELECT COUNT(*) FROM Receipts"));
        }
        using var reopened = new GameHost(folder.Path, clock);
        using var second = reopened.CreateClient();
        var loaded = await Snapshot(second);
        Assert.Equal(epoch, loaded.Epoch);
        Assert.Equal(openingCash, loaded.Stores.Single().Cash);
        Assert.Single(loaded.Stores.Single().Orders, o => o.Id == orderId);
        await Visible(second, Tab, true);
        await Speed(second, 1);
        // 25 wall seconds ×72 = 30 trade minutes, the exact delivery deadline.
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await Visible(second, Tab, true);
        }
        var delivered = await Snapshot(second);
        Assert.Empty(delivered.Stores.Single().Orders);
        var movements = await second.GetFromJsonAsync<OperationPageDto>("/api/v1/operations?productId=bread", cancellationToken);
        var delivery = Assert.Single(movements!.Items, o => o.RelatedId == orderId && o.QuantityDelta == 4);
        Assert.Equal(-4L * 3200, delivery.CashDelta);
        Assert.Equal(1_800_000L, delivery.GameTimeMilliseconds);
        Assert.True(movements.Items.All(o => o.ProductId == "bread"));
        var expected = SqlCount(folder.Path, "SELECT coalesce(sum(CashDelta),0) FROM Ledger WHERE ProductId='bread'");
        Assert.Equal(expected, movements.CashDelta);
    }

    [Fact]
    public async Task TwoTabsShareOneBudgetAndRestartDoesNotRefillIt()
    {
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        var tabB = Guid.NewGuid();
        long lastActive;
        long commandVersion;
        using (var host = new GameHost(folder.Path, clock))
        using (var client = host.CreateClient())
        {
            await Visible(client, Tab, true);
            await Visible(client, tabB, true);
            await Speed(client, 4);
            await Visible(client, Tab, false);
            clock.Advance(TimeSpan.FromSeconds(2));
            await Visible(client, tabB, true);
            Assert.Null((await Snapshot(client)).ReturnSummary);
            await Visible(client, tabB, false);
            var saved = await Snapshot(client);
            lastActive = saved.GameTimeMilliseconds;
            commandVersion = saved.CommandVersion;
            Assert.Equal(2_000L * 72 * 4, lastActive);
        }
        clock.Advance(TimeSpan.FromMinutes(20));
        using (var middle = new GameHost(folder.Path, clock))
        using (var client = middle.CreateClient())
        {
            var progress = await Snapshot(client);
            Assert.Equal(lastActive + 20 * 60_000L * 72, progress.GameTimeMilliseconds);
            Assert.Equal(commandVersion, progress.CommandVersion);
        }
        clock.Advance(TimeSpan.FromMinutes(60));
        using var final = new GameHost(folder.Path, clock);
        using var returned = final.CreateClient();
        await Visible(returned, Tab, true);
        var snapshot = await Snapshot(returned);
        Assert.Equal(lastActive + 3_600_000L * 72, snapshot.GameTimeMilliseconds);
        Assert.Equal(4, snapshot.Speed);
        var summary = Assert.IsType<ReturnSummaryDto>(snapshot.ReturnSummary);
        Assert.Equal(80 * 60_000L, summary.AbsentWallMilliseconds);
        Assert.Equal(60 * 60_000L, summary.CreditedWallMilliseconds);
        Assert.Equal(20 * 60_000L, summary.OmittedWallMilliseconds);
        Assert.Equal(summary.Id, (await Snapshot(returned)).ReturnSummary!.Id);
        var ack = new GameCommandDto(Guid.NewGuid(), snapshot.Epoch, snapshot.CommandVersion, GameCommands.AcknowledgeReturn, SummaryId: summary.Id);
        Assert.Equal(await Submit(returned, ack), await Submit(returned, ack));
        Assert.Null((await Snapshot(returned)).ReturnSummary);
    }

    [Fact]
    public async Task PausedAbsenceAndCommandConflictPreserveCash()
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        await Visible(client, Tab, false);
        time.Advance(TimeSpan.FromDays(2));
        await Visible(client, Tab, true);
        var state = await Snapshot(client);
        Assert.Equal(0L, state.GameTimeMilliseconds);
        Assert.True(state.ReturnSummary!.WasPaused);
        Assert.Equal(0L, state.ReturnSummary.CreditedWallMilliseconds);
        var command = new GameCommandDto(Guid.NewGuid(), state.Epoch, state.CommandVersion,
            GameCommands.Order, ProductId: "bread", Quantity: int.MaxValue);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(client, command)).StatusCode);
        var after = await Snapshot(client);
        Assert.Equal(state.CommandVersion, after.CommandVersion);
        Assert.Equal(state.Stores.Single().Cash, after.Stores.Single().Cash);
        Assert.Equal(0L, after.Stores.Single().Reserved);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(client, command with { Epoch = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task FilteredPagesKeepOriginalTotalsWhileOtherCommandsAppendRows()
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        var initial = await Snapshot(client);
        var version = initial.CommandVersion;
        // Fifty-five separate valid orders give more than a page even with a quiet seed.
        for (int i = 0; i < 55; i++)
        {
            var receipt = await Submit(client, new GameCommandDto(Guid.NewGuid(), initial.Epoch, version,
                GameCommands.Order, ProductId: "water", Quantity: 1));
            version = receipt.CommandVersion;
        }
        await Speed(client, 1);
        // Expired lease progresses the same game at x1 for a bounded absence.
        time.Advance(TimeSpan.FromMinutes(25));
        await Visible(client, Tab, true);
        var first = await client.GetFromJsonAsync<OperationPageDto>("/api/v1/operations", TestContext.Current.CancellationToken);
        Assert.True(first!.TotalCount > 50);
        Assert.Equal(50, first.Items.Count);
        Assert.NotNull(first.NextBeforeSequence);
        time.Advance(TimeSpan.FromMinutes(15));
        await Visible(client, Tab, true);
        var url = $"/api/v1/operations?snapshot={first.SnapshotSequence}&before={first.NextBeforeSequence}";
        var second = await client.GetFromJsonAsync<OperationPageDto>(url, TestContext.Current.CancellationToken);
        Assert.Equal(first.TotalCount, second!.TotalCount);
        Assert.Equal(first.CashDelta, second.CashDelta);
        Assert.Equal(first.Profit, second.Profit);
        Assert.DoesNotContain(second.Items, row => first.Items.Any(x => x.Sequence == row.Sequence));
    }

    [Fact]
    public async Task AbortedLedgerInsertRollsBackStateAndAllowsSameCommandToRetry()
    {
        using var folder = new SaveFolder();
        using var host = new GameHost(folder.Path, new ControlledClock());
        using var client = host.CreateClient();
        var initial = await Snapshot(client);
        var request = new GameCommandDto(Guid.NewGuid(), initial.Epoch, initial.CommandVersion,
            GameCommands.Order, ProductId: "bread", Quantity: 3);
        ExecuteSql(folder.Path, """
            CREATE TRIGGER reject_order BEFORE INSERT ON Ledger WHEN NEW.Type='order'
            BEGIN SELECT RAISE(ABORT, 'simulated write failure'); END;
            """);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Post(client, request)).StatusCode);
        var afterFailure = await Snapshot(client);
        Assert.Empty(afterFailure.Stores.Single().Orders);
        Assert.Equal(initial.Revision, afterFailure.Revision);
        Assert.Equal(initial.CommandVersion, afterFailure.CommandVersion);
        Assert.Equal(0L, SqlCount(folder.Path, "SELECT COUNT(*) FROM Receipts"));
        ExecuteSql(folder.Path, "DROP TRIGGER reject_order");
        var receipt = await Submit(client, request);
        Assert.Equal(initial.CommandVersion + 1, receipt.CommandVersion);
        Assert.Single((await Snapshot(client)).Stores.Single().Orders);
    }

    [Theory]
    [InlineData("UPDATE Saves SET Clock='{}'", "SELECT COUNT(*) FROM Saves WHERE Clock='{}'")]
    [InlineData("UPDATE Saves SET World=json_remove(World,'$.kiosk.nextSlot')",
        "SELECT COUNT(*) FROM Saves WHERE json_type(World,'$.kiosk.nextSlot') IS NULL")]
    [InlineData("UPDATE Saves SET World=json_set(World,'$.kiosk.shelves.bread.stock',11)",
        "SELECT COUNT(*) FROM Saves WHERE json_extract(World,'$.kiosk.shelves.bread.stock')=11")]
    public async Task IncompleteSaveIsRejectedBeforeClockOrJournalIsWritten(string damage, string verify)
    {
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        using (var clean = new GameHost(folder.Path, clock))
        using (var client = clean.CreateClient())
            await Snapshot(client);
        ExecuteSql(folder.Path, damage);
        var before = SqlCount(folder.Path, "SELECT COUNT(*) FROM Ledger");
        clock.Advance(TimeSpan.FromDays(1));
        using var damaged = new GameHost(folder.Path, clock);
        var error = Assert.ThrowsAny<Exception>(() =>
        {
            using var client = damaged.CreateClient();
        });
        Assert.Contains("Сохранение повреждено", error.ToString());
        // The failed startup must have released the writer lock even before this
        // WebApplicationFactory is disposed (Windows cannot unlink a held file).
        using (File.Open(System.IO.Path.Combine(folder.Path, "instance.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(before, SqlCount(folder.Path, "SELECT COUNT(*) FROM Ledger"));
        Assert.Equal(1L, SqlCount(folder.Path, verify));
    }

    private static void ExecuteSql(string directory, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.Combine(directory, "lavka.db"), Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task WallClockJumpThenRollbackPreservesNewLeaseAndProgress()
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        await Speed(client, 1);
        time.SetWallOffset(TimeSpan.FromHours(1));
        await Visible(client, Tab, true);
        var ahead = await Snapshot(client);
        time.SetWallOffset(TimeSpan.Zero);
        time.Advance(TimeSpan.FromSeconds(3));
        await Visible(client, Tab, true);
        var after = await Snapshot(client);
        Assert.Equal(ahead.GameTimeMilliseconds + 3_000L * 72, after.GameTimeMilliseconds);
        Assert.Equal(ahead.ReturnSummary!.Id, after.ReturnSummary!.Id);
    }

    private static async Task Visible(HttpClient client, Guid id, bool visible)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/game/presence", new PresenceDto(id, visible));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task Speed(HttpClient client, int speed)
    {
        var snapshot = await Snapshot(client);
        await Submit(client, new GameCommandDto(Guid.NewGuid(), snapshot.Epoch, snapshot.CommandVersion, GameCommands.Speed,
            Speed: speed));
    }

    private static async Task<GameSnapshotDto> Snapshot(HttpClient client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (true)
        {
            var snapshot = await client.GetFromJsonAsync<GameSnapshotDto>("/api/v1/game",timeout.Token)
                ?? throw new InvalidDataException();
            if (snapshot.CatchUp?.IsRunning != true) return snapshot;
            await Task.Delay(50,timeout.Token);
        }
    }

    private static Task<HttpResponseMessage> Post(HttpClient client, GameCommandDto command) =>
        client.PostAsJsonAsync("/api/v1/game/commands", command);

    private static async Task<CommandReceiptDto> Submit(HttpClient client, GameCommandDto command)
    {
        using var response = await Post(client, command);
        return await Body<CommandReceiptDto>(response);
    }

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new InvalidDataException();
    }

    private static long SqlCount(string directory, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.Combine(directory, "lavka.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private sealed class ControlledClock : TimeProvider
    {
        private long offset;
        private long wallAdjustment;
        private static readonly DateTimeOffset Start = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref offset);
        public override DateTimeOffset GetUtcNow() => Start.AddTicks(GetTimestamp() + Interlocked.Read(ref wallAdjustment));
        public void SetWallOffset(TimeSpan offset) => Interlocked.Exchange(ref wallAdjustment, offset.Ticks);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref offset, delta.Ticks);
    }

    private sealed class GameHost(string directory, TimeProvider clock, bool manualTicks = false) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Lavka:DataDirectory", directory);
            builder.ConfigureServices(services =>
            {
                if (manualTicks)
                {
                    var worker = services.Single(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                        && d.ImplementationType == typeof(GameWorker));
                    services.Remove(worker);
                }
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(clock);
            });
        }
    }

    private sealed class SaveFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("lavka-test-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}

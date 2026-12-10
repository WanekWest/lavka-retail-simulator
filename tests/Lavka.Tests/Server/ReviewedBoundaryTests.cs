using System.Net;
using System.Net.Http.Json;
using Lavka.Contracts;
using Lavka.Server;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturningRecoveryReplaysLeasesEvenAfterDowntime(bool restart)
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        var first = new GameHost(folder.Path, time, manualTicks: true);
        try
        {
            using (var client = first.CreateClient())
            {
                await Visible(client, Tab, true);
                await Speed(client, 4);
                await Visible(client, Tab, false);
                time.Advance(TimeSpan.FromMinutes(10));
                await Visible(client, Tab, true);
                Assert.True(first.Services.GetRequiredService<GameSession>().Progress().IsRunning);
            }
            if (restart)
            {
                first.Dispose();
                time.Advance(TimeSpan.FromHours(12));
                first = new GameHost(folder.Path, time, manualTicks: true);
            }
            using var returned = first.CreateClient();
            if (!restart)
                for (int i = 0; i < 3; i++)
                {
                    time.Advance(TimeSpan.FromSeconds(3));
                    await Visible(returned, Tab, true);
                }
            else await Visible(returned, Tab, true);
            var game = first.Services.GetRequiredService<GameSession>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            // A second tick can schedule time accumulated after the original recovery target.
            for (int pass = 0; pass < 2; pass++)
                do { await game.TickAsync(timeout.Token); } while (game.Progress().IsRunning);
            var end = await Snapshot(returned);
            long firstAbsence = 600_000L * 72;
            long active = (restart ? 6_000L : 9_000L) * 4 * 72;
            long secondAbsence = restart ? 3_600_000L * 72 : 0;
            Assert.Equal(firstAbsence + active + secondAbsence, end.GameTimeMilliseconds);
            var summary = Assert.IsType<ReturnSummaryDto>(end.ReturnSummary);
            Assert.Equal(firstAbsence, summary.AdvancedGameMilliseconds);
            await Submit(returned, new(Guid.NewGuid(), end.Epoch, end.CommandVersion,
                GameCommands.AcknowledgeReturn, SummaryId: summary.Id));
            var later = (await Snapshot(returned)).ReturnSummary;
            if (restart) Assert.Equal(secondAbsence, Assert.IsType<ReturnSummaryDto>(later).AdvancedGameMilliseconds);
            else Assert.Null(later);
        }
        finally { first.Dispose(); }
    }

    [Theory]
    [InlineData("UPDATE Saves SET World=json_set(World,'$.kiosk.orders',json('[]'))", false)]
    [InlineData("UPDATE Saves SET World=json_set(World,'$.kiosk.orders[0].quantity',2)", false)]
    [InlineData("UPDATE Saves SET World=json_set(World,'$.totalWithdrawn',100,'$.totalRedeposited',100)", false)]
    [InlineData("UPDATE Ledger SET Details=json_set(Details,'$.walletAfter',1) WHERE Sequence=1", false)]
    [InlineData("DELETE FROM History WHERE Stream='day'", true)]
    [InlineData("UPDATE History SET Json=json_set(Json,'$.closingCash',1) WHERE Stream='day'", true)]
    public async Task InvalidCopyCannotReplaceTheActiveWorld(string corruption, bool closeDay)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        var initial = await Snapshot(client);
        await Submit(client, new(Guid.NewGuid(), initial.Epoch, initial.CommandVersion,
            GameCommands.Order, ProductId: "bread", Quantity: 3));
        if (closeDay)
        {
            await Visible(client, Tab, true);
            await Speed(client, 1);
            time.Advance(TimeSpan.FromMinutes(10));
            await Visible(client, Tab, true);
        }
        var before = await Snapshot(client);
        var backup = await Body<SaveBackupDto>(await client.PostAsJsonAsync("/api/v1/backups",
            new BackupRequestDto(Guid.NewGuid(), before.Epoch), cancellationToken));
        // The untampered copy of the very same day/order must pass first.
        var intact = await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync($"/api/v1/backups/{backup.Id}/restore",
            new RestoreBackupDto(Guid.NewGuid(), before.Epoch), cancellationToken));
        before = await Snapshot(client);
        Assert.Equal(intact.Epoch, before.Epoch);
        var file = Path.Combine(folder.Path, "backups", backup.Id.ToString("N") + ".db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = corruption;
            Assert.True(command.ExecuteNonQuery() > 0);
        }
        using var result = await client.PostAsJsonAsync($"/api/v1/backups/{backup.Id}/restore",
            new RestoreBackupDto(Guid.NewGuid(), before.Epoch), cancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.Equal("invalid_backup", (await result.Content.ReadFromJsonAsync<ApiErrorDto>(cancellationToken))!.Code);
        var after = await Snapshot(client);
        Assert.Equal(before.Epoch, after.Epoch);
        Assert.Equal(before.LastOperationSequence, after.LastOperationSequence);
        Assert.Equal(before.Stores[0].Reserved, after.Stores[0].Reserved);
    }

    [Fact]
    public async Task NumericCutoffAloneCannotPinClosingAcrossStreams()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        await Speed(client, 1);
        time.Advance(TimeSpan.FromMinutes(10));
        await Visible(client, Tab, true);
        await Snapshot(client);
        var fees = await client.GetFromJsonAsync<OperationPageDto>("/api/v1/operations?type=operating_expense", cancellationToken);
        var cutoff = Assert.Single(fees!.Items).Sequence;
        var numeric = await client.GetFromJsonAsync<OperationPageDto>($"/api/v1/operations?snapshot={cutoff}", cancellationToken);
        Assert.Equal(cutoff, numeric!.SnapshotSequence);
        foreach (var suffix in new[] { $"snapshot={cutoff}", $"snapshot={cutoff}&viewId={numeric.ViewId}" })
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("/api/v1/reports?" + suffix, cancellationToken)).StatusCode);
        var pinned = await client.GetFromJsonAsync<BusinessReportDto>($"/api/v1/reports?viewId={fees.ViewId}", cancellationToken);
        Assert.True(pinned!.CashReconciles);
        Assert.Single(pinned.Days);
    }

    [Fact]
    public async Task AckTargetsOnlyTheNamedOldestReturn()
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        using var host = new GameHost(folder.Path, time);
        using var client = host.CreateClient();
        await Visible(client, Tab, true);
        for (var i = 0; i < 2; i++)
        {
            await Visible(client, Tab, false);
            time.Advance(TimeSpan.FromSeconds(4));
            await Visible(client, Tab, true);
        }
        var state = await Snapshot(client);
        var id = state.ReturnSummary!.Id;
        foreach (Guid? wrong in new Guid?[] { null, Guid.Empty, Guid.NewGuid() })
        {
            using var response = await Post(client, new(Guid.NewGuid(), state.Epoch, state.CommandVersion,
                GameCommands.AcknowledgeReturn, SummaryId: wrong));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(id, (await Snapshot(client)).ReturnSummary!.Id);
        }
        var ack = new GameCommandDto(Guid.NewGuid(), state.Epoch, state.CommandVersion,
            GameCommands.AcknowledgeReturn, SummaryId: id);
        Assert.Equal(await Submit(client, ack), await Submit(client, ack));
        var second = (await Snapshot(client)).ReturnSummary!.Id;
        Assert.NotEqual(id, second);
        // Legacy successful receipts contain no summaryId. Replaying them must never dismiss the second summary.
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder.Path, "lavka.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Receipts SET Payload=json_remove(Payload,'$.summaryId') WHERE CommandId=$id";
            command.Parameters.AddWithValue("$id", ack.CommandId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var historicalReceipt = await Submit(client, ack with { SummaryId = null });
        Assert.Equal(ack.CommandId, historicalReceipt.CommandId);
        Assert.Equal(second, (await Snapshot(client)).ReturnSummary!.Id);
    }

    [Theory]
    [InlineData("rule-decisions")]
    [InlineData("forecast-changes")]
    public async Task ASignalPageCannotContinueInADifferentWorld(string kind)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        using var host = new GameHost(folder.Path, new ControlledClock());
        using var client = host.CreateClient();
        var state = await Snapshot(client);
        var path = "/api/v1/" + kind;
        var epoch = kind == "rule-decisions"
            ? (await client.GetFromJsonAsync<RuleDecisionPageDto>(path, cancellationToken))!.Epoch
            : (await client.GetFromJsonAsync<ForecastChangePageDto>(path, cancellationToken))!.Epoch;
        Assert.Equal(state.Epoch, epoch);
        var page = path + "?before=1&snapshot=0";
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(page, cancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(page + "&epoch=" + epoch, cancellationToken)).StatusCode);
        await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync("/api/v1/game/new",
            new NewGameDto(Guid.NewGuid(), epoch, 4815), cancellationToken));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(page + "&epoch=" + epoch, cancellationToken)).StatusCode);
    }
}

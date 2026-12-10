using System.Net;
using System.Net.Http.Json;
using Lavka.Contracts;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    [Fact]
    public async Task LegacySaveIsBackedUpAndMigratedWithoutChangingCommittedFacts()
    {
        using var folder = new SaveFolder();
        var time = new ControlledClock();
        GameSnapshotDto initial;
        using (var old = new GameHost(folder.Path, time))
        using (var client = old.CreateClient())
        {
            initial = await Snapshot(client);
            await Submit(client, new(Guid.NewGuid(), initial.Epoch, initial.CommandVersion, GameCommands.Order,
                ProductId: "water", Quantity: 3));
            initial = await Snapshot(client);
        }
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder.Path, "lavka.db"), Pooling = false }.ToString()))
        {
            connection.Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT World FROM Saves";
            var w = JsonNode.Parse((string)read.ExecuteScalar()!)!.AsObject();
            static void Keep(JsonObject obj, params string[] names)
            {
                foreach (var key in obj.Select(p => p.Key).Except(names).ToArray()) obj.Remove(key);
            }
            Keep(w, "saveId","seed","gameTimeMilliseconds","lastOperationSequence","kiosk","activity");
            var k = w["kiosk"]!.AsObject();
            Keep(k, "cash","debt","revenue","profit","suspended","sold","requested","lostStock","lostQueue","priceRefused",
                "readyAt","nextSlot","nextClose","lastActivitySequence","shelves","orders","queue");
            foreach (var item in k["orders"]!.AsArray())
                Keep(item!.AsObject(), "id","productId","productName","quantity","unitCost","dueGameTimeMilliseconds");
            using var alter = connection.CreateCommand();
            alter.CommandText = """
                UPDATE Ledger SET Details=json_remove(Details,'$.orderedQuantity','$.unitCost','$.unitPrice',
                    '$.walletDelta','$.walletAfter','$.source');
                DROP TABLE History; DROP TABLE GameSettings; DROP TABLE ScenarioRuns;
                DROP TABLE AdminReceipts; DROP TABLE BackupCatalog;
                DELETE FROM __EFMigrationsHistory WHERE MigrationId='20261209000200_FullWorld';
                UPDATE Saves SET Format=1, World=$world, Clock=json_remove(Clock,'$.recovery');
                """;
            alter.Parameters.AddWithValue("$world",w.ToJsonString());
            alter.ExecuteNonQuery();
        }
        var entries = SqlCount(folder.Path, "SELECT count(*) FROM Ledger");
        using var migrated = new GameHost(folder.Path, time);
        using var active = migrated.CreateClient();
        var after = await Snapshot(active);
        Assert.Equal(initial.Stores[0].Cash, after.Stores[0].Cash);
        Assert.Equal(initial.Stores[0].Reserved, after.Stores[0].Reserved);
        Assert.Equal(initial.Stores[0].Orders[0].Id, Assert.Single(after.Stores[0].Orders).Id);
        Assert.Equal(initial.Epoch, after.Epoch);
        Assert.Equal(2, after.FormatVersion);
        Assert.Equal(entries, SqlCount(folder.Path, "SELECT count(*) FROM Ledger"));
        var backups = await active.GetFromJsonAsync<SaveBackupDto[]>("/api/v1/backups", TestContext.Current.CancellationToken);
        Assert.Contains(backups!, b => b.FormatVersion == 1);
    }

    [Fact]
    public async Task BackupRestoreAndNewWorldAreEpochSafeAndIdempotent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder=new SaveFolder(); using var host=new GameHost(folder.Path,new ControlledClock());
        using var client=host.CreateClient();
        var start=await Snapshot(client);
        await Submit(client,new(Guid.NewGuid(),start.Epoch,start.CommandVersion,GameCommands.Order,ProductId:"bread",Quantity:3));
        var ordered=await Snapshot(client);
        var request=new BackupRequestDto(Guid.NewGuid(),ordered.Epoch);
        var backup=await Body<SaveBackupDto>(await client.PostAsJsonAsync("/api/v1/backups",request,cancellationToken));
        Assert.Equal(backup,await Body<SaveBackupDto>(await client.PostAsJsonAsync("/api/v1/backups",request,cancellationToken)));
        var fresh=await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync("/api/v1/game/new",
            new NewGameDto(Guid.NewGuid(),ordered.Epoch,77),cancellationToken));
        var empty=await Snapshot(client);
        Assert.Empty(empty.Stores[0].Orders); Assert.Equal(77,empty.Seed);
        Assert.NotEqual(ordered.Epoch,fresh.Epoch);
        var restore=new RestoreBackupDto(Guid.NewGuid(),fresh.Epoch);
        var route=$"/api/v1/backups/{backup.Id}/restore";
        var receipt=await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync(route,restore,cancellationToken));
        Assert.Equal(receipt,await Body<WorldChangeReceiptDto>(await client.PostAsJsonAsync(route,restore,cancellationToken)));
        var recovered=await Snapshot(client);
        Assert.NotEqual(ordered.Epoch,recovered.Epoch); Assert.Equal(ordered.SaveId,recovered.SaveId);
        Assert.Equal(ordered.Stores[0].Orders[0],Assert.Single(recovered.Stores[0].Orders));
        Assert.Equal(HttpStatusCode.Conflict,(await client.GetAsync($"/api/v1/operations?epoch={ordered.Epoch}",cancellationToken)).StatusCode);
        var report=await client.GetFromJsonAsync<BusinessReportDto>("/api/v1/reports",cancellationToken);
        Assert.True(report!.CashReconciles); Assert.True(report.ProfitReconciles);
    }

    [Fact]
    public async Task ReportAndJournalShareFinancialAndDemandCutoffs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder=new SaveFolder(); var clock=new ControlledClock();
        using var host=new GameHost(folder.Path,clock); using var client=host.CreateClient();
        await Visible(client,Tab,true);
        var state=await Snapshot(client);
        await Submit(client,new(Guid.NewGuid(),state.Epoch,state.CommandVersion,GameCommands.Rule,
            ProductId:"bread",Enabled:true,Threshold:7,CoveragePercent:100));
        await Speed(client,1);
        clock.Advance(TimeSpan.FromMinutes(10));
        await Visible(client,Tab,true); await Snapshot(client);
        var first=await client.GetFromJsonAsync<OperationPageDto>("/api/v1/operations?storeId=home&productId=bread&type=sale&fromDay=1&toDay=1",cancellationToken);
        var path=$"/api/v1/reports?storeId=home&productId=bread&type=sale&fromDay=1&toDay=1&viewId={first!.ViewId}&snapshot={first.SnapshotSequence}&epoch={first.Epoch}";
        var report=await client.GetFromJsonAsync<BusinessReportDto>(path,cancellationToken);
        Assert.True(report!.CashReconciles); Assert.True(report.ProfitReconciles);
        Assert.True(report.Demand.Reconciles); Assert.True(report.Demand.CompleteCoverage);
        Assert.Equal(first.TotalCount,report.OperationCount); Assert.Equal(first.CashDelta,report.FilteredCashDelta);
        Assert.Equal(first.Revenue,report.FilteredRevenue);
        var rules=await client.GetFromJsonAsync<RuleDecisionPageDto>("/api/v1/rule-decisions?storeId=home&productId=bread",cancellationToken);
        Assert.NotEmpty(rules!.Items);
        var forecast=await client.GetFromJsonAsync<ForecastChangePageDto>("/api/v1/forecast-changes?storeId=home&productId=bread",cancellationToken);
        Assert.NotEmpty(forecast!.Items);
        clock.Advance(TimeSpan.FromMinutes(10));
        await Visible(client,Tab,true); await Snapshot(client);
        var same=await client.GetFromJsonAsync<BusinessReportDto>(path,cancellationToken);
        Assert.Equal(report.Demand,same!.Demand); Assert.Equal(report.ClosingCash,same.ClosingCash);
        Assert.Equal(report.ViewId,same.ViewId);
    }

    [Fact]
    public async Task PreparedCopyProducesTenThousandRowsWithoutChangingLiveSaveAndRepeatsExactEvents()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var folder=new SaveFolder(); using var host=new GameHost(folder.Path,new ControlledClock());
        using var client=host.CreateClient();
        var live=await Snapshot(client);
        var request=new ScenarioStartDto(Guid.NewGuid(),live.Epoch,60);
        var started=await Body<ScenarioDto>(await client.PostAsJsonAsync("/api/v1/scenarios",request,cancellationToken));
        Assert.Equal(started.Id,(await Body<ScenarioDto>(await client.PostAsJsonAsync("/api/v1/scenarios",request,cancellationToken))).Id);
        async Task<ScenarioDto> Complete(Guid id)
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));
            while(true)
            {
                var s=await client.GetFromJsonAsync<ScenarioDto>($"/api/v1/scenarios/{id}",deadline.Token);
                if(s!.Status=="completed") return s;
                Assert.NotEqual("failed",s.Status); await Task.Delay(100,deadline.Token);
            }
        }
        var finished=await Complete(started.Id); Assert.True(finished.OperationCount>=10_000);
        var report=await client.GetFromJsonAsync<BusinessReportDto>($"/api/v1/scenarios/{started.Id}/reports",cancellationToken);
        Assert.True(report!.CashReconciles);Assert.True(report.ProfitReconciles);Assert.True(report.Demand.Reconciles);
        Assert.All(report.Stock,s=>Assert.True(s.Reconciles));
        var repeat=await Body<ScenarioDto>(await client.PostAsJsonAsync("/api/v1/scenarios",
            new ScenarioStartDto(Guid.NewGuid(),live.Epoch,60,RepeatScenarioId:started.Id),cancellationToken));
        Assert.Equal(finished.OperationCount,(await Complete(repeat.Id)).OperationCount);
        var firstPage=await client.GetFromJsonAsync<OperationPageDto>($"/api/v1/scenarios/{started.Id}/operations",cancellationToken);
        var repeated=await client.GetFromJsonAsync<OperationPageDto>($"/api/v1/scenarios/{repeat.Id}/operations",cancellationToken);
        Assert.Equal(firstPage!.Items.ToArray(),repeated!.Items.ToArray());
        var after=await Snapshot(client);
        Assert.Equal(live.LastOperationSequence,after.LastOperationSequence); Assert.Equal(live.Epoch,after.Epoch);
        Assert.Equal(live.Stores[0].Cash,after.Stores[0].Cash);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Lavka.Contracts;
using Lavka.Server.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    private const string LegacyMigration = "20261209000100_InitialGame";

    [Fact]
    public async Task LegacyMigrationBackupRestoresOriginalFactsAndRejectsUnknownFormat()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        var path = Path.Combine(folder.Path, "lavka.db");
        GameSnapshotDto original;
        using (var old = new GameHost(folder.Path, clock, manualTicks: true))
        using (var client = old.CreateClient())
        {
            await Visible(client, Tab, true);
            await Speed(client, 1);
            for (var step = 0; step < 2; step++)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                await Visible(client, Tab, true);
            }
            await Speed(client, 0);
            var current = await Snapshot(client);
            await Submit(client, new(Guid.NewGuid(), current.Epoch, current.CommandVersion,
                GameCommands.Order, ProductId: "water", Quantity: 3));
            original = await Snapshot(client);
        }
        Assert.True(original.GameTimeMilliseconds > 0);
        await WriteLegacyFormatAsync(path, ct);
        var originalSave = await ReadAcceptanceSaveAsync(path, ct);
        var originalLedger = await ReadAcceptanceLedgerAsync(path, ct);
        Assert.Equal(1, originalSave.Format);
        Assert.Equal(original.LastOperationSequence, originalLedger.LongLength);

        using var migratedHost = new GameHost(folder.Path, clock, manualTicks: true);
        using var active = migratedHost.CreateClient();
        var migrated = await Snapshot(active);
        Assert.Equal(2, migrated.FormatVersion);
        Assert.Equal(original.SaveId, migrated.SaveId);
        Assert.Equal(original.Epoch, migrated.Epoch);
        Assert.Equal(original.GameTimeMilliseconds, migrated.GameTimeMilliseconds);
        Assert.Equal(original.LastOperationSequence, migrated.LastOperationSequence);
        Assert.Equal(original.EconomyVersion, migrated.EconomyVersion);
        Assert.Equal(original.EconomyHash, migrated.EconomyHash);
        Assert.Equal(original.Stores.Single().Cash, migrated.Stores.Single().Cash);
        Assert.Equal(original.Stores.Single().Reserved, migrated.Stores.Single().Reserved);
        Assert.Equal(Assert.Single(original.Stores.Single().Orders), Assert.Single(migrated.Stores.Single().Orders));
        Assert.Equal(originalLedger, await ReadAcceptanceLedgerAsync(path, ct));

        var catalog = await active.GetFromJsonAsync<SaveBackupDto[]>("/api/v1/backups", ct);
        var backup = Assert.Single(catalog!, entry => entry.FormatVersion == 1);
        Assert.Equal(original.SaveId, backup.SaveId);
        Assert.Equal(original.EconomyVersion, backup.EconomyVersion);
        Assert.Equal(original.GameTimeMilliseconds, backup.GameTimeMilliseconds);
        var backupPath = Path.Combine(folder.Path, "backups", backup.Id.ToString("N") + ".db");
        Assert.Equal(originalSave, await ReadAcceptanceSaveAsync(backupPath, ct));
        Assert.Equal(originalLedger, await ReadAcceptanceLedgerAsync(backupPath, ct));
        await AssertLegacyBackupIntegrityAsync(backupPath, ct);

        var bread = migrated.Stores.Single().Products.Single(item => item.Id == "bread");
        await Submit(active, new(Guid.NewGuid(), migrated.Epoch, migrated.CommandVersion,
            GameCommands.Price, ProductId: bread.Id, Price: bread.Price + 100));
        var changed = await Snapshot(active);
        Assert.NotEqual(bread.Price, changed.Stores.Single().Products.Single(item => item.Id == bread.Id).Price);
        var restoreRoute = $"/api/v1/backups/{backup.Id}/restore";
        var receipt = await Body<WorldChangeReceiptDto>(await active.PostAsJsonAsync(restoreRoute,
            new RestoreBackupDto(Guid.NewGuid(), changed.Epoch), ct));
        var restored = await Snapshot(active);
        Assert.NotEqual(changed.Epoch, restored.Epoch);
        Assert.Equal(receipt.Epoch, restored.Epoch);
        Assert.Equal(0L, restored.CommandVersion);
        AssertSavedBusinessState(migrated, restored);
        Assert.Equal(original.EconomyVersion, restored.EconomyVersion);
        Assert.Equal(original.EconomyHash, restored.EconomyHash);
        Assert.Equal(originalLedger, await ReadAcceptanceLedgerAsync(path, ct));
        Assert.Equal(originalSave, await ReadAcceptanceSaveAsync(backupPath, ct));

        var stale = new GameCommandDto(Guid.NewGuid(), changed.Epoch, changed.CommandVersion,
            GameCommands.Order, ProductId: "water", Quantity: 1);
        using var staleResponse = await active.PostAsJsonAsync("/api/v1/game/commands", stale, ct);
        await AssertAcceptanceError(staleResponse, HttpStatusCode.Conflict, "epoch", ct);

        // Change only the format marker in the test's backup. Its SQLite schema stays v1.
        await using (var unsupported = OpenAcceptanceDatabase(backupPath, SqliteOpenMode.ReadWrite))
            await unsupported.Database.ExecuteSqlRawAsync("UPDATE Saves SET Format = 99", ct);
        var beforeRejection = await ReadAcceptanceSaveAsync(path, ct);
        var catalogBeforeRejection = await active.GetFromJsonAsync<SaveBackupDto[]>("/api/v1/backups", ct);
        using var rejected = await active.PostAsJsonAsync(restoreRoute,
            new RestoreBackupDto(Guid.NewGuid(), restored.Epoch), ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<ApiErrorDto>(ct);
        Assert.NotNull(error);
        Assert.Equal("invalid_backup", error.Code);
        Assert.Contains("формата копии не поддерживается", error.Message);
        Assert.Equal(beforeRejection, await ReadAcceptanceSaveAsync(path, ct));
        Assert.Equal(originalLedger, await ReadAcceptanceLedgerAsync(path, ct));
        Assert.Equal(restored.Epoch, (await Snapshot(active)).Epoch);
        var catalogAfterRejection = await active.GetFromJsonAsync<SaveBackupDto[]>("/api/v1/backups", ct);
        Assert.Equal(catalogBeforeRejection!.OrderBy(entry => entry.Id), catalogAfterRejection!.OrderBy(entry => entry.Id));
        Assert.Equal(99, (await ReadAcceptanceSaveAsync(backupPath, ct)).Format);
    }

    private static async Task WriteLegacyFormatAsync(string path, CancellationToken ct)
    {
        await using var db = OpenAcceptanceDatabase(path, SqliteOpenMode.ReadWrite);
        await db.Database.MigrateAsync(LegacyMigration, ct);
        var save = await db.Saves.SingleAsync(ct);
        var world = JsonNode.Parse(save.World)!.AsObject();
        Retain(world, "saveId", "seed", "gameTimeMilliseconds", "lastOperationSequence", "kiosk", "activity");
        var kiosk = world["kiosk"]!.AsObject();
        Retain(kiosk, "cash", "debt", "revenue", "profit", "suspended", "sold", "requested", "lostStock",
            "lostQueue", "priceRefused", "readyAt", "nextSlot", "nextClose", "lastActivitySequence", "shelves", "orders", "queue");
        foreach (var order in kiosk["orders"]!.AsArray())
            Retain(order!.AsObject(), "id", "productId", "productName", "quantity", "unitCost", "dueGameTimeMilliseconds");
        save.World = world.ToJsonString();
        var clock = JsonNode.Parse(save.Clock)!.AsObject();
        clock.Remove("recovery");
        save.Clock = clock.ToJsonString();
        save.Format = 1;
        foreach (var entry in await db.Ledger.ToArrayAsync(ct))
        {
            var details = JsonNode.Parse(entry.Details)!.AsObject();
            foreach (var key in new[] { "unitPrice", "unitCost", "walletDelta", "walletAfter", "source", "orderedQuantity" })
                details.Remove(key);
            entry.Details = details.ToJsonString();
        }
        await db.SaveChangesAsync(ct);

        static void Retain(JsonObject value, params string[] keys)
        {
            foreach (var extra in value.Select(property => property.Key).Except(keys).ToArray())
                value.Remove(extra);
        }
    }

    private static async Task AssertLegacyBackupIntegrityAsync(string path, CancellationToken ct)
    {
        await using var db = OpenAcceptanceDatabase(path, SqliteOpenMode.ReadOnly);
        Assert.Equal(LegacyMigration, Assert.Single(await db.Database.GetAppliedMigrationsAsync(ct)));
        await db.Database.OpenConnectionAsync(ct);
        await using var check = db.Database.GetDbConnection().CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", await check.ExecuteScalarAsync(ct));
        check.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, await check.ExecuteScalarAsync(ct));
        check.CommandText = "PRAGMA foreign_key_check";
        Assert.Null(await check.ExecuteScalarAsync(ct));
    }

    private static async Task<(int Format, string World, string Clock, string EconomyHash)> ReadAcceptanceSaveAsync(
        string path, CancellationToken ct)
    {
        await using var db = OpenAcceptanceDatabase(path, SqliteOpenMode.ReadOnly);
        var save = await db.Saves.AsNoTracking().SingleAsync(ct);
        return (save.Format, save.World, save.Clock, save.EconomyHash);
    }

    private static async Task<string[]> ReadAcceptanceLedgerAsync(string path, CancellationToken ct)
    {
        await using var db = OpenAcceptanceDatabase(path, SqliteOpenMode.ReadOnly);
        return await db.Ledger.OrderBy(entry => entry.Sequence).Select(entry => entry.Details).ToArrayAsync(ct);
    }

    private static GameDatabase OpenAcceptanceDatabase(string path, SqliteOpenMode mode) => new(
        new DbContextOptionsBuilder<GameDatabase>().UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, ForeignKeys = true
        }.ToString()).Options);
}

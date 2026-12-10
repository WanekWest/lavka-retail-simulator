using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lavka.Contracts;
using Lavka.Domain;
using Lavka.Server.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server;

public sealed partial class GameSession
{
    private static string Hash(string cfg) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cfg)));
    private static string VersionOf(string cfg)
    {
        using var json = JsonDocument.Parse(cfg);
        return json.RootElement.GetProperty("version").GetString() ?? throw new InvalidDataException("Версия экономики отсутствует.");
    }

    private Task<string> InstalledConfigAsync(CancellationToken ct)
    {
        var p = Path.Combine(environment.ContentRootPath, "Data", "economy.json");
        if (!File.Exists(p)) p = Path.Combine(AppContext.BaseDirectory, "Data", "economy.json");
        return File.ReadAllTextAsync(p, ct);
    }

    private void Publish(Session world, string cfg, long since)
    {
        engine = new GameEngine(EconomyConfig.Load(cfg));
        economyJson = cfg; economyHash = Hash(cfg); economyVersion = VersionOf(cfg);
        detailedSince = since; current = world;
        Interlocked.Exchange(ref committedRevision, current.Clock.Revision);
    }

    private async Task OpenDatabaseAsync(CancellationToken ct)
    {
        var existed = File.Exists(files.DatabasePath);
        await using var db = await databases.CreateDbContextAsync(ct);
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToHashSet();
        var supported = db.Database.GetMigrations().ToHashSet();
        if (existed && (applied.Count == 0 || applied.Except(supported).Any()))
            throw new InvalidDataException("Неизвестная схема сохранения. Исходный файл оставлен на месте.");
        var old = existed ? await db.Saves.AsNoTracking().SingleAsync(ct) : null;
        if (old is not null && old.Format is not (1 or 2)) throw new InvalidDataException("Неизвестный формат мира.");
        SaveBackupDto? previous = null;
        string? cfg = null;
        if (old?.Format == 1)
        {
            cfg = await InstalledConfigAsync(ct);
            if (!Hash(cfg).Equals(old.EconomyHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Для переноса v0.1 требуется исходный файл экономики с совпадающим SHA-256.");
            SaveValidation.CheckShape(old.World, old.Clock);
            previous = MakeBackup(old, cfg, "Перед миграцией v0.1");
        }
        if (!applied.SetEquals(supported)) await db.Database.MigrateAsync(ct);
        if (old is null)
        {
            cfg = await InstalledConfigAsync(ct);
            var game = new GameEngine(EconomyConfig.Load(cfg));
            var fresh = new Session(game.Create(Guid.NewGuid(), 4815), new SaveClock
                { CoveredUtcMs = time.GetUtcNow().ToUnixTimeMilliseconds() });
            Publish(fresh, cfg, 0);
            await CommitAsync(fresh, null, ct);
            return;
        }
        if (old.Format == 1)
        {
            var game = new GameEngine(EconomyConfig.Load(cfg!));
            var w = Read<GameState>(old.World);
            var c = Read<SaveClock>(old.Clock);
            var migrated = new Session(w, c);
            await SaveValidation.CheckConsistencyAsync(migrated, db, game, ct, legacy: true);
            var day = checked((int)(w.GameTimeMilliseconds / 43_200_000) + 1);
            var today = await db.Ledger.Where(x => x.TradingDay == day).OrderBy(x => x.Sequence)
                .Select(x => x.Details).ToArrayAsync(ct);
            game.UpgradeLegacy(w, today.Select(Read<OperationDto>).ToArray());
            game.ValidateState(w);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // The old ledger remains byte-for-byte intact; its query index is rebuilt from the facts.
            var oldRows = await db.Ledger.AsNoTracking().OrderBy(x => x.Sequence).Select(x => x.Details).ToListAsync(ct);
            db.History.AddRange(oldRows.Select(j => History.Operation(Guid.Empty, Read<OperationDto>(j))));
            await StageCoreAsync(db, migrated, cfg!, w.GameTimeMilliseconds, ct);
            db.Backups.Add(new BackupRow { Id = previous!.Id, Details = Write(previous) });
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
            History.Clear(w); Publish(migrated, cfg!, w.GameTimeMilliseconds);
            return;
        }
        var restored = await LoadFullAsync(db, ct);
        Publish(restored.State, restored.Config, restored.Since);
    }

    private async Task<(Session State, string Config, long Since)> LoadFullAsync(GameDatabase db, CancellationToken ct)
    {
        var row = await db.Saves.AsNoTracking().SingleAsync(ct);
        var pinned = await db.Settings.AsNoTracking().SingleAsync(ct);
        if (row.Format != 2 || !string.Equals(Hash(pinned.EconomyJson), row.EconomyHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Не совпадает формат или хеш сохранённой экономики.");
        var world = Read<GameState>(row.World); var clock = Read<SaveClock>(row.Clock);
        SaveValidation.CheckCompleteJson(row.World, Write(world));
        SaveValidation.CheckCompleteJson(row.Clock, Write(clock));
        if (pinned.DemandSince != world.DetailedDemandSinceGameMilliseconds)
            throw new InvalidDataException("Не совпадает граница подробной истории.");
        var loaded = new Session(world, clock);
        var rules = new GameEngine(EconomyConfig.Load(pinned.EconomyJson));
        rules.ValidateState(world);
        await SaveValidation.CheckConsistencyAsync(loaded, db, rules, ct, legacy: false);
        return (loaded, pinned.EconomyJson, pinned.DemandSince);
    }

    private static async Task StageCoreAsync(GameDatabase db, Session session, string cfg, long since, CancellationToken ct)
    {
        var row = await db.Saves.FindAsync(new object[] { 1 }, ct);
        if (row is null) { row = new SaveRow { Id = 1 }; db.Saves.Add(row); }
        row.Format = 2; row.World = Write(session.World); row.Clock = Write(session.Clock); row.EconomyHash = Hash(cfg);
        var settings = await db.Settings.FindAsync(new object[] { 1 }, ct);
        if (settings is null) { settings = new SettingsRow { Id = 1 }; db.Settings.Add(settings); }
        settings.EconomyJson = cfg; settings.DemandSince = since;
        foreach (var op in session.World.PendingOperations)
            db.Ledger.Add(new LedgerRow { Sequence = op.Sequence, TradingDay = op.TradingDay, Type = op.Type,
                ProductId = op.ProductId, CashDelta = op.CashDelta, RevenueDelta = op.RevenueDelta,
                ProfitDelta = op.ProfitDelta, Details = Write(op) });
        History.Append(db, Guid.Empty, session.World);
    }

    private string BackupPath(Guid id) => Path.Combine(files.DirectoryPath, "backups", id.ToString("N") + ".db");
    private SaveBackupDto MakeBackup(SaveRow row, string cfg, string reason)
    {
        var id = Guid.NewGuid(); var path = BackupPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            using (var source = Connection(files.DatabasePath, SqliteOpenMode.ReadOnly))
            using (var dest = Connection(temp, SqliteOpenMode.ReadWriteCreate))
            {
                source.Open(); dest.Open(); source.BackupDatabase(dest);
                using var check = dest.CreateCommand(); check.CommandText = "PRAGMA integrity_check";
                if (!Equals(check.ExecuteScalar(), "ok")) throw new InvalidDataException("Резервная копия повреждена.");
                check.CommandText = "PRAGMA foreign_key_check";
                if (check.ExecuteScalar() is not null) throw new InvalidDataException("Нарушена целостность связей.");
            }
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        var w = Read<GameState>(row.World);
        return new SaveBackupDto(id, time.GetUtcNow(), w.SaveId, w.Seed, row.Format, VersionOf(cfg), w.GameTimeMilliseconds, reason);
    }

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
        { DataSource = path, Pooling = false, Mode = mode, ForeignKeys = true }.ToString());

    public async Task<IReadOnlyList<SaveBackupDto>> BackupsAsync(CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var backups = await db.Backups.AsNoTracking().Select(b => b.Details).ToListAsync(ct);
        return backups.Select(Read<SaveBackupDto>).OrderByDescending(b => b.CreatedAtUtc).ToArray();
    }

    private static async Task<T?> ExistingAdmin<T>(GameDatabase db, Guid id, string payload, CancellationToken ct) where T : class
    {
        if (id == Guid.Empty) throw Bad("request_id", "Укажите идентификатор запроса.");
        var prior = await db.Admin.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (prior is null) return null;
        if (prior.Payload != payload) throw Conflict("request_id", "Идентификатор уже использован для другой операции.");
        return Read<T>(prior.Result);
    }

    private static void RecordAdmin<T>(GameDatabase db, Guid id, string payload, T result) =>
        db.Admin.Add(new AdminReceipt { Id = id, Payload = payload, Result = Write(result) });

    private void CheckEpoch(Guid expected)
    {
        if (expected != current.Clock.Epoch) throw Conflict("epoch", "Сохранение изменилось. Обновите экран.");
    }

    public Task<SaveBackupDto> BackupAsync(BackupRequestDto request, CancellationToken ct) => Exclusive(async () =>
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var payload = "backup:" + Write(request);
        var prior = await ExistingAdmin<SaveBackupDto>(db, request.RequestId, payload, ct);
        if (prior is not null) return prior;
        CheckEpoch(request.ExpectedEpoch); await ReadyForCommandAsync(ct);
        var row = await db.Saves.AsNoTracking().SingleAsync(ct);
        var backup = MakeBackup(row, economyJson, "Копия игрока");
        db.Backups.Add(new BackupRow { Id = backup.Id, Details = Write(backup) });
        RecordAdmin(db, request.RequestId, payload, backup); await db.SaveChangesAsync(ct);
        return backup;
    }, ct);

    public Task<WorldChangeReceiptDto> NewAsync(NewGameDto request, CancellationToken ct) =>
        ReplaceAsync(request.RequestId, request.ExpectedEpoch, null, request.Seed, "new:" + Write(request), ct);

    public async Task<WorldChangeReceiptDto> RestoreAsync(Guid id, RestoreBackupDto request, CancellationToken ct)
    {
        try { return await ReplaceAsync(request.RequestId, request.ExpectedEpoch, id, 0, $"restore:{id}:" + Write(request), ct); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        {
            throw new ApiFailure(422, "invalid_backup", "Копия содержит несогласованные данные. Текущая игра сохранена.");
        }
    }

    private Task<WorldChangeReceiptDto> ReplaceAsync(Guid requestId, Guid expected, Guid? backupId,
        int seed, string payload, CancellationToken ct) => Exclusive(async () =>
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var prior = await ExistingAdmin<WorldChangeReceiptDto>(db, requestId, payload, ct);
        if (prior is not null) return prior;
        CheckEpoch(expected); await ReadyForCommandAsync(ct);
        Session next;
        string cfg;
        long since;
        using var fileConnection = backupId.HasValue ? Connection(BackupPath(backupId.Value), SqliteOpenMode.ReadOnly) : null;
        await using var source = fileConnection is null ? null : new GameDatabase(
            new DbContextOptionsBuilder<GameDatabase>().UseSqlite(fileConnection).Options);
        var legacy = false;
        if (source is null)
        {
            cfg = await InstalledConfigAsync(ct); since = 0;
            next = new(new GameEngine(EconomyConfig.Load(cfg)).Create(Guid.NewGuid(), seed), new SaveClock());
        }
        else
        {
            if (!await db.Backups.AnyAsync(b => b.Id == backupId, ct) || !File.Exists(BackupPath(backupId!.Value)))
                throw new ApiFailure(404, "backup", "Копия не найдена.");
            var stored = await source.Saves.AsNoTracking().SingleAsync(ct);
            if (stored.Format is not (1 or 2))
                throw new ApiFailure(422, "invalid_backup", "Версия формата копии не поддерживается. Текущая игра сохранена.");
            legacy = stored.Format == 1;
            if (legacy)
            {
                cfg = await InstalledConfigAsync(ct);
                if (!string.Equals(Hash(cfg), stored.EconomyHash, StringComparison.OrdinalIgnoreCase))
                    throw Conflict("economy", "Старой копии требуется исходная экономика.");
                SaveValidation.CheckShape(stored.World, stored.Clock);
                next = new(Read<GameState>(stored.World), Read<SaveClock>(stored.Clock));
                var game = new GameEngine(EconomyConfig.Load(cfg));
                await SaveValidation.CheckConsistencyAsync(next, source, game, ct, legacy: true);
                var day = checked((int)(next.World.GameTimeMilliseconds / 43_200_000) + 1);
                var rows = await source.Ledger.Where(x => x.TradingDay == day).OrderBy(x => x.Sequence).Select(x => x.Details).ToListAsync(ct);
                game.UpgradeLegacy(next.World, rows.Select(Read<OperationDto>).ToArray());
                game.ValidateState(next.World); since = next.World.GameTimeMilliseconds;
            }
            else (next, cfg, since) = await LoadFullAsync(source, ct);
        }
        var rollback = MakeBackup(await db.Saves.AsNoTracking().SingleAsync(ct), economyJson,
            backupId.HasValue ? "До восстановления" : "До новой игры");
        // Restore explicitly returns to the backed-up instant. Future elapsed time starts now.
        next.Clock.Epoch = Guid.NewGuid(); next.Clock.CommandVersion = 0;
        next.Clock.Revision = checked(current.Clock.Revision + 1); next.Clock.CoveredUtcMs = Now();
        next.Clock.Leases.Clear(); next.Clock.Away = null; next.Clock.Recovery = null; next.Clock.SeenPlayer = false;
        var result = new WorldChangeReceiptDto(requestId, next.World.SaveId, next.Clock.Epoch,
            backupId.HasValue ? "Копия восстановлена." : "Новая игра создана.", rollback.Id);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Receipts.ExecuteDeleteAsync(ct); await db.Ledger.ExecuteDeleteAsync(ct);
        await db.History.Where(x => x.Scope == Guid.Empty).ExecuteDeleteAsync(ct);
        if (source is not null)
        {
            await foreach (var row in source.Ledger.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
            {
                db.Ledger.Add(row);
                if (legacy) db.History.Add(History.Operation(Guid.Empty, Read<OperationDto>(row.Details)));
                if (row.Sequence % 500 == 0) { await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); }
            }
            if (!legacy)
            {
                int batch = 0;
                await foreach (var h in source.History.AsNoTracking().Where(x => x.Scope == Guid.Empty).AsAsyncEnumerable().WithCancellation(ct))
                {
                    db.History.Add(h);
                    if (++batch % 500 == 0) { await db.SaveChangesAsync(ct); db.ChangeTracker.Clear(); }
                }
            }
        }
        await StageCoreAsync(db, next, cfg, since, ct);
        db.Backups.Add(new BackupRow { Id = rollback.Id, Details = Write(rollback) });
        RecordAdmin(db, requestId, payload, result);
        await db.SaveChangesAsync(ct); await tx.CommitAsync(CancellationToken.None);
        History.Clear(next.World); Publish(next, cfg, since);
        return result;
    }, ct);
}

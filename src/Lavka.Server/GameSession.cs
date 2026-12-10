using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lavka.Contracts;
using Lavka.Domain;
using Lavka.Server.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Lavka.Server;

public sealed class GameFiles
{
    public GameFiles(IConfiguration config)
    {
        var configured = config["Lavka:DataDirectory"];
        DirectoryPath = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lavka")
            : configured);
    }

    public string DirectoryPath { get; }
    public string DatabasePath => Path.Combine(DirectoryPath, "lavka.db");
}

public sealed class ApiFailure(int status, string code, string message, int? max = null) : Exception(message)
{
    public int Status { get; } = status;
    public ApiErrorDto Error { get; } = new(code, message, max);
}

public sealed partial class GameSession(
    IDbContextFactory<GameDatabase> databases, TimeProvider time, GameFiles files,
    IWebHostEnvironment environment) : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim writer = new(1, 1);
    private FileStream? instanceLock;
    private GameEngine engine = null!;
    private volatile Session current = null!;
    private string economyJson = "";
    private string economyVersion = "";
    private long detailedSince;
    private string economyHash = "";
    private long anchorUtc;
    private long anchorTimestamp;
    private long committedRevision;
    public long Revision => Interlocked.Read(ref committedRevision);

    private static T Read<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException("Пустое сохранение.");
    private static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);
    private Session WorkingCopy() => new(Read<GameState>(Write(current.World)), Read<SaveClock>(Write(current.Clock)));

    public async Task InitializeAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(files.DirectoryPath);
        instanceLock = new FileStream(Path.Combine(files.DirectoryPath, "instance.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await OpenDatabaseAsync(ct);
        var utc = time.GetUtcNow().ToUnixTimeMilliseconds();
        anchorTimestamp = time.GetTimestamp();
        var job = current.Clock.Recovery;
        var observedUtc = Math.Max(current.Clock.CoveredUtcMs, job?.TargetUtcMs ?? 0);
        if (job?.PresenceEvents is { Count: > 0 } events)
            observedUtc = Math.Max(observedUtc, events[^1].AtUtcMs);
        anchorUtc = Math.Max(observedUtc, utc);
        await TickAsync(ct);
    }

    private long Now()
    {
        var stamp = time.GetTimestamp();
        var elapsed = time.GetElapsedTime(anchorTimestamp, stamp).Ticks / TimeSpan.TicksPerMillisecond;
        // UTC also covers sleep on platforms whose timestamp counter stops during suspension.
        // An operator's forward clock jump is indistinguishable from an offline period.
        var monotonic = checked(anchorUtc + elapsed);
        var utc = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (utc <= monotonic) return monotonic;
        anchorUtc = utc;
        anchorTimestamp = stamp;
        return utc;
    }

    private async Task CommitAsync(Session next, ReceiptRow? receipt, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await StageCoreAsync(db, next, economyJson, detailedSince, ct);
        if (receipt is not null) db.Receipts.Add(receipt);
        await db.SaveChangesAsync(ct);
        // Once the write is in flight, finish commit before publishing its in-memory result.
        await tx.CommitAsync(CancellationToken.None);
        History.Clear(next.World);
        current = next;
        Interlocked.Exchange(ref committedRevision, current.Clock.Revision);
    }

    private async Task CatchUpAsync(long target, CancellationToken ct)
    {
        while (current.Clock.CoveredUtcMs < target)
        {
            var next = WorkingCopy();
            GameClock.AdvanceBatch(next, engine, target);
            if (next.World.GameTimeMilliseconds != current.World.GameTimeMilliseconds)
                next.Clock.Revision++;
            await CommitAsync(next, null, ct);
        }
    }

    private async Task<T> Exclusive<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await writer.WaitAsync(ct);
        try { return await action(); }
        finally { writer.Release(); }
    }

    public Task<GameSnapshotDto> SnapshotAsync(CancellationToken ct) => Exclusive(async () =>
    {
        var state = current.World;
        var clock = current.Clock;
        await using var db = await databases.CreateDbContextAsync(ct);
        var details = await db.Ledger.AsNoTracking().OrderByDescending(x => x.Sequence)
            .Take(12).Select(x => x.Details).ToListAsync(ct);
        var minute = state.GameTimeMilliseconds / 60_000;
        var localMinute = (int)(minute % 720) + 480;
        return new GameSnapshotDto(state.SaveId, clock.Epoch, clock.Revision, clock.CommandVersion,
            state.GameTimeMilliseconds, checked((int)(minute / 720) + 1), $"{localMinute / 60:00}:{localMinute % 60:00}",
            clock.Speed, state.Seed, time.GetUtcNow(), engine.SnapshotStores(state),
            details.Select(Read<OperationDto>).ToArray(), state.Activity.ToArray(), clock.Returns.FirstOrDefault(),
            engine.SnapshotWallet(state), engine.SnapshotProgression(state), Progress(), economyVersion,
            economyHash, 2, state.LastOperationSequence);
    }, ct);

    public Task<OrderPreviewDto> PreviewAsync(OrderPreviewRequestDto request, CancellationToken ct) =>
        Exclusive(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductId))
                throw Bad("order", "Укажите товар и существующую точку.");
            await ReadyForCommandAsync(ct);
            return engine.PreviewOrder(current.World, request.StoreId, request.ProductId, request.Quantity);
        }, ct);

    public Task<CommandReceiptDto> CommandAsync(GameCommandDto cmd, CancellationToken ct) =>
        Exclusive(async () =>
        {
            if (cmd.CommandId == Guid.Empty || cmd.Epoch == Guid.Empty || cmd.ExpectedCommandVersion < 0)
                throw Bad("command", "Проверьте идентификатор команды и версию игры.");
            if (cmd.Epoch != current.Clock.Epoch) throw Conflict("epoch", "Сохранение изменилось. Обновите состояние.");
            var payload = Write(cmd);
            await using var db = await databases.CreateDbContextAsync(ct);
            var known = await db.Receipts.AsNoTracking().SingleOrDefaultAsync(r =>
                r.Epoch == cmd.Epoch && r.CommandId == cmd.CommandId, ct);
            if (known is not null)
            {
                if (Read<GameCommandDto>(known.Payload) != cmd) throw Conflict("command_id", "Идентификатор уже использован с другими параметрами.");
                if (known.Status == 200) return Read<CommandReceiptDto>(known.Response);
                var priorError = Read<ApiErrorDto>(known.Response);
                throw new ApiFailure(known.Status, priorError.Code, priorError.Message, priorError.MaximumQuantity);
            }
            if (cmd.ExpectedCommandVersion != current.Clock.CommandVersion)
                throw Conflict("command_version", "Другая команда уже выполнена. Обновите состояние.");
            Validate(cmd);
            await ReadyForCommandAsync(ct);
            var next = WorkingCopy();
            var record = new ReceiptRow { Epoch = cmd.Epoch, CommandId = cmd.CommandId, Payload = payload };
            string message;
            Guid? related = null;
            try
            {
                switch (cmd.Kind)
                {
                    case GameCommands.Speed:
                        next.Clock.Speed = cmd.Speed;
                        message = cmd.Speed == 0 ? "Игра на паузе." : $"Скорость ×{cmd.Speed}.";
                        break;
                    case GameCommands.AcknowledgeReturn:
                        if (next.Clock.Returns.Count == 0)
                            throw new ApiFailure(422, "no_return", "Нет непрочитанной сводки.");
                        if (next.Clock.Returns[0].Id != cmd.SummaryId)
                            throw Conflict("return", "Сводка уже изменилась.");
                        related = next.Clock.Returns[0].Id;
                        next.Clock.Returns.RemoveAt(0);
                        message = "Сводка прочитана.";
                        break;
                    default:
                        related = engine.Execute(next.World, cmd);
                        message = cmd.Kind switch
                        {
                            GameCommands.Order => "Заказ принят.", GameCommands.Price => "Цена изменена.",
                            GameCommands.Rule => "Правило сохранено.", GameCommands.ResetForecast => "Прогноз сброшен.",
                            GameCommands.Withdraw => "Деньги переведены владельцу.", GameCommands.Redeposit => "Вклад принят.",
                            GameCommands.Transfer => "Перевод проведён.", GameCommands.Upgrade => "Магазин открыт.",
                            GameCommands.OpenBranch => "Вторая точка открыта.", GameCommands.OutsideWork => "Подработка начата.",
                            GameCommands.Resume => "Торговля возобновлена.", _ => "Действие выполнено."
                        };
                        break;
                }
            }
            catch (GameRuleException e)
            {
                var error = new ApiFailure(422, e.Code, e.Message, e.MaximumQuantity);
                await RecordFailureAsync(record, error, ct);
                throw error;
            }
            catch (ApiFailure e)
            {
                await RecordFailureAsync(record, e, ct);
                throw;
            }
            next.Clock.Revision++;
            next.Clock.CommandVersion++;
            var result = new CommandReceiptDto(cmd.CommandId, next.Clock.Revision, next.Clock.CommandVersion, message, related);
            record.Status = 200;
            record.Response = Write(result);
            await CommitAsync(next, record, ct);
            return result;
        }, ct);

    private async Task RecordFailureAsync(ReceiptRow record, ApiFailure error, CancellationToken ct)
    {
        record.Status = error.Status;
        record.Response = Write(error.Error);
        await CommitAsync(WorkingCopy(), record, ct);
    }

    private static void Validate(GameCommandDto cmd)
    {
        if (cmd.StoreId is not ("home" or "station")) throw Bad("store", "Точка не найдена.");
        var ordinary = cmd.Speed == 0 && cmd.Price == 0 && cmd.Quantity == 0;
        var valid = cmd.Kind switch
        {
            GameCommands.Order => !string.IsNullOrWhiteSpace(cmd.ProductId) && cmd.Speed == 0 && cmd.Price == 0,
            GameCommands.Price => !string.IsNullOrWhiteSpace(cmd.ProductId) && cmd.Speed == 0 && cmd.Quantity == 0,
            GameCommands.Speed => (cmd.Speed is 0 or 1 or 2 or 4) && cmd.ProductId is null && cmd.Price == 0 && cmd.Quantity == 0,
            GameCommands.Rule or GameCommands.ResetForecast => ordinary && !string.IsNullOrWhiteSpace(cmd.ProductId),
            GameCommands.Transfer => ordinary && cmd.TargetStoreId is not null,
            GameCommands.AcknowledgeReturn or GameCommands.Withdraw or GameCommands.Redeposit or GameCommands.Upgrade
                or GameCommands.OpenBranch or GameCommands.OutsideWork or GameCommands.Resume => ordinary && cmd.ProductId is null,
            _ => false
        };
        if (!valid) throw Bad("parameters", "Неизвестная команда или неподходящие параметры.");
    }

    private static ApiFailure Bad(string code, string message) => new(400, code, message);
    private static ApiFailure Conflict(string code, string message) => new(409, code, message);

    public void Dispose()
    {
        instanceLock?.Dispose();
        writer.Dispose();
    }
}

using Lavka.Contracts;

namespace Lavka.Client.Services;

public sealed class AdministrativeOutbox
{
    private readonly GameApiClient _api;
    private Func<Task<Receipt>>? _request;
    private bool _changesWorld;

    public AdministrativeOutbox(GameApiClient api) => _api = api;

    internal bool HasPending => _request is not null;
    internal bool BlocksWorldActions => HasPending && _changesWorld;
    internal bool IsSending { get; private set; }
    internal string? Message { get; private set; }
    internal bool Failed { get; private set; }
    internal Receipt? LastReceipt { get; private set; }
    internal event Action? Changed;

    internal sealed record Receipt(string Message, ScenarioDto? Scenario = null,
        bool OpenScenario = false, WorldChangeReceiptDto? World = null);

    internal Task<Receipt?> BackupAsync(BackupRequestDto request) => SubmitAsync(async () =>
    {
        await _api.CreateBackupAsync(request, CancellationToken.None);
        return new("Резервная копия создана.");
    });

    internal Task<Receipt?> NewGameAsync(NewGameDto request) => SubmitAsync(async () =>
    {
        var result = await _api.NewGameAsync(request, CancellationToken.None);
        return new(result.Message, World: result);
    }, changesWorld: true);

    internal Task<Receipt?> RestoreAsync(Guid id, RestoreBackupDto request) => SubmitAsync(async () =>
    {
        var result = await _api.RestoreAsync(id, request, CancellationToken.None);
        return new(result.Message, World: result);
    }, changesWorld: true);

    internal Task<Receipt?> StartScenarioAsync(ScenarioStartDto request) => SubmitAsync(async () =>
    {
        var scenario = await _api.StartScenarioAsync(request, CancellationToken.None);
        return new("Учебная копия создана.", scenario, OpenScenario: true);
    });

    internal Task<Receipt?> ControlScenarioAsync(Guid id, ScenarioControlDto request) => SubmitAsync(async () =>
    {
        var scenario = await _api.ControlScenarioAsync(id, request, CancellationToken.None);
        return new("Состояние расчёта обновлено.", scenario);
    });

    private Task<Receipt?> SubmitAsync(Func<Task<Receipt>> request, bool changesWorld = false)
    {
        if (HasPending)
            return Task.FromResult<Receipt?>(null);
        _request = request;
        _changesWorld = changesWorld;
        return RetryAsync();
    }

    internal async Task<Receipt?> RetryAsync()
    {
        if (IsSending || _request is not Func<Task<Receipt>> request)
            return null;

        IsSending = true;
        Message = null;
        Failed = false;
        LastReceipt = null;
        Changed?.Invoke();
        try
        {
            var result = await request();
            _request = null;
            LastReceipt = result;
            Message = result.Message;
            return result;
        }
        catch (GameApiException error)
        {
            if (error.Error.Code != "catching_up")
                _request = null;
            Message = error.Message;
            Failed = true;
        }
        catch (Exception error) when (GameApiClient.IsConnectionFailure(error))
        {
            Message = "Подтверждение запроса не получено.";
            Failed = true;
        }
        finally
        {
            IsSending = false;
            Changed?.Invoke();
        }
        return null;
    }
}

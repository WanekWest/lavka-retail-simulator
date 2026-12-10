using Lavka.Client.Services;
using Lavka.Contracts;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Lavka.Client.Pages;

public partial class Shift : ComponentBase, IAsyncDisposable
{
    [Inject] private GameApiClient Api { get; set; } = default!;
    [Inject] private AdministrativeOutbox Outbox { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private IJSRuntime Javascript { get; set; } = default!;
    [Parameter] public Guid? ScenarioRouteId { get; set; }

    private readonly Guid _tabId = Guid.NewGuid();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refreshLock = new(1);
    private GameSnapshotDto? _snapshot;
    private HubConnection? _hub;
    private IDisposable? _hubSubscription;
    private DotNetObjectReference<Shift>? _presenceReference;
    private IJSObjectReference? _presenceModule;
    private Task? _poll;
    private CancellationTokenSource? _previewDelay;
    private string _view = "shift";
    private string _storeId = "home";
    private bool _moreNavigation;
    private bool _zonesOnly;
    private bool _stillScene;
    private Guid? _relatedOperation;
    private int? _reportFromDay;
    private int? _reportToDay;
    private string? _reportSearch;
    private string? _reportType;
    private int _journalGeneration;
    private CatchUpProgressDto? _progress;
    private string? _productId;
    private string _quantityText = "10";
    private string _priceText = "";
    private ProductDraftStamp? _priceDraft;
    private bool _priceEdited;
    private Guid? _worldReceiptSeen;
    private Guid? _worldRefreshPending;
    private long? _requiredCommandVersion;
    private bool _online;
    private bool _loading = true;
    private bool _previewing;
    private bool _sending;
    private bool _startingHub;
    private bool _disposed;
    private string? _connectionError;
    private string? _liveWarning;
    private string? _feedback;
    private Guid? _receiptRelation;
    private bool _feedbackIsError;
    private string? _orderError;
    private string? _priceError;
    private GameCommandDto? _pending;
    private OrderPreviewDto? _preview;
    private OperationDto? _openOperation;
    private int _previewRequest;

    private StoreDto? Store => _snapshot?.Stores.FirstOrDefault(store => store.Id == _storeId);
    private ProductDto? Product => Store?.Products.FirstOrDefault(product => product.Id == _productId && product.Unlocked);
    private bool CatchingUp => _snapshot?.CatchUp?.IsRunning == true || _progress?.IsRunning == true;
    private CatchUpProgressDto? DisplayProgress => _progress?.IsRunning == true ? _progress : _snapshot?.CatchUp;
    private bool WaitingForSnapshot => _requiredCommandVersion is long expected
        && _snapshot is not null && _snapshot.CommandVersion < expected;
    private bool CanSend => _online && !_sending && _pending is null && !Outbox.BlocksWorldActions
        && _worldRefreshPending is null && !WaitingForSnapshot && !CatchingUp;
    private ProductDraftStamp? CurrentPriceScope => _snapshot is GameSnapshotDto current && Product is ProductDto product
        ? new(current.Epoch, current.CommandVersion, _storeId, product.Id) : null;
    private bool PriceDraftStale => _priceDraft is not null && _priceDraft != CurrentPriceScope;
    private bool CanOrder => CanSend && _preview is { CanOrder: true } && !_previewing;
    private OperationDto? LatestSale => _snapshot?.RecentOperations
        .Where(operation => operation.Type == "sale" && operation.StoreId == _storeId)
        .OrderByDescending(operation => operation.Sequence)
        .FirstOrDefault();
    private long? RecentlyServedSequence => LatestSale is OperationDto sale && _snapshot is GameSnapshotDto current
        && current.GameTimeMilliseconds - sale.GameTimeMilliseconds < 5 * 60_000
        ? sale.Sequence : null;
    private long NewestOperation => _snapshot?.LastOperationSequence ?? 0;
    private IEnumerable<ActivityDto> VisibleActivity => (_snapshot?.Activity ?? [])
        .Where(item => item.StoreId == _storeId && (_view != "purchases" || item.Type is "order" or "delivery" or "stockout"))
        .OrderByDescending(item => item.Sequence).Take(7);

    protected override void OnParametersSet()
    {
        var relative = Navigation.ToBaseRelativePath(Navigation.Uri);
        if (relative.StartsWith("scenarios", StringComparison.Ordinal))
            _view = "scenarios";
        else if (_view == "scenarios")
            _view = "shift";
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed)
            return;

        Outbox.Changed += OnAdministrativeChange;
        _hub = new HubConnectionBuilder()
            .WithUrl(Navigation.ToAbsoluteUri("hubs/game"))
            .WithAutomaticReconnect()
            .AddJsonProtocol(options => options.PayloadSerializerOptions.TypeInfoResolver = GameJsonContext.Default)
            .Build();

        _hubSubscription = _hub.On<long>("StateChanged", revision =>
            InvokeAsync(() => RefreshAsync(revision)));
        _hub.Reconnected += _ => InvokeAsync(() => RefreshAsync());
        _poll = PollAsync();
        _ = ConnectHubAsync();

        await StartPresenceAsync();
        await RefreshAsync();
    }

    private void OnAdministrativeChange()
    {
        if (_disposed)
            return;
        if (Outbox.LastReceipt?.World is WorldChangeReceiptDto world && _worldReceiptSeen != world.RequestId)
        {
            _worldReceiptSeen = world.RequestId;
            _worldRefreshPending = world.RequestId;
            _ = InvokeAsync(() => RefreshAsync());
        }
        _ = InvokeAsync(StateHasChanged);
    }

    private Task RetryAdministrativeAsync() => Outbox.RetryAsync();

    private async Task StartPresenceAsync()
    {
        try
        {
            _presenceModule = await Javascript.InvokeAsync<IJSObjectReference>("import", _stop.Token, "./presence.js");
            _presenceReference = DotNetObjectReference.Create(this);
            await _presenceModule.InvokeVoidAsync("start", _stop.Token, _presenceReference, _tabId);
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (JSException) when (!_disposed)
        {
            _liveWarning = "Связь со вкладкой недоступна. Сервер может учитывать её как закрытую.";
            StateHasChanged();
        }
    }

    [JSInvokable]
    public Task OnVisibilityRestored() => InvokeAsync(() => RefreshAsync());

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                if (_hub?.State == HubConnectionState.Disconnected)
                    _ = ConnectHubAsync();

                if (_hub?.State != HubConnectionState.Connected || !_online || WaitingForSnapshot || CatchingUp
                    || _worldRefreshPending is not null)
                    await InvokeAsync(() => RefreshAsync());
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
    }

    private async Task ConnectHubAsync()
    {
        if (_hub is null || _startingHub || _disposed || _hub.State != HubConnectionState.Disconnected)
            return;

        _startingHub = true;
        try
        {
            await _hub.StartAsync(_stop.Token);
            await InvokeAsync(() => RefreshAsync());
        }
        catch (Exception error) when (GameApiClient.IsConnectionFailure(error) || error is InvalidOperationException)
        {
            // The periodic HTTP read continues while the SignalR connection is unavailable.
        }
        finally
        {
            _startingHub = false;
        }
    }

    private async Task RefreshAsync(long? announcedRevision = null)
    {
        if (_disposed)
            return;

        try
        {
            await _refreshLock.WaitAsync(_stop.Token);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return;
        }

        try
        {
            if (_disposed || (announcedRevision is long revision && _online && !CatchingUp && _snapshot?.Revision == revision))
                return;

            var worldRefresh = _worldRefreshPending;
            var next = await Api.GetGameAsync(_stop.Token);
            var epochChanged = _snapshot is not null
                && (_snapshot.Epoch != next.Epoch || _snapshot.SaveId != next.SaveId);
            if (!epochChanged && _snapshot is not null && next.Revision < _snapshot.Revision)
                return;

            if (epochChanged)
            {
                _requiredCommandVersion = null;
                _receiptRelation = null;
                if (_pending is not null)
                {
                    _pending = null;
                    _feedback = "Открыто другое сохранение. Ожидавшее подтверждения действие относится к предыдущей игре.";
                    _feedbackIsError = true;
                }
                _storeId = "home";
                _productId = null;
                ClearJournalLink();
                InvalidatePreview();
                _openOperation = null;
            }

            _snapshot = next;
            if (worldRefresh is not null && _worldRefreshPending == worldRefresh)
                _worldRefreshPending = null;
            _progress = next.CatchUp;
            if (Store is null && next.Stores.FirstOrDefault() is StoreDto firstStore)
                _storeId = firstStore.Id;
            _online = true;
            _connectionError = null;

            if (Product is null)
                SetProduct(Store?.Products.FirstOrDefault(product => product.Unlocked));
            else if (epochChanged || !_priceEdited)
                ResetPriceDraft();
        }
        catch (Exception error) when (GameApiClient.IsConnectionFailure(error) || error is GameApiException)
        {
            if (!_disposed)
            {
                _online = false;
                _connectionError = error is GameApiException apiError
                    ? apiError.Message : "Не удалось получить данные лавки. Повторяем подключение.";
                try
                {
                    _progress = await Api.GetProgressAsync(_stop.Token);
                    if (_progress.IsRunning)
                        _connectionError = null;
                }
                catch (Exception progressError) when (GameApiClient.IsConnectionFailure(progressError) || progressError is GameApiException)
                {
                    _progress = null;
                }
            }
        }
        finally
        {
            _loading = false;
            _refreshLock.Release();
            if (!_disposed)
                StateHasChanged();
        }
    }

    private void ShowView(string view)
    {
        if (_view == "scenarios")
            Navigation.NavigateTo("/");
        if (_view != view)
            InvalidatePreview();
        _view = view;
        _moreNavigation = false;
        _openOperation = null;
        if (_view == "products")
            ResetPriceDraft();
    }

    private async Task SelectStoreAsync(ChangeEventArgs args)
    {
        if (_snapshot?.Stores.FirstOrDefault(store => store.Id == args.Value?.ToString()) is not StoreDto selected)
            return;
        _storeId = selected.Id;
        _openOperation = null;
        ClearJournalLink();
        SetProduct(selected.Products.FirstOrDefault(product => product.Unlocked));
        if (_view == "purchases" && Product is not null && _online)
            await PreviewAsync();
    }

    private void ClearJournalLink()
    {
        _relatedOperation = null;
        _reportFromDay = null;
        _reportToDay = null;
        _reportSearch = null;
        _reportType = null;
        _journalGeneration++;
    }

    private void OpenJournal(Guid? relatedId = null, int? fromDay = null, int? toDay = null, string? query = null,
        string? type = null)
    {
        ClearJournalLink();
        _relatedOperation = relatedId;
        _reportFromDay = fromDay;
        _reportToDay = toDay;
        _reportSearch = query;
        _reportType = type;
        ShowView("operations");
    }

    private void OpenActivity(ActivityDto activity)
    {
        var operation = _snapshot?.RecentOperations.FirstOrDefault(entry => entry.StoreId == activity.StoreId
            && entry.Type == activity.Type && entry.ProductId == activity.ProductId
            && entry.GameTimeMilliseconds == activity.GameTimeMilliseconds);
        if (operation is not null)
        {
            _openOperation = operation;
            return;
        }
        if (activity.ProductId is string productId && activity.Type == "stockout")
        {
            ShowView("purchases");
            SetProduct(Store?.Products.FirstOrDefault(product => product.Id == productId && product.Unlocked));
            return;
        }
        var day = GameText.Day(activity.GameTimeMilliseconds);
        OpenJournal(fromDay: day, toDay: day, query: activity.ProductId, type: activity.Type);
    }

    private void SetProduct(ProductDto? product)
    {
        _productId = product?.Id;
        ResetPriceDraft();
        _orderError = null;
        InvalidatePreview();
    }

    private void ResetPriceDraft()
    {
        _priceDraft = CurrentPriceScope;
        _priceText = Product is ProductDto product ? GameText.PriceInput(product.Price) : "";
        _priceEdited = false;
        _priceError = null;
    }

    private void OnPriceEdit()
    {
        _priceEdited = true;
        _priceError = null;
    }

    private async Task SelectProductAsync(string id)
    {
        if (Store?.Products.FirstOrDefault(product => product.Id == id && product.Unlocked) is not ProductDto product)
            return;
        SetProduct(product);
        if (_view is "shift" or "purchases")
            await PreviewAsync();
    }

    private async Task ChangeQuantityAsync(ChangeEventArgs args)
    {
        _quantityText = Convert.ToString(args.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        _orderError = null;
        InvalidatePreview();
        if (TryQuantity(out _))
            await PreviewAsync(debounce: true);
    }

    private async Task SetMaximumAsync()
    {
        var maximum = _preview?.MaximumQuantity ?? Product?.MaximumOrderQuantity ?? 0;
        if (maximum < 1)
            return;
        _quantityText = maximum.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await PreviewAsync();
    }

    private void InvalidatePreview()
    {
        _previewRequest++;
        _previewDelay?.Cancel();
        _preview = null;
        _previewing = false;
    }

    private bool TryQuantity(out int quantity) =>
        int.TryParse(_quantityText, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out quantity) && quantity > 0;

    private async Task PreviewAsync(bool debounce = false)
    {
        InvalidatePreview();
        _orderError = null;

        if (Product is not ProductDto product || !TryQuantity(out var quantity))
        {
            _orderError = "Введите целое количество от 1.";
            return;
        }
        if (!_online)
        {
            _orderError = "Дождитесь подключения, чтобы проверить заказ.";
            return;
        }

        var revision = _previewRequest;
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _previewDelay = delay;
        _previewing = true;
        try
        {
            if (debounce)
                await Task.Delay(280, delay.Token);
            var result = await Api.PreviewAsync(new OrderPreviewRequestDto(product.Id, quantity, _storeId), delay.Token);
            if (_previewRequest == revision)
                _preview = result;
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested)
        {
        }
        catch (GameApiException error)
        {
            if (_previewRequest == revision)
                _orderError = error.Message;
        }
        catch (Exception error) when (GameApiClient.IsConnectionFailure(error))
        {
            if (_previewRequest == revision)
                _orderError = "Расчёт недоступен. Проверьте подключение и повторите.";
        }
        finally
        {
            if (ReferenceEquals(_previewDelay, delay))
                _previewDelay = null;
            if (_previewRequest == revision)
                _previewing = false;
        }
    }

    private async Task SubmitOrderAsync()
    {
        if (!CanOrder || _preview is not OrderPreviewDto quote || Product is not ProductDto product
            || _snapshot is not GameSnapshotDto snapshot || !TryQuantity(out var quantity)
            || quote.ProductId != product.Id || quote.RequestedQuantity != quantity)
            return;

        var storeId = _storeId;
        var check = _previewRequest + 1;
        await PreviewAsync();
        if (_previewRequest != check || _snapshot?.Epoch != snapshot.Epoch || _storeId != storeId
            || _preview is not { CanOrder: true } current || !CanSend)
            return;

        if (quote.UnitCost != current.UnitCost || quote.TotalCost != current.TotalCost
            || quote.FreeCashAfter != current.FreeCashAfter || quote.ReservedAfter != current.ReservedAfter
            || quote.FreeCapacityAfter != current.FreeCapacityAfter || quote.MaximumQuantity != current.MaximumQuantity)
        {
            _orderError = "Условия закупки изменились. Сверьте обновлённый расчёт и оформите заказ повторно.";
            return;
        }

        await SendActionAsync(new PlayerAction(GameCommands.Order, storeId, product.Id, Quantity: quantity,
            ExpectedEpoch: snapshot.Epoch));
    }

    private async Task SubmitPriceAsync()
    {
        if (!CanSend || Product is not ProductDto product)
            return;
        if (_priceDraft is not ProductDraftStamp draft || PriceDraftStale)
        {
            _priceError = "Состояние товара изменилось. Загрузите текущую цену и введите правку заново.";
            return;
        }
        if (!GameText.TryPrice(_priceText, out var kopecks))
        {
            _priceError = "Введите цену в рублях с точностью до двух знаков, например 55,50.";
            return;
        }
        _priceError = null;
        if (product.Price != kopecks)
            await SendActionAsync(new PlayerAction(GameCommands.Price, draft.StoreId, draft.ProductId, Price: kopecks,
                QuotedVersion: draft.CommandVersion, ExpectedEpoch: draft.Epoch));
    }

    private Task SetSpeedAsync(int speed) =>
        _snapshot?.Speed == speed ? Task.CompletedTask : SendActionAsync(new PlayerAction(GameCommands.Speed, Speed: speed));

    private Task AcknowledgeAsync(Guid id) =>
        _snapshot?.ReturnSummary?.Id != id ? Task.CompletedTask
            : SendActionAsync(new PlayerAction(GameCommands.AcknowledgeReturn, SummaryId: id));

    private async Task SendActionAsync(PlayerAction action)
    {
        if (!CanSend || _snapshot is not GameSnapshotDto current)
            return;
        if ((action.ExpectedEpoch is Guid epoch && epoch != current.Epoch)
            || (action.QuotedVersion is long version && version != current.CommandVersion))
        {
            _feedback = "Условия изменились. Обновите расчёт перед подтверждением.";
            _feedbackIsError = true;
            return;
        }

        _pending = new GameCommandDto(Guid.NewGuid(), action.ExpectedEpoch ?? current.Epoch,
            action.QuotedVersion ?? current.CommandVersion, action.Kind,
            action.StoreId, action.ProductId, action.Quantity, action.Speed, action.Price,
            action.Amount, action.TargetStoreId, action.Enabled, action.Threshold, action.CoveragePercent, action.SummaryId);
        await TransmitPendingAsync();
    }

    private async Task TransmitPendingAsync()
    {
        if (_sending || CatchingUp || _pending is not GameCommandDto request)
            return;

        _sending = true;
        _feedback = null;
        _receiptRelation = null;
        _feedbackIsError = false;
        try
        {
            var receipt = await Api.SendAsync(request, _stop.Token);
            if (receipt.CommandId != request.CommandId)
                throw new InvalidDataException("Сервер вернул квитанцию для другой команды.");

            _pending = null;
            if (_snapshot?.Epoch == request.Epoch)
                _requiredCommandVersion = receipt.CommandVersion;
            _feedback = receipt.Message;
            if (request.Kind is GameCommands.Order or GameCommands.Withdraw or GameCommands.Redeposit or GameCommands.Transfer
                or GameCommands.Upgrade or GameCommands.OpenBranch or GameCommands.OutsideWork)
                _receiptRelation = receipt.RelatedId;
            if (request.Kind == GameCommands.Order)
                InvalidatePreview();
            if (request.Kind == GameCommands.Price && _priceDraft is { } saved
                && saved.Epoch == request.Epoch && saved.StoreId == request.StoreId && saved.ProductId == request.ProductId)
                _priceEdited = false;
        }
        catch (GameApiException error)
        {
            if (error.Error.Code != "catching_up")
                _pending = null;
            _feedback = error.Error.MaximumQuantity is int maximum
                ? $"{error.Message} Доступно к заказу: {maximum} шт."
                : error.Message;
            _feedbackIsError = true;
            if (request.Kind == GameCommands.Order)
            {
                InvalidatePreview();
                _orderError = _feedback;
            }
            if (request.Kind == GameCommands.Price)
                _priceError = _feedback;
        }
        catch (Exception error) when (GameApiClient.IsConnectionFailure(error))
        {
            if (!_disposed)
            {
                _feedbackIsError = true;
                _feedback = "Подтверждение действия не получено. Повторите отправку той же команды.";
            }
        }
        finally
        {
            _sending = false;
            if (!_disposed)
            {
                StateHasChanged();
                await RefreshAsync();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Outbox.Changed -= OnAdministrativeChange;
        _stop.Cancel();
        _previewDelay?.Cancel();
        _hubSubscription?.Dispose();
        if (_hub is not null)
            await _hub.DisposeAsync();

        if (_presenceModule is not null)
        {
            try
            {
                await _presenceModule.InvokeVoidAsync("stop", _tabId);
                await _presenceModule.DisposeAsync();
            }
            catch (JSException)
            {
            }
        }
        _presenceReference?.Dispose();

        if (_poll is not null)
            await _poll;
        _stop.Dispose();
    }
}

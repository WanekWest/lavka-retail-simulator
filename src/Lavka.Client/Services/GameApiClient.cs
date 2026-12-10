using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lavka.Contracts;

namespace Lavka.Client.Services;

public sealed class GameApiClient(HttpClient http)
{
    private static GameJsonContext Json => GameJsonContext.Default;

    public Task<GameSnapshotDto> GetGameAsync(CancellationToken ct) =>
        ReadAsync("api/v1/game", Json.GameSnapshotDto, ct);

    public Task<CatchUpProgressDto> GetProgressAsync(CancellationToken ct) =>
        ReadAsync("api/v1/game/progress", Json.CatchUpProgressDto, ct);

    public Task<OrderPreviewDto> PreviewAsync(OrderPreviewRequestDto request, CancellationToken ct) =>
        PostAsync("api/v1/game/preview", request, Json.OrderPreviewRequestDto, Json.OrderPreviewDto, ct);

    public Task<MoneyPreviewDto> PreviewMoneyAsync(MoneyPreviewRequestDto request, CancellationToken ct) =>
        PostAsync("api/v1/game/money-preview", request, Json.MoneyPreviewRequestDto, Json.MoneyPreviewDto, ct);

    public Task<CommandReceiptDto> SendAsync(GameCommandDto command, CancellationToken ct) =>
        PostAsync("api/v1/game/commands", command, Json.GameCommandDto, Json.CommandReceiptDto, ct);

    public Task<IReadOnlyList<ProductDto>> GetProductsAsync(string storeId, string query, CancellationToken ct) =>
        ReadAsync(WithQuery("api/v1/stock", ("storeId", storeId), ("q", query)), Json.ProductList, ct);

    public Task<OperationPageDto> GetOperationsAsync(
        ReportQueryDto query, long? before, Guid? relatedId, Guid? scenario, CancellationToken ct) =>
        ReadAsync(ReportAddress(query, "operations", scenario, before, relatedId), Json.OperationPageDto, ct);

    public Task<BusinessReportDto> GetReportAsync(ReportQueryDto query, Guid? scenario, CancellationToken ct) =>
        ReadAsync(ReportAddress(query, "reports", scenario), Json.BusinessReportDto, ct);

    public Task<RuleDecisionPageDto> GetRuleDecisionsAsync(
        string storeId, string productId, long? before, long? snapshot, Guid epoch, CancellationToken ct) =>
        ReadAsync(SignalAddress("rule-decisions", storeId, productId, before, snapshot, epoch), Json.RuleDecisionPageDto, ct);

    public Task<ForecastChangePageDto> GetForecastChangesAsync(
        string storeId, string productId, long? before, long? snapshot, Guid epoch, CancellationToken ct) =>
        ReadAsync(SignalAddress("forecast-changes", storeId, productId, before, snapshot, epoch), Json.ForecastChangePageDto, ct);

    public Task<IReadOnlyList<ScenarioDto>> GetScenariosAsync(CancellationToken ct) =>
        ReadAsync("api/v1/scenarios", Json.ScenarioList, ct);

    public Task<ScenarioDto> GetScenarioAsync(Guid id, CancellationToken ct) =>
        ReadAsync($"api/v1/scenarios/{id:D}", Json.ScenarioDto, ct);

    public Task<ScenarioDto> StartScenarioAsync(ScenarioStartDto request, CancellationToken ct) =>
        PostAsync("api/v1/scenarios", request, Json.ScenarioStartDto, Json.ScenarioDto, ct);

    public Task<ScenarioDto> ControlScenarioAsync(Guid id, ScenarioControlDto request, CancellationToken ct) =>
        PostAsync($"api/v1/scenarios/{id:D}/control", request, Json.ScenarioControlDto, Json.ScenarioDto, ct);

    public Task<IReadOnlyList<SaveBackupDto>> GetBackupsAsync(CancellationToken ct) =>
        ReadAsync("api/v1/backups", Json.BackupList, ct);

    public Task<SaveBackupDto> CreateBackupAsync(BackupRequestDto request, CancellationToken ct) =>
        PostAsync("api/v1/backups", request, Json.BackupRequestDto, Json.SaveBackupDto, ct);

    public Task<WorldChangeReceiptDto> RestoreAsync(Guid id, RestoreBackupDto request, CancellationToken ct) =>
        PostAsync($"api/v1/backups/{id:D}/restore", request, Json.RestoreBackupDto, Json.WorldChangeReceiptDto, ct);

    public Task<WorldChangeReceiptDto> NewGameAsync(NewGameDto request, CancellationToken ct) =>
        PostAsync("api/v1/game/new", request, Json.NewGameDto, Json.WorldChangeReceiptDto, ct);

    private static string ReportAddress(
        ReportQueryDto query, string kind, Guid? scenario, long? before = null, Guid? relatedId = null)
    {
        var route = scenario is Guid id ? $"api/v1/scenarios/{id:D}/{kind}" : $"api/v1/{kind}";
        return WithQuery(route,
            ("storeId", query.StoreId), ("fromDay", Invariant(query.FromDay)), ("toDay", Invariant(query.ToDay)),
            ("productId", query.ProductId), ("type", query.Type), ("q", query.Q), ("snapshot", Invariant(query.Snapshot)),
            ("epoch", query.Epoch?.ToString("D")), ("viewId", query.ViewId?.ToString("D")),
            ("before", Invariant(before)), ("relatedId", relatedId?.ToString("D")));
    }

    private static string SignalAddress(string kind, string storeId, string productId, long? before, long? snapshot, Guid epoch) =>
        WithQuery($"api/v1/{kind}", ("storeId", storeId), ("productId", productId),
            ("before", Invariant(before)), ("snapshot", Invariant(snapshot)), ("epoch", epoch.ToString("D")));

    private static string? Invariant(long? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string WithQuery(string route, params (string Key, string? Value)[] values)
    {
        var parts = values.Where(item => !string.IsNullOrWhiteSpace(item.Value))
            .Select(item => $"{item.Key}={Uri.EscapeDataString(item.Value!)}").ToArray();
        return parts.Length == 0 ? route : $"{route}?{string.Join("&", parts)}";
    }

    private async Task<T> ReadAsync<T>(string address, JsonTypeInfo<T> responseType, CancellationToken ct) where T : class
    {
        using var response = await http.GetAsync(address, ct);
        return await ReadResponseAsync(response, responseType, ct);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string address, TRequest request, JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType, CancellationToken ct) where TResponse : class
    {
        using var response = await http.PostAsJsonAsync(address, request, requestType, ct);
        return await ReadResponseAsync(response, responseType, ct);
    }

    private static async Task<T> ReadResponseAsync<T>(
        HttpResponseMessage response, JsonTypeInfo<T> responseType, CancellationToken ct) where T : class
    {
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync(responseType, ct)
                ?? throw new InvalidDataException("Ответ сервера оказался пустым.");

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
            or HttpStatusCode.UnprocessableEntity)
        {
            var error = await response.Content.ReadFromJsonAsync(Json.ApiErrorDto, ct);
            if (error is not null && !string.IsNullOrWhiteSpace(error.Code))
                throw new GameApiException(error, response.StatusCode);
        }

        throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    internal static bool IsConnectionFailure(Exception error) =>
        error is HttpRequestException or OperationCanceledException or IOException or InvalidDataException
            or JsonException or System.Net.WebSockets.WebSocketException or NotSupportedException;
}

public sealed class GameApiException(ApiErrorDto error, HttpStatusCode status) : Exception(error.Message)
{
    public ApiErrorDto Error { get; } = error;
    public HttpStatusCode Status { get; } = status;
}

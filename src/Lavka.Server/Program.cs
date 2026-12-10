using System.Net;
using System.Text.Json.Serialization;
using Lavka.Contracts;
using Lavka.Domain;
using Lavka.Server;
using Lavka.Server.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var urls = (builder.Configuration["urls"] ?? "http://127.0.0.1:5080")
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (urls.Length == 0 || urls.Any(u => !Uri.TryCreate(u, UriKind.Absolute, out var uri)
    || !uri.IsLoopback || uri.Scheme is not ("http" or "https")))
    throw new InvalidOperationException("Лавка принимает подключения только на локальном адресе.");
builder.WebHost.UseUrls(urls);
builder.WebHost.UseStaticWebAssets();
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<GameFiles>();
builder.Services.AddDbContextFactory<GameDatabase>((services, options) =>
{
    var files = services.GetRequiredService<GameFiles>();
    var connection = new SqliteConnectionStringBuilder
    {
        DataSource = files.DatabasePath, ForeignKeys = true, Pooling = false
    };
    options.UseSqlite(connection.ToString());
});
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
builder.Services.AddSignalR();
builder.Services.AddSingleton<GameSession>();
builder.Services.AddHostedService<GameWorker>();
builder.Services.AddHostedService<ScenarioWorker>();

var app = builder.Build();
try
{
    await app.Services.GetRequiredService<GameSession>().InitializeAsync(CancellationToken.None);
}
catch
{
    await app.DisposeAsync();
    throw;
}

app.Use(async (context, next) =>
{
    try
    {
        // Browser-originated mutations and the hub must come from this local origin.
        var request = context.Request;
        if (request.Host.Host is { } host && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            && !(IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)))
            throw new ApiFailure(400, "host", "Откройте локальный адрес игры.");
        if ((HttpMethods.IsPost(request.Method) || request.Path.StartsWithSegments("/hubs"))
            && request.Headers.TryGetValue("Origin", out var origin) &&
            !string.Equals(origin.ToString(), $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            throw new ApiFailure(403, "origin", "Разрешены действия из окна локальной игры.");
        await next();
    }
    catch (ApiFailure error) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = error.Status;
        await context.Response.WriteAsJsonAsync(error.Error);
    }
    catch (GameRuleException error) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 422;
        await context.Response.WriteAsJsonAsync(new ApiErrorDto(error.Code, error.Message, error.MaximumQuantity));
    }
    catch (Exception storageError) when (!context.Response.HasStarted
        && (storageError is DbUpdateException or SqliteException))
    {
        app.Logger.LogError(storageError, "Ошибка хранилища в ходе запроса.");
        context.Response.StatusCode = 503;
        await context.Response.WriteAsJsonAsync(new ApiErrorDto("storage", "Сохранение временно недоступно. Повторите действие."));
    }
    catch (BadHttpRequestException) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = 400;
        await context.Response.WriteAsJsonAsync(new ApiErrorDto("input", "Проверьте формат запроса."));
    }
});
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
var api = app.MapGroup("/api/v1");
api.MapGet("/game", (GameSession game, CancellationToken ct) => game.SnapshotAsync(ct));
api.MapPost("/game/commands", (GameCommandDto command, GameSession game, CancellationToken ct) =>
    game.CommandAsync(command, ct));
api.MapPost("/game/preview", (OrderPreviewRequestDto request, GameSession game, CancellationToken ct) =>
    game.PreviewAsync(request, ct));
api.MapPost("/game/presence", async (PresenceDto presence, GameSession game, CancellationToken ct) =>
{
    await game.PresenceAsync(presence, ct);
    return Results.NoContent();
});
api.MapGet("/game/progress", (GameSession game) => game.Progress());
api.MapPost("/game/money-preview", (MoneyPreviewRequestDto req, GameSession game, CancellationToken ct) => game.MoneyAsync(req,ct));
api.MapGet("/stock", (string? storeId, string? q, GameSession game, CancellationToken ct) => game.StockAsync(storeId??"home",q,ct));
api.MapGet("/operations", ([AsParameters] JournalParameters p, GameSession game,CancellationToken ct) =>
    game.OperationsAsync(Guid.Empty,p.BuildQuery(),p.Before,p.RelatedId,ct));
api.MapGet("/reports", ([AsParameters] JournalParameters p,GameSession game,CancellationToken ct) => game.ReportAsync(Guid.Empty,p.BuildQuery(),ct));
api.MapGet("/rule-decisions",(string? storeId,string? productId,long? before,long? snapshot,Guid? epoch,GameSession game,CancellationToken ct)=>
    game.RulesAsync(storeId,productId,before,snapshot,epoch,ct));
api.MapGet("/forecast-changes",(string? storeId,string? productId,long? before,long? snapshot,Guid? epoch,GameSession game,CancellationToken ct)=>
    game.ForecastsAsync(storeId,productId,before,snapshot,epoch,ct));
api.MapGet("/scenarios",(GameSession game,CancellationToken ct)=>game.ScenarioListAsync(ct));
api.MapPost("/scenarios",(ScenarioStartDto req,GameSession game,CancellationToken ct)=>game.StartScenarioAsync(req,ct));
api.MapGet("/scenarios/{id:guid}",(Guid id,GameSession game,CancellationToken ct)=>game.ScenarioAsync(id,ct));
api.MapPost("/scenarios/{id:guid}/control",(Guid id,ScenarioControlDto req,GameSession game,CancellationToken ct)=>
    game.ControlScenarioAsync(id,req,ct));
api.MapGet("/scenarios/{id:guid}/operations",(Guid id,[AsParameters] JournalParameters p,GameSession game,CancellationToken ct)=>
    game.OperationsAsync(id,p.BuildQuery(),p.Before,p.RelatedId,ct));
api.MapGet("/scenarios/{id:guid}/reports",(Guid id,[AsParameters] JournalParameters p,GameSession game,CancellationToken ct)=>
    game.ReportAsync(id,p.BuildQuery(),ct));
api.MapGet("/backups",(GameSession game,CancellationToken ct)=>game.BackupsAsync(ct));
api.MapPost("/backups",(BackupRequestDto req,GameSession game,CancellationToken ct)=>game.BackupAsync(req,ct));
api.MapPost("/backups/{id:guid}/restore",(Guid id,RestoreBackupDto req,GameSession game,CancellationToken ct)=>game.RestoreAsync(id,req,ct));
api.MapPost("/game/new",(NewGameDto req,GameSession game,CancellationToken ct)=>game.NewAsync(req,ct));
app.MapHub<GameHub>("/hubs/game");
app.Map("/api/{**unmatched}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

await app.RunAsync();

// Entry point for WebApplicationFactory tests.
public partial class Program { }


public sealed class JournalParameters
{
    public string? StoreId { get; set; }
    public string? Type { get; set; }
    public string? ProductId { get; set; }
    public string? Q { get; set; }
    public int? Day { get; set; }
    public int? FromDay { get; set; }
    public int? ToDay { get; set; }
    public long? Snapshot { get; set; }
    public long? Before { get; set; }
    public Guid? Epoch { get; set; }
    public Guid? RelatedId { get; set; }
    public Guid? ViewId { get; set; }
    public ReportQueryDto BuildQuery() => new(StoreId, FromDay??Day, ToDay??Day,Snapshot,Epoch,ProductId,Type,Q,ViewId);
}

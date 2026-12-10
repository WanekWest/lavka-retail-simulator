using Microsoft.AspNetCore.SignalR;

namespace Lavka.Server;

public sealed class GameHub : Hub { }

public sealed class GameWorker(GameSession game, IHubContext<GameHub> hub, ILogger<GameWorker> logger)
    : BackgroundService
{
    private readonly object stopGate = new();
    private Task? stopTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long published = -1;
        // Wait after each publication so delayed processing cannot emit two back-to-back signals.
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            try
            {
                await game.TickAsync(stoppingToken);
                var committed = game.Revision;
                if (committed == published) continue;
                await hub.Clients.All.SendAsync("StateChanged", committed, stoppingToken);
                published = committed;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Не удалось обновить игру. Будет повторена последняя подтверждённая отметка.");
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        // A caller stopping the host can also wake RunAsync's shutdown path.
        // Both paths must wait for the same save before disposing the session.
        lock (stopGate)
        {
            return stopTask ??= StopAndSaveAsync(cancellationToken);
        }
    }

    private async Task StopAndSaveAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await game.ShutdownAsync(cancellationToken);
    }
}

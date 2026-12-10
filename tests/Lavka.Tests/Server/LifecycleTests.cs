using Lavka.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lavka.Tests.Server;

public sealed partial class LocalGameTests
{
    [Fact]
    public async Task RepeatedHostShutdownPersistsAbsenceAndDoesNotUseDisposedSession()
    {
        using var folder = new SaveFolder();
        var clock = new ControlledClock();
        await using var host = new GameHost(folder.Path, clock);
        using var client = host.CreateClient();
        var worker = host.Services.GetServices<IHostedService>().OfType<GameWorker>().Single();
        await Visible(client, Tab, true);
        Assert.Equal(1L, SqlCount(folder.Path, "SELECT COUNT(*) FROM Saves, json_each(Clock, '$.leases')"));

        clock.Advance(TimeSpan.FromSeconds(3));
        var stoppedAt = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await host.DisposeAsync();
        await worker.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0L, SqlCount(folder.Path, "SELECT COUNT(*) FROM Saves, json_each(Clock, '$.leases')"));
        Assert.Equal(stoppedAt, SqlCount(folder.Path, "SELECT json_extract(Clock, '$.away.startedUtcMs') FROM Saves"));
        using var instanceLock = File.Open(System.IO.Path.Combine(folder.Path, "instance.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}

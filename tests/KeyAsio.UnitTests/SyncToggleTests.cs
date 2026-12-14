using KeyAsio.Configuration;
using KeyAsio.Sync;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.Sources.Lazer;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace KeyAsio.UnitTests;

public class SyncToggleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangesDuringStopHonorLastRequest(bool enable)
    {
        var settings = new AppSettings();
        var session = new SyncSessionContext(settings);
        var source = new Mock<IGameSyncSource>();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = false;
        source.Setup(x => x.Start()).Callback(() => running = true);
        source.Setup(x => x.StopAsync()).Returns(async () =>
        {
            await stop.Task;
            running = false;
        });
        var coordinator = new GameSyncSourceCoordinator(session, [source.Object],
            NullLogger<GameSyncSourceCoordinator>.Instance);
        using var lazer = new LazerMemoryScan(NullLogger<LazerMemoryScan>.Instance);
        var bridge = new MemorySyncBridge(coordinator,
            new StableMemoryGameSyncSource(new MemoryScan(NullLogger<MemoryScan>.Instance)),
            new LazerMemoryGameSyncSource(lazer), session, settings, NullLogger<MemorySyncBridge>.Instance);

        bridge.Start();
        settings.Sync.EnableSync = false;
        settings.Sync.EnableSync = true;
        settings.Sync.EnableSync = enable;
        stop.SetResult();
        await bridge.PendingTransition.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal(enable, running);
        source.Verify(x => x.Start(), Times.Exactly(enable ? 2 : 1));
        source.Verify(x => x.StopAsync(), Times.Once);
    }
}

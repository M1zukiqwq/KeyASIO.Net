using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Application.Services;
using KeyAsio.Sync.Abstractions;
using Microsoft.Extensions.Logging;
using Moq;
using NAudio.Wave;

namespace KeyAsio.UnitTests;

public sealed class AudioDeviceOperationCoordinatorTests
{
    [Fact]
    public async Task ApplyAsync_StartsBeforeCommittingSettings()
    {
        var previous = Device("previous");
        var requested = Device("requested");
        var settings = Settings(previous, 44100);
        var engine = new PlaybackEngineHarness(previous, 44100);
        var persistence = new Mock<IAppSettingsPersistence>();
        var audioCache = new Mock<IGameplayAudioCache>();
        var events = engine.Events;
        persistence.Setup(x => x.Save()).Callback(() => events.Add("save"));
        audioCache.Setup(x => x.ClearCaches()).Callback(() => events.Add("clear"));

        using var coordinator = CreateCoordinator(settings, persistence, engine, audioCache);
        var result = await coordinator.ApplyAsync(requested, 96000, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(requested, settings.Audio.PlaybackDevice);
        Assert.Equal(96000, settings.Audio.SampleRate);
        Assert.Equal(["stop:previous", "start:requested", "save", "clear"], events);
        Assert.Equal(requested, result.ActiveDevice);
    }

    [Fact]
    public async Task ApplyAsync_WhenStartFails_RestoresDeviceAndSettings()
    {
        var previous = Device("previous");
        var requested = Device("requested");
        var settings = Settings(previous, 44100);
        var engine = new PlaybackEngineHarness(previous, 44100)
        {
            StartFailure = device => device == requested ? new InvalidOperationException("cannot start") : null
        };
        var persistence = new Mock<IAppSettingsPersistence>();
        var audioCache = new Mock<IGameplayAudioCache>();

        using var coordinator = CreateCoordinator(settings, persistence, engine, audioCache);
        var result = await coordinator.ApplyAsync(requested, 96000, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.True(result.WasRolledBack);
        Assert.Equal(previous, settings.Audio.PlaybackDevice);
        Assert.Equal(44100, settings.Audio.SampleRate);
        Assert.Equal(previous, result.ActiveDevice);
        Assert.Equal(["stop:previous", "start:requested", "start:previous"], engine.Events);
        persistence.Verify(x => x.Save(), Times.Never);
        audioCache.Verify(x => x.ClearCaches(), Times.Once);
    }

    [Fact]
    public async Task ApplyAsync_WhenCommitFails_RestoresPersistedAndRuntimeState()
    {
        var previous = Device("previous");
        var requested = Device("requested");
        var settings = Settings(previous, 48000);
        var engine = new PlaybackEngineHarness(previous, 48000);
        var persistence = new Mock<IAppSettingsPersistence>();
        var saveAttempt = 0;
        persistence.Setup(x => x.Save()).Callback(() =>
        {
            if (Interlocked.Increment(ref saveAttempt) == 1)
            {
                throw new IOException("write failed");
            }
        });
        var audioCache = new Mock<IGameplayAudioCache>();

        using var coordinator = CreateCoordinator(settings, persistence, engine, audioCache);
        var result = await coordinator.ApplyAsync(requested, 96000, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.True(result.WasRolledBack);
        Assert.Equal(previous, settings.Audio.PlaybackDevice);
        Assert.Equal(48000, settings.Audio.SampleRate);
        Assert.Equal(previous, result.ActiveDevice);
        persistence.Verify(x => x.Save(), Times.Exactly(2));
    }

    [Fact]
    public async Task ApplyAsync_WhenStoppingFailsTransiently_RetriesThenApplies()
    {
        var previous = Device("previous");
        var requested = Device("requested");
        var settings = Settings(previous, 44100);
        var engine = new PlaybackEngineHarness(previous, 44100)
        {
            StopFailuresRemaining = 2
        };
        var persistence = new Mock<IAppSettingsPersistence>();
        var audioCache = new Mock<IGameplayAudioCache>();

        using var coordinator = CreateCoordinator(settings, persistence, engine, audioCache);
        var result = await coordinator.ApplyAsync(requested, 48000, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(requested, result.ActiveDevice);
        Assert.Equal(
            ["stop:previous", "stop:previous", "stop:previous", "start:requested"],
            engine.Events);
        persistence.Verify(x => x.Save(), Times.Once);
        audioCache.Verify(x => x.ClearCaches(), Times.Once);
    }

    [Fact]
    public async Task MissingDeviceIsNotAClearRequest()
    {
        var a = Device("A");
        var settings = Settings(a, 48000);
        var engine = new PlaybackEngineHarness(a, 48000);
        using var coordinator = CreateCoordinator(settings, new(), engine, new());
        var result = await coordinator.ApplyAsync(null, 48000, TestContext.Current.CancellationToken);
        Assert.False(result.IsSuccess);
        Assert.Equal(a, settings.Audio.PlaybackDevice);
        Assert.Empty(engine.Events);
    }

    [Fact]
    public async Task ReloadWaitingForAnApplyReadsTheNewConfiguration()
    {
        var a = Device("A");
        var b = Device("B");
        var settings = Settings(a, 48000);
        var engine = new PlaybackEngineHarness(a, 48000) { StopFailuresRemaining = 1 };
        using var coordinator = CreateCoordinator(settings, new(), engine, new());
        var apply = coordinator.ApplyAsync(b, 96000, TestContext.Current.CancellationToken);
        var reload = coordinator.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.True((await apply).IsSuccess);
        Assert.Equal(b, (await reload).ActiveDevice);
        Assert.Equal(96000, engine.Engine.Object.SourceWaveFormat.SampleRate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewCancelRestoresActualOutputAndLeavesSettingsAlone(bool originallyPlaying)
    {
        var a = Device("A");
        var b = Device("B");
        var settings = Settings(a, 48000);
        var engine = new PlaybackEngineHarness(originallyPlaying ? a : null, 48000);
        var persistence = new Mock<IAppSettingsPersistence>();
        using var coordinator = CreateCoordinator(settings, persistence, engine, new());
        var id = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await coordinator.PreviewAsync(id, b, 96000, ct)).IsSuccess);
        Assert.Equal(a, settings.Audio.PlaybackDevice);
        Assert.False((await coordinator.ClearAsync(ct)).IsSuccess);
        Assert.False((await coordinator.CommitPreviewAsync(Guid.NewGuid(), (_, _) => Assert.Fail(), ct)).IsSuccess);
        Assert.Equal(originallyPlaying ? a : null, (await coordinator.CancelPreviewAsync(id, ct)).ActiveDevice);
        Assert.False(coordinator.IsPreviewActive);
        persistence.Verify(p => p.Save(), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewCommitDoesNotRestartOrKeepFailedOutput(bool fails)
    {
        var a = Device("A");
        var b = Device("B");
        var settings = Settings(a, 48000);
        var engine = new PlaybackEngineHarness(a, 48000);
        using var coordinator = CreateCoordinator(settings, new(), engine, new());
        var id = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await coordinator.PreviewAsync(id, b, 96000, ct);
        var result = await coordinator.CommitPreviewAsync(id, (d, rate) =>
        {
            if (fails) throw new IOException("locked");
            settings.Audio.PlaybackDevice = d;
            settings.Audio.SampleRate = rate;
        }, ct);
        Assert.Equal(!fails, result.IsSuccess);
        Assert.Equal(fails ? a : b, result.ActiveDevice);
        Assert.Equal(settings.Audio.PlaybackDevice, result.ActiveDevice);
        Assert.Single(engine.Events, e => e == "start:B");
        Assert.False(coordinator.IsPreviewActive);
    }

    private static AudioDeviceOperationCoordinator CreateCoordinator(
        AppSettings settings,
        Mock<IAppSettingsPersistence> persistence,
        PlaybackEngineHarness engine,
        Mock<IGameplayAudioCache> audioCache) =>
        new(
            settings,
            persistence.Object,
            engine.Engine.Object,
            audioCache.Object,
            Mock.Of<ILogger<AudioDeviceOperationCoordinator>>());

    private static AppSettings Settings(DeviceDescription device, int sampleRate) => new()
    {
        Audio = new AppSettingsAudio
        {
            PlaybackDevice = device,
            SampleRate = sampleRate
        }
    };

    private static DeviceDescription Device(string name) => new()
    {
        WavePlayerType = WavePlayerType.WASAPI,
        DeviceId = name,
        FriendlyName = name
    };
}

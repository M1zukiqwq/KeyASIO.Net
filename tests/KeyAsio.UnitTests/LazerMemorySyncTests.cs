using KeyAsio.Application.Plugins;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.AudioProviders;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.Sources.Lazer;
using KeyAsio.Sync.States;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NAudio.Wave;

namespace KeyAsio.UnitTests;

public sealed class LazerMemorySyncTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;
    private readonly AudioCacheManager _cache = new(NullLogger<AudioCacheManager>.Instance);

    public void Dispose()
    {
        _cache.ClearAll();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void SyncSessionContext_CustomPlaybackRate_OverridesLegacyModsAndClamps()
    {
        var context = new SyncSessionContext(new AppSettings());

        context.PlayMods = Mods.DoubleTime;
        Assert.Equal(1.5, context.PlaybackRate, precision: 4);
        Assert.False(context.AdjustPitch);

        // Custom osu!lazer DT speed (e.g. 1.28x with AdjustPitch enabled)
        context.SetPlaybackRate(1.28, explicitAdjustPitch: true);
        Assert.Equal(1.28, context.PlaybackRate, precision: 4);
        Assert.True(context.AdjustPitch);

        // Changing PlayMods while explicit rate is active does not overwrite explicit custom rate
        context.PlayMods = Mods.DoubleTime | Mods.Hidden;
        Assert.Equal(1.28, context.PlaybackRate, precision: 4);
        Assert.True(context.AdjustPitch);

        // Extreme values clamp safely into [0.25, 4.0]
        context.SetPlaybackRate(10.0, explicitAdjustPitch: false);
        Assert.Equal(4.0, context.PlaybackRate, precision: 4);
        context.SetPlaybackRate(0.1, explicitAdjustPitch: false);
        Assert.Equal(0.25, context.PlaybackRate, precision: 4);

        // Clearing explicit rate falls back to osu!stable Mods derivation
        context.PlayMods = Mods.HalfTime;
        context.SetPlaybackRate(null, null);
        Assert.Equal(0.75, context.PlaybackRate, precision: 4);
        Assert.False(context.AdjustPitch);

        context.PlayMods = Mods.Nightcore | Mods.DoubleTime;
        Assert.Equal(1.5, context.PlaybackRate, precision: 4);
        Assert.True(context.AdjustPitch);
    }

    [Fact]
    public void SyncSessionContext_ExplicitAudioPaused_FreezesExtrapolationImmediately()
    {
        var context = new SyncSessionContext(new AppSettings())
        {
            ClientType = GameClientType.Lazer,
            OsuStatus = OsuMemoryStatus.Playing,
            BaseMemoryTime = 5000,
            ExplicitAudioPaused = true
        };
        context.SetPlaybackRate(1.85, false);

        Assert.True(context.IsAudioPaused);
        var t1 = context.PlayTime;
        Thread.Sleep(25);
        var t2 = context.PlayTime;

        Assert.Equal(5000, t1);
        Assert.Equal(5000, t2);

        context.ExplicitAudioPaused = false;
        Assert.False(context.IsAudioPaused);
        // Immediately after unpausing, anchor was reset so time does not jump across the pause gap
        Assert.InRange(context.PlayTime, 5000, 5040);
    }

    [Fact]
    public void Coordinator_PropagatesCustomPlaybackRateAdjustPitchAndExplicitPauseToPluginContext()
    {
        var context = new SyncSessionContext(new AppSettings());
        var source = new FakeLazerSyncSource(new GameSyncSnapshot
        {
            ClientType = GameClientType.Lazer,
            Status = OsuMemoryStatus.Playing,
            PlayMods = Mods.DoubleTime,
            PlaybackRate = 1.72,
            AdjustPitch = true,
            ExplicitAudioPaused = true,
            PlayTime = 12345
        });

        var coordinator = new GameSyncSourceCoordinator(
            context,
            [source],
            NullLogger<GameSyncSourceCoordinator>.Instance);
        ISyncContext pluginContext = new PluginSyncContextAdapter(context);

        coordinator.Start();

        Assert.Equal(1.72, context.PlaybackRate, precision: 4);
        Assert.Equal(1.72, pluginContext.PlaybackRate, precision: 4);
        Assert.True(context.AdjustPitch);
        Assert.True(pluginContext.AdjustPitch);
        Assert.True(context.IsAudioPaused);
        Assert.True(pluginContext.IsAudioPaused);

        source.Publish(new GameSyncSnapshot
        {
            ClientType = GameClientType.Lazer,
            Status = OsuMemoryStatus.Playing,
            PlayMods = Mods.DoubleTime,
            PlaybackRate = 1.35,
            AdjustPitch = false,
            ExplicitAudioPaused = false,
            PlayTime = 12400
        });

        Assert.Equal(1.35, pluginContext.PlaybackRate, precision: 4);
        Assert.False(pluginContext.AdjustPitch);
        Assert.False(pluginContext.IsAudioPaused);
    }

    [Fact]
    public void LazerLiveState_FirstFrameNotRunning_FallsBackToModSpeedChange()
    {
        var state = new LazerLiveState
        {
            ScreenKind = LazerScreenKind.Playing,
            IsClockRunning = false,
            IsGameplayPaused = false,
            ModSpeedChange = 1.28,
            LiveClockRate = 1.0
        };

        // First ~15ms frame entering SoloPlayer before clock starts: should report 1.28x, not transient 1.00x
        Assert.Equal(1.28, state.EffectivePlaybackRate, precision: 4);
        Assert.True(state.IsExplicitAudioPaused);

        // Once clock starts running at 1.28x:
        state.IsClockRunning = true;
        state.LiveClockRate = 1.28;
        Assert.Equal(1.28, state.EffectivePlaybackRate, precision: 4);
        Assert.False(state.IsExplicitAudioPaused);

        // Paused mid-song with TimeRamp active at 1.42x: preserves LiveClockRate instead of dropping to 1.28x
        state.IsClockRunning = false;
        state.IsGameplayPaused = true;
        state.LiveClockRate = 1.42;
        Assert.Equal(1.42, state.EffectivePlaybackRate, precision: 4);
        Assert.True(state.IsExplicitAudioPaused);

        // Outside Playing (SongSelect), uses selected mod speed and is not gameplay-paused
        state.ScreenKind = LazerScreenKind.SongSelect;
        state.IsGameplayPaused = false;
        state.LiveClockRate = 1.0;
        Assert.Equal(1.28, state.EffectivePlaybackRate, precision: 4);
        Assert.False(state.IsExplicitAudioPaused);
    }

    [Fact]
    public async Task StandardHitsoundSequencer_ScalesKeyThresholdAtHighCustomDtRate()
    {
        var settings = new AppSettings();
        var waveFormat = new WaveFormat(44100, 16, 2);
        var mixer = new QueueMixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var engine = new Mock<IPlaybackEngine>();
        engine.SetupGet(x => x.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(x => x.SourceWaveFormat).Returns(waveFormat);
        engine.SetupGet(x => x.EngineWaveFormat).Returns(mixer.WaveFormat);
        engine.SetupGet(x => x.EffectMixer).Returns(mixer);

        using (var writer = new WaveFileWriter(Path.Combine(_folder, "normal-hitnormal.wav"), waveFormat))
        {
            writer.WriteSamples(new short[] { 1000, 1000, 1000, 1000 }, 0, 4);
        }

        var runtime = Mock.Of<IPlaybackRuntimeState>(x => x.SelectedSkinFolder == _folder);
        var skinResources = new Mock<ISkinResourceProvider>();
        var context = new SyncSessionContext(settings)
        {
            ClientType = GameClientType.Lazer,
            IsStarted = true
        };
        var audio = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance, context, settings,
            engine.Object, _cache, runtime, skinResources.Object);
        audio.SetContext(_folder, null);
        var sfx = new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, settings);
        var loader = new BeatmapHitsoundLoader(NullLogger<BeatmapHitsoundLoader>.Instance, settings, audio);
        var session = new GameplaySessionManager(NullLogger<GameplaySessionManager>.Instance, audio, engine.Object,
            context, loader, sfx);
        var sequencer = new StandardHitsoundSequencer(NullLogger<StandardHitsoundSequencer>.Instance, settings,
            context, engine.Object, audio, session)
        {
            KeyThresholdMilliseconds = 100
        };
        session.InitializeProviders(sequencer, sequencer, sequencer, sequencer);

        var note = (SampleEvent)PlaybackEvent.Create(
            Guid.NewGuid(), 1000, 1f, 0f, "normal-hitnormal.wav", ResourceOwner.Beatmap, SampleLayer.Primary);
        var farNote = (SampleEvent)PlaybackEvent.Create(
            Guid.NewGuid(), 20000, 1f, 0f, "normal-hitnormal.wav", ResourceOwner.Beatmap, SampleLayer.Primary);
        loader.InitializeNodeLists(sequencer, [note, farNote]);

        // Verify 2.0x custom DT precache window reaches 20,000ms (26,000ms beatmap-time window vs 13,000ms at 1.0x)
        loader.ResetNodes(sequencer, 0, playbackRate: 2.0);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!audio.TryGetAudioByNode(note, out _) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(audio.TryGetAudioByNode(note, out _));

        var buffer = new List<PlaybackInfo>();

        // At 1.0x: pressing 150ms early (850ms for 1000ms note) is outside 100ms threshold -> no hit
        context.SetPlaybackRate(1.0, false);
        context.BaseMemoryTime = 850;
        sequencer.SeekTo(0);
        sequencer.ProcessInteraction(buffer, 0, 2);
        Assert.Empty(buffer);

        // At 2.0x custom DT: 150ms beatmap time is only 75ms real time (inside 200ms scaled threshold) -> hits!
        context.SetPlaybackRate(2.0, false);
        context.BaseMemoryTime = 850;
        sequencer.SeekTo(0);
        sequencer.ProcessInteraction(buffer, 0, 2);
        Assert.Single(buffer);
        Assert.Equal(note, buffer[0].PlaybackEvent);

        // At 0.5x custom HT: floor stays at 1.0x (100ms beatmap threshold), so 920ms (80ms early) still hits!
        buffer.Clear();
        context.SetPlaybackRate(0.5, false);
        context.BaseMemoryTime = 920;
        sequencer.SeekTo(0);
        sequencer.ProcessInteraction(buffer, 0, 2);
        Assert.Single(buffer);
    }

    [Fact]
    public void PlayingState_LazerMemoryClock_IgnoresInterpolatedJitterAndHandlesRealRewind()
    {
        var settings = new AppSettings();
        var waveFormat = new WaveFormat(44100, 16, 2);
        var mixer = new QueueMixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        var engine = new Mock<IPlaybackEngine>();
        engine.SetupGet(x => x.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(x => x.SourceWaveFormat).Returns(waveFormat);
        engine.SetupGet(x => x.EngineWaveFormat).Returns(mixer.WaveFormat);
        engine.SetupGet(x => x.EffectMixer).Returns(mixer);

        var runtime = Mock.Of<IPlaybackRuntimeState>(x => x.SelectedSkinFolder == _folder);
        var skinResources = new Mock<ISkinResourceProvider>();
        var context = new SyncSessionContext(settings)
        {
            ClientType = GameClientType.Lazer,
            IsStarted = true,
            BaseMemoryTime = 1000
        };
        var audio = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance, context, settings,
            engine.Object, _cache, runtime, skinResources.Object);
        var sfx = new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, settings);
        var loader = new BeatmapHitsoundLoader(NullLogger<BeatmapHitsoundLoader>.Instance, settings, audio);
        var session = new GameplaySessionManager(NullLogger<GameplaySessionManager>.Instance, audio, engine.Object,
            context, loader, sfx);

        var seekTargets = new List<int>();
        var mockSequencer = new Mock<IHitsoundSequencer>();
        mockSequencer.Setup(x => x.SeekTo(It.IsAny<int>())).Callback<int>(t => seekTargets.Add(t));
        session.InitializeProviders(mockSequencer.Object, mockSequencer.Object, mockSequencer.Object, mockSequencer.Object);

        var playingState = new PlayingState(NullLogger<PlayingState>.Instance, settings, engine.Object,
            loader, sfx, runtime, session, audio);

        // Tick 1: memory advances to 1000ms
        playingState.OnTick(context, prevMs: 990, currMs: 1000, isAudioPaused: false);
        Assert.Empty(seekTargets);

        // Tick 2: interpolated currMs slightly corrected backward (1020 -> 1005), while BaseMemoryTime progressed (1005 >= 1000)
        // Must NOT trigger a false retry/SeekTo!
        context.BaseMemoryTime = 1005;
        playingState.OnTick(context, prevMs: 1020, currMs: 1005, isAudioPaused: false);
        Assert.Empty(seekTargets);

        // Tick 3: genuine rewind / Quick Retry (BaseMemoryTime drops 1005 -> -1000)
        context.BaseMemoryTime = -1000;
        playingState.OnTick(context, prevMs: 1005, currMs: -1000, isAudioPaused: false);
        Assert.Single(seekTargets);
        Assert.Equal(-1000, seekTargets[0]);
    }

    private sealed class FakeLazerSyncSource : IGameSyncSource
    {
        public FakeLazerSyncSource(GameSyncSnapshot initialSnapshot)
        {
            CurrentSnapshot = initialSnapshot;
        }

        public string Name => "fake-lazer";
        public GameClientType ClientType => GameClientType.Lazer;
        public int Priority => 100;
        public bool IsAvailable { get; private set; }
        public GameSyncSnapshot CurrentSnapshot { get; private set; }

        public event Action<IGameSyncSource, bool>? AvailabilityChanged;
        public event Action<IGameSyncSource, GameSyncSnapshot>? SnapshotReceived;

        public void Start()
        {
            IsAvailable = true;
            AvailabilityChanged?.Invoke(this, true);
        }

        public Task StopAsync()
        {
            IsAvailable = false;
            AvailabilityChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }

        public void Publish(GameSyncSnapshot snapshot)
        {
            CurrentSnapshot = snapshot;
            SnapshotReceived?.Invoke(this, snapshot);
        }
    }
}

using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.AudioProviders;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.States;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NAudio.Wave;

namespace KeyAsio.UnitTests;

public sealed class StandardHitsoundTests : IAsyncDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;
    private readonly AppSettings _settings = new();
    private readonly AudioCacheManager _cache = new(NullLogger<AudioCacheManager>.Instance);
    private readonly WaveFormat _format = new(44100, 16, 2);
    private readonly QueueMixingSampleProvider _mixer = new(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
    private readonly Mock<ISkinResourceProvider> _skinResources = new();
    private readonly Mock<ILogger<BeatmapHitsoundLoader>> _loaderLogger = new();
    private readonly SyncSessionContext _context;
    private readonly GameplayAudioService _audio;
    private readonly BeatmapHitsoundLoader _loader;
    private readonly GameplaySessionManager _session;
    private readonly StandardHitsoundSequencer _sequencer;
    private readonly PlayingState _playing;
    private readonly SfxPlaybackService _sfx;
    private readonly List<PlaybackInfo> _buffer = [];

    public StandardHitsoundTests()
    {
        var engine = new Mock<IPlaybackEngine>();
        engine.SetupGet(x => x.CurrentDevice).Returns(Mock.Of<IWavePlayer>());
        engine.SetupGet(x => x.SourceWaveFormat).Returns(_format);
        engine.SetupGet(x => x.EngineWaveFormat).Returns(_mixer.WaveFormat);
        engine.SetupGet(x => x.EffectMixer).Returns(_mixer);
        var runtime = Mock.Of<IPlaybackRuntimeState>(x => x.SelectedSkinFolder == _folder);
        // Keep the clock at the supplied memory time, without wall-clock interpolation.
        _context = new SyncSessionContext(_settings);
        _audio = new GameplayAudioService(NullLogger<GameplayAudioService>.Instance, _context, _settings,
            engine.Object, _cache, runtime, _skinResources.Object);
        _audio.SetContext(_folder, null);
        _sfx = new SfxPlaybackService(NullLogger<SfxPlaybackService>.Instance, engine.Object, _settings);
        _loader = new BeatmapHitsoundLoader(_loaderLogger.Object, _settings, _audio);
        _session = new GameplaySessionManager(NullLogger<GameplaySessionManager>.Instance, _audio, engine.Object,
            _context, _loader, _sfx);
        _sequencer = new StandardHitsoundSequencer(NullLogger<StandardHitsoundSequencer>.Instance, _settings,
            _context, engine.Object, _audio, _session);
        _session.InitializeProviders(_sequencer, _sequencer, _sequencer, _sequencer);
        _playing = new PlayingState(NullLogger<PlayingState>.Instance, _settings, engine.Object, _loader, _sfx,
            runtime, _session, _audio);
        foreach (var file in new[] { "normal-hitnormal.wav", "normal-hitclap.wav", "normal-hitnormal2.wav" })
        {
            using var writer = new WaveFileWriter(Path.Combine(_folder, file), _format);
            writer.WriteSamples(new short[] { 1000, 1000, 1000, 1000 }, 0, 4);
        }
    }

    [Theory]
    [InlineData(-500, 1000)]
    [InlineData(61000, 60950)]
    public async Task StartWithoutRewind_FirstPressPlaysAllLayersOnce(int start, int note)
    {
        _context.BaseMemoryTime = start;
        _context.Beatmap = WriteBeatmap("map.osu", $"256,192,{note},1,8,0:0:0:0:");
        await _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        Assert.True(_context.IsStarted);
        Assert.Equal(2, _loader.KeyList.Count);
        await WaitUntilAsync(() => _loader.KeyList.All(node => _audio.TryGetAudioByNode(node, out _)));

        _context.BaseMemoryTime = Math.Max(start, note);
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _sequencer.ProcessInteraction(_buffer, 1, 2);
        Assert.Equal(_loader.KeyList, _buffer.Select(x => x.PlaybackEvent));
        foreach (var info in _buffer) _sfx.DispatchPlayback(info);
        var samples = new float[8];
        Assert.True(_mixer.Read(samples, 0, samples.Length) > 0);
        Assert.Contains(samples, value => value != 0);
    }

    [Fact]
    public async Task LateBeatmap_ReplacesPreviousDifficultyDuringPlay()
    {
        _context.OsuStatus = OsuMemoryStatus.Playing;
        _context.Beatmap = WriteBeatmap("old.osu", "256,192,5000,1,0,0:0:0:0:");
        var first = _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        _context.Beatmap = WriteBeatmap("new.osu", "256,192,2000,1,0,0:0:0:0:");
        _playing.OnBeatmapChanged(_context, _context.Beatmap);
        await first;
        await WaitUntilAsync(() => _context.IsStarted && _loader.KeyList.Count == 1 && _loader.KeyList[0].Offset == 2000);
    }

    [Fact]
    public async Task ExitDuringLoad_DoesNotReactivateTheOldMap()
    {
        _context.Beatmap = WriteBeatmap("old.osu", "256,192,5000,1,0,0:0:0:0:");
        var starting = _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        _playing.Exit(_context, OsuMemoryStatus.ResultsScreen);
        await starting;
        Assert.False(_context.IsStarted);
    }

    [Fact]
    public async Task MissingFile_DoesNotStartAnEmptySession()
    {
        _context.Beatmap = new BeatmapIdentifier(_folder, "missing.osu");
        await _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        Assert.False(_context.IsStarted);
    }

    [Fact]
    public async Task StableRoom_FileBecomesAvailableWithoutAPathChange()
    {
        _context.OsuStatus = OsuMemoryStatus.Playing;
        _context.Beatmap = new BeatmapIdentifier(_folder, "late.osu");
        var loading = _playing.EnterAsync(_context, OsuMemoryStatus.MultiRoom);
        await WaitForMissingFileAsync();
        WriteBeatmap("late.osu", "256,192,1000,1,0,0:0:0:0:");
        await loading;

        Assert.True(_context.IsStarted);
        Assert.Equal(1000, Assert.Single(_loader.KeyList).Offset);
    }

    [Fact]
    public async Task StableRoom_LeaveAndRejoinDuringRetry_CannotReviveThePreviousMap()
    {
        _context.OsuStatus = OsuMemoryStatus.Playing;
        _context.Beatmap = new BeatmapIdentifier(_folder, "late.osu");
        var loading = _playing.EnterAsync(_context, OsuMemoryStatus.MultiRoom);
        await WaitForMissingFileAsync();
        _context.OsuStatus = OsuMemoryStatus.MultiRoom;
        _playing.Exit(_context, OsuMemoryStatus.MultiRoom);
        WriteBeatmap("late.osu", "256,192,1000,1,0,0:0:0:0:");
        _context.Beatmap = WriteBeatmap("current.osu", "256,192,3000,1,0,0:0:0:0:");
        _context.OsuStatus = OsuMemoryStatus.Playing;
        await _playing.EnterAsync(_context, OsuMemoryStatus.MultiRoom);
        await loading;

        Assert.True(_context.IsStarted);
        Assert.Equal(3000, Assert.Single(_loader.KeyList).Offset);
    }

    private Task WaitForMissingFileAsync() => WaitUntilAsync(() =>
        _loaderLogger.Invocations.Any(call => call.Method.Name == nameof(ILogger.Log) &&
                                              call.Arguments[0] is LogLevel.Warning));

    [Fact]
    public async Task StableRoom_CountdownResetBeforeFirstActiveTick_RestoresBothQueues()
    {
        _context.OsuStatus = OsuMemoryStatus.Playing;
        _context.BaseMemoryTime = 94009;
        _context.Beatmap = WriteBeatmap("room.osu", "256,192,1000,1,0,0:0:0:0:",
            "Sample,2000,0,\"normal-hitclap.wav\",100");
        await _playing.EnterAsync(_context, OsuMemoryStatus.MultiRoom);
        Assert.True(_context.IsStarted);

        // The sync loop has already observed the countdown while the queues were loading.
        // There is no backwards edge left for the first active tick to see.
        _context.BaseMemoryTime = 0;
        _playing.OnTick(_context, 0, 0, false);
        await WaitUntilAsync(() => _loader.KeyList.All(node => _audio.TryGetAudioByNode(node, out _)) &&
                                   _loader.PlaybackList.All(node => _audio.TryGetAudioByNode(node, out _)));

        _context.BaseMemoryTime = 1000;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _context.BaseMemoryTime = 2000;
        _sequencer.ProcessAutoPlay(_buffer, true);
        Assert.Equal([1000d, 2000d], _buffer.Select(x => x.PlaybackEvent.Offset));
        foreach (var info in _buffer)
        {
            _sfx.DispatchPlayback(info);
            var samples = new float[8];
            Assert.True(_mixer.Read(samples, 0, samples.Length) > 0);
            Assert.Contains(samples, value => value != 0);
        }
    }

    [Fact]
    public async Task ForwardSkip_CachesCurrentWindowInOneTick()
    {
        _context.IsStarted = true;
        var hit = Note(85000);
        _loader.KeyList.Add(hit);
        _loader.ResetNodes(_sequencer, 0);
        _loader.AdvanceCachingWindow(85000);
        await WaitUntilAsync(() => _audio.TryGetAudioByNode(hit, out _));
    }

    [Fact]
    public async Task SkinResourcesArrivingDuringPlay_RefreshTheCurrentWindow()
    {
        _context.IsStarted = true;
        var skinHit = PlaybackEvent.Create(Guid.NewGuid(), 1000, 1, 0, "soft-hitnormal",
            ResourceOwner.UserSkin, SampleLayer.Primary);
        var other = Note(1050);
        _loader.KeyList.AddRange([skinHit, other]);
        _loader.ResetNodes(_sequencer, 0);
        await WaitUntilAsync(() => _audio.TryGetAudioByNode(other, out _));
        Assert.False(_audio.TryGetAudioByNode(skinHit, out _));

        var bytes = await File.ReadAllBytesAsync(Path.Combine(_folder, "normal-hitnormal.wav"),
            TestContext.Current.CancellationToken);
        _skinResources.Setup(x => x.TryGetStableResource("soft-hitnormal", out bytes)).Returns(true);
        _skinResources.Raise(x => x.ResourcesChanged += null);
        _loader.AdvanceCachingWindow(900);
        await WaitUntilAsync(() => _audio.TryGetAudioByNode(skinHit, out var sound) && sound.Length > 0);
    }

    [Fact]
    public async Task SameResource_IsImmediatelyReusableButIsolatedByOwnerAndMap()
    {
        _context.IsStarted = true;
        var first = Note(1000);
        var later = Note(65000);
        var otherOwner = PlaybackEvent.Create(Guid.NewGuid(), 65000, 1, 0, later.Filename!,
            ResourceOwner.UserSkin, SampleLayer.Primary);
        await _audio.AddHitsoundCacheAsync(first, _folder, _folder, _format);
        Assert.True(_audio.TryGetAudioByNode(later, out var sound));
        Assert.True(sound.Length > 0);
        Assert.False(_audio.TryGetAudioByNode(otherOwner, out _));
        _audio.SetContext(Path.Combine(_folder, "other"), null);
        Assert.False(_audio.TryGetAudioByNode(later, out _));
    }

    [Fact]
    public async Task OverlappingWindows_LateThenEarlyPressPlayBothObjects()
    {
        _context.IsStarted = true;
        _loader.KeyList.AddRange([Note(1000), Note(1070)]);
        foreach (var hit in _loader.KeyList) await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1050;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _context.BaseMemoryTime = 1060;
        _sequencer.ProcessInteraction(_buffer, 1, 2);
        Assert.Equal(_loader.KeyList, _buffer.Select(x => x.PlaybackEvent));
    }

    [Fact]
    public async Task StableClockCorrection_DoesNotRearmAnAlreadyPlayedHit()
    {
        _context.IsStarted = true;
        var hit = Note(1000);
        _loader.KeyList.Add(hit);
        await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1000;
        _playing.OnTick(_context, 998, 1000, false);
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        // The predicted clock ran ahead during a scan stall, but the actual game clock has advanced.
        _context.BaseMemoryTime = 1010;
        _playing.OnTick(_context, 1070, 1010, false);
        _sequencer.ProcessInteraction(_buffer, 1, 2);
        Assert.Single(_buffer);

        _context.BaseMemoryTime = 0;
        _playing.OnTick(_context, 1010, 0, false);
        _context.BaseMemoryTime = 1000;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        Assert.Equal(2, _buffer.Count);
    }

    [Fact]
    public async Task UnknownMods_DoNotConsumeTheManualQueue()
    {
        _context.IsStarted = true;
        _context.PlayMods = Mods.Unknown;
        var hit = Note(1000);
        _loader.KeyList.Add(hit);
        await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1000;
        _playing.OnTick(_context, 998, 1000, false);
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        Assert.Same(hit, Assert.Single(_buffer).PlaybackEvent);
    }

    [Fact]
    public async Task LongStream_WithJitterAndLayeredSounds_DeliversEveryPressAcrossWindows()
    {
        const int count = 2000;
        var objects = Enumerable.Range(0, count)
            .Select(i => $"256,192,{1000 + i * 60},1,{(i % 4 == 0 ? 8 : 0)},0:0:0:0:");
        _context.Beatmap = WriteBeatmap("stream.osu", string.Join(Environment.NewLine, objects));
        await _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        Assert.True(_context.IsStarted);
        await WaitUntilAsync(() => _loader.KeyList.Take(2).All(hit => _audio.TryGetAudioByNode(hit, out _)));
        var samples = new float[8];
        var random = new Random(42);

        for (int i = 0; i < count; i++)
        {
            int offset = 1000 + i * 60;
            int time = offset + random.Next(-18, 19);
            _context.BaseMemoryTime = time;
            _loader.AdvanceCachingWindow(time);
            _buffer.Clear();
            _sequencer.ProcessInteraction(_buffer, i % 2, 2);
            Assert.Equal(i % 4 == 0 ? 2 : 1, _buffer.Count);
            foreach (var info in _buffer)
            {
                Assert.Equal(offset, info.PlaybackEvent.Offset);
                _sfx.DispatchPlayback(info);
            }
            Assert.Equal(4, _mixer.Read(samples, 0, samples.Length));
            Assert.Equal(_buffer.Count * 1000f / 32768, samples[0], 5);
        }
    }

    [Fact]
    public async Task DenseStream_AfterMissDoesNotStayOneObjectBehind()
    {
        _context.IsStarted = true;
        _loader.KeyList.AddRange([Note(1000), Note(1070), Note(1140)]);
        foreach (var hit in _loader.KeyList) await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1070;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _context.BaseMemoryTime = 1140;
        _sequencer.ProcessInteraction(_buffer, 1, 2);
        Assert.Equal([1070d, 1140d], _buffer.Select(x => x.PlaybackEvent.Offset));
    }

    [Fact]
    public async Task HitDuringCacheFill_IsRetriedOnceWithoutBlockingTheNextHit()
    {
        _context.IsStarted = true;
        var first = Note(1000);
        var next = Note(1020, "normal-hitclap.wav");
        _loader.KeyList.AddRange([first, next]);
        await _audio.AddHitsoundCacheAsync(next, _folder, _folder, _format);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1000;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _context.BaseMemoryTime = 1020;
        _sequencer.ProcessInteraction(_buffer, 1, 2);
        Assert.Same(next, Assert.Single(_buffer).PlaybackEvent);
        await _audio.AddHitsoundCacheAsync(first, _folder, _folder, _format);
        _sequencer.ProcessAutoPlay(_buffer, true);
        _sequencer.ProcessAutoPlay(_buffer, true);
        Assert.Equal([next, first], _buffer.Select(x => x.PlaybackEvent));
    }

    [Fact]
    public async Task LateCacheCompletion_DoesNotReplayAfterExpiryOrSeek()
    {
        _context.IsStarted = true;
        var hit = Note(1000);
        _loader.KeyList.Add(hit);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1000;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _context.BaseMemoryTime = 1100;
        _sequencer.ProcessAutoPlay(_buffer, true);
        _sequencer.SeekTo(0);
        _context.BaseMemoryTime = 1000;
        _sequencer.ProcessInteraction(_buffer, 0, 2);
        _sequencer.SeekTo(0);
        await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        _sequencer.ProcessAutoPlay(_buffer, true);
        Assert.Empty(_buffer);
    }

    [Fact]
    public async Task MixerClearOnRetry_PreservesTheFirstNewHitBeforeTheNextAudioCallback()
    {
        _context.IsStarted = true;
        var hit = Note(1000);
        await _audio.AddHitsoundCacheAsync(hit, _folder, _folder, _format);
        Assert.True(_audio.TryGetAudioByNode(hit, out var sound));
        _sfx.PlayEffectsAudio(sound, 1, 0);
        _mixer.RemoveAllMixerInputs();
        _sfx.PlayEffectsAudio(sound, 1, 0);
        var samples = new float[8];
        Assert.Equal(4, _mixer.Read(samples, 0, samples.Length));
        Assert.Equal(1000f / 32768, samples[0], 5);
    }

    [Fact]
    public async Task CustomSampleInSubfolder_UsesBeatmapAudio()
    {
        var samples = Directory.CreateDirectory(Path.Combine(_folder, "Samples"));
        File.Copy(Path.Combine(_folder, "normal-hitnormal.wav"), Path.Combine(samples.FullName, "accent.wav"));
        _context.Beatmap = WriteBeatmap("custom.osu", "256,192,1000,1,0,0:0:0:0:Samples/accent.wav");
        await _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        var hit = Assert.Single(_loader.KeyList);
        Assert.Equal(ResourceOwner.Beatmap, hit.ResourceOwner);
        await WaitUntilAsync(() => _audio.TryGetAudioByNode(hit, out var sound) && sound.Length > 0);
    }

    [Fact]
    public async Task ObjectSampleIndex_OverridesZeroTimingPointIndex()
    {
        _context.Beatmap = WriteBeatmap("indexed.osu", "256,192,1000,1,0,0:0:2:0:");
        await _playing.EnterAsync(_context, OsuMemoryStatus.SongSelection);
        var hit = Assert.Single(_loader.KeyList);
        Assert.Equal(ResourceOwner.Beatmap, hit.ResourceOwner);
        Assert.Equal("normal-hitnormal2.wav", hit.Filename);
    }

    [Fact]
    public void KeepReverse_DoesNotPutEarlyReversesBehindLaterControls()
    {
        _settings.Sync.Playback.TailPlaybackBehavior = SliderTailPlaybackBehavior.KeepReverse;
        var reverse = Note(1000);
        var tail = Note(1700);
        reverse.Layer = tail.Layer = SampleLayer.Secondary;
        var stop = PlaybackEvent.CreateLoopStopSignal(1700, LoopChannel.Normal);
        var events = new List<PlaybackEvent>();
        _sequencer.FillAudioList([reverse, tail, stop], [], events);
        Assert.Equal([reverse, tail, stop], events);
    }

    private static SampleEvent Note(int time, string filename = "normal-hitnormal.wav") =>
        PlaybackEvent.Create(Guid.NewGuid(), time, 1, 0, filename, ResourceOwner.Beatmap, SampleLayer.Primary);

    private BeatmapIdentifier WriteBeatmap(string name, string objects, string events = "")
    {
        File.WriteAllText(Path.Combine(_folder, name), $"""
            osu file format v14

            [General]
            AudioFilename: normal-hitnormal.wav
            Mode: 0

            [Difficulty]
            CircleSize:4
            OverallDifficulty:8
            SliderMultiplier:1.4
            SliderTickRate:1

            [Events]
            {events}

            [TimingPoints]
            0,500,4,1,0,100,1,0

            [HitObjects]
            {objects}
            """);
        return new BeatmapIdentifier(_folder, name);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(10, cancellation.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _session.Stop();
        await _audio.DisposeAsync();
        _cache.ClearAll();
        _mixer.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}

using System.Runtime;
using System.Runtime.CompilerServices;
using Coosu.Beatmap;
using Coosu.Beatmap.Sections.GamePlay;
using KeyAsio.Common;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync.Events;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Services;

public class GameplaySessionManager
{
    private readonly ILogger<GameplaySessionManager> _logger;
    private readonly GameplayAudioService _gameplayAudioService;
    private readonly IPlaybackEngine _audioEngine;
    private readonly SyncSessionContext _syncSessionContext;
    private readonly BeatmapHitsoundLoader _beatmapHitsoundLoader;
    private readonly SfxPlaybackService _sfxPlaybackService;

    public event SignalEventHandler? SessionStopped;

    private readonly Dictionary<GameMode, IHitsoundSequencer> _audioProviderDictionary = new();
    private readonly Lock _sessionLock = new();
    private int _sessionVersion;
    private OsuFile? _osuFile;
    private IHitsoundSequencer? _cachedHitsoundSequencer;
    private string? _lastCachedFolder;
    private GCLatencyMode _oldLatencyMode;
    private bool _isLowLatencyModeActive;

    public GameplaySessionManager(ILogger<GameplaySessionManager> logger,
        GameplayAudioService gameplayAudioService,
        IPlaybackEngine audioEngine,
        SyncSessionContext syncSessionContext,
        BeatmapHitsoundLoader beatmapHitsoundLoader,
        SfxPlaybackService sfxPlaybackService)
    {
        _logger = logger;
        _gameplayAudioService = gameplayAudioService;
        _audioEngine = audioEngine;
        _syncSessionContext = syncSessionContext;
        _beatmapHitsoundLoader = beatmapHitsoundLoader;
        _sfxPlaybackService = sfxPlaybackService;
    }

    public OsuFile? OsuFile
    {
        get => _osuFile;
        internal set
        {
            _osuFile = value;
            UpdateCachedSequencer();
        }
    }

    public string? AudioFilename { get; internal set; }
    public string? BeatmapFolder { get; private set; }
    internal int InitialMemoryTime { get; private set; } = int.MinValue;
    public IReadOnlyList<PlaybackEvent> PlaybackList => _beatmapHitsoundLoader.PlaybackList;
    public List<SampleEvent> KeyList => _beatmapHitsoundLoader.KeyList;

    public void InitializeProviders(IHitsoundSequencer standardHitsoundSequencer,
        IHitsoundSequencer taikoHitsoundSequencer,
        IHitsoundSequencer catchHitsoundSequencer,
        IHitsoundSequencer maniaHitsoundSequencer)
    {
        _audioProviderDictionary[GameMode.Circle] = standardHitsoundSequencer;
        _audioProviderDictionary[GameMode.Taiko] = taikoHitsoundSequencer;
        _audioProviderDictionary[GameMode.Catch] = catchHitsoundSequencer;
        _audioProviderDictionary[GameMode.Mania] = maniaHitsoundSequencer;
        UpdateCachedSequencer();
    }

    public IHitsoundSequencer CurrentHitsoundSequencer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _cachedHitsoundSequencer ?? _audioProviderDictionary[GameMode.Circle];
    }

    private void UpdateCachedSequencer()
    {
        if (_audioProviderDictionary.Count == 0) return;

        if (_osuFile?.General == null)
        {
            _cachedHitsoundSequencer = _audioProviderDictionary[GameMode.Circle];
        }
        else
        {
            _cachedHitsoundSequencer = _audioProviderDictionary.TryGetValue(_osuFile.General.Mode, out var sequencer)
                ? sequencer
                : _audioProviderDictionary[GameMode.Circle];
        }
    }

    public async Task StartAsync(string? beatmapFilenameFull, string? beatmapFilename)
    {
        int version;
        lock (_sessionLock)
        {
            version = ++_sessionVersion;
            if (_syncSessionContext.IsStarted)
            {
                _sfxPlaybackService.ClearAllLoops(_audioEngine.EffectMixer);
                _audioEngine.EffectMixer?.RemoveAllMixerInputs();
            }
            _syncSessionContext.IsStarted = false;
            OsuFile = null;
        }

        try
        {
            _logger.LogInformation("Loading beatmap {Filename}.", beatmapFilename);

            var resourceCatalog = _syncSessionContext.BeatmapResourceCatalog;
            var folder = ResolveBeatmapFolder(beatmapFilenameFull, beatmapFilename, resourceCatalog);
            if (folder == null)
            {
                throw new DirectoryNotFoundException("Failed to determine the beatmap directory.");
            }

            if (beatmapFilename == null)
            {
                throw new ArgumentNullException(nameof(beatmapFilename), "Beatmap filename cannot be null.");
            }

            // Parsing is mostly synchronous. Keep it off the stable timing reader.
            var mods = _syncSessionContext.PlayMods;
            var (osuFile, events) = await Task.Run(() =>
                LoadForSessionAsync(version, folder, beatmapFilename, mods, resourceCatalog));

            lock (_sessionLock)
            {
                // A late scan may have selected another difficulty or left gameplay while parsing.
                if (version != _sessionVersion || osuFile?.General == null) return;

                OsuFile = osuFile;
                AudioFilename = osuFile.General.AudioFilename;
                BeatmapFolder = folder;
                _beatmapHitsoundLoader.InitializeNodeLists(CurrentHitsoundSequencer, events);

                var cacheContextKey = resourceCatalog != null
                    ? $"{resourceCatalog.CacheKey}|{beatmapFilename}"
                    : folder;

                PerformCache(folder, AudioFilename, resourceCatalog, cacheContextKey);
                // The stable preview clock can reset while the queues are being built.
                // Publish its raw position with IsStarted so the first tick can see a missed rewind.
                var memoryTime = _syncSessionContext.BaseMemoryTime;
                var playTime = _syncSessionContext.PlayTime;
                InitialMemoryTime = Math.Min(memoryTime, playTime);
                _beatmapHitsoundLoader.ResetNodes(CurrentHitsoundSequencer, playTime, _syncSessionContext.PlaybackRate);
                _gameplayAudioService.PrecacheMusicAndSkinInBackground();

                if (!_isLowLatencyModeActive)
                {
                    _oldLatencyMode = GCSettings.LatencyMode;
                    GCSettings.LatencyMode = RuntimeInfo.IsSatori
                        ? GCLatencyMode.LowLatency
                        : GCLatencyMode.SustainedLowLatency;
                    _isLowLatencyModeActive = true;
                }

                _syncSessionContext.IsStarted = true;
                _logger.LogInformation("Started {Filename} at {PlayTime} ms with {Count} key samples.",
                    beatmapFilename, playTime, KeyList.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while starting a beatmap. Filename: {BeatmapFilename}. FilenameReal: {OsuFile}",
                beatmapFilename, OsuFile);
        }
    }

    private async Task<(OsuFile? File, IReadOnlyList<PlaybackEvent> Events)> LoadForSessionAsync(
        int version, string folder, string filename, Mods mods, IBeatmapResourceCatalog? resourceCatalog)
    {
        // Stable can expose a filename before it is readable. A later scan of the
        // same path won't raise BeatmapChanged, so retry briefly off the timing thread.
        bool CanRetry() => resourceCatalog == null && _syncSessionContext.ClientType == GameClientType.Stable &&
                           _syncSessionContext.OsuStatus == OsuMemoryStatus.Playing &&
                           version == Volatile.Read(ref _sessionVersion);

        for (int delayMs = 100; ; delayMs *= 2)
        {
            var retry = delayMs <= 800 && CanRetry();
            try
            {
                var result = await _beatmapHitsoundLoader.LoadBeatmapAsync(folder, filename, mods, resourceCatalog);
                if (result.File != null || !retry) return result;
            }
            catch (IOException ex) when (retry)
            {
                _logger.LogDebug(ex, "Beatmap temporarily unavailable, retrying in {Delay} ms.", delayMs);
            }

            await Task.Delay(delayMs);
            if (!CanRetry()) return (null, []);
        }
    }

    private static string? ResolveBeatmapFolder(string? beatmapFilenameFull, string? beatmapFilename,
        IBeatmapResourceCatalog? resourceCatalog)
    {
        if (beatmapFilename != null && resourceCatalog?.TryResolve(beatmapFilename, out var mappedBeatmap) == true)
        {
            return Path.GetDirectoryName(mappedBeatmap.Path);
        }

        return beatmapFilenameFull != null
            ? Path.GetDirectoryName(beatmapFilenameFull)
            : resourceCatalog?.RootPath;
    }

    private void PerformCache(string newFolder, string? audioFilename, IBeatmapResourceCatalog? resourceCatalog,
        string cacheContextKey)
    {
        if (_lastCachedFolder != null && _lastCachedFolder != cacheContextKey)
        {
            _logger.LogInformation("Cleaning caches caused by folder changing.");
            _gameplayAudioService.ClearCaches();
        }

        _lastCachedFolder = cacheContextKey;

        _gameplayAudioService.SetContext(newFolder, audioFilename, resourceCatalog);
    }

    internal void EndPlayback()
    {
        lock (_sessionLock)
        {
            _sessionVersion++;
            _syncSessionContext.IsStarted = false;
            if (_isLowLatencyModeActive)
            {
                GCSettings.LatencyMode = _oldLatencyMode;
                _isLowLatencyModeActive = false;
            }
        }
    }

    public void Stop()
    {
        EndPlayback();
        _logger.LogInformation("Stop playing.");
        var mixer = _audioEngine.EffectMixer;
        _sfxPlaybackService.ClearAllLoops(mixer);
        mixer?.RemoveAllMixerInputs();

        SessionStopped?.Invoke();

        _syncSessionContext.BaseMemoryTime = 0;
        _syncSessionContext.Combo = 0;
    }
}

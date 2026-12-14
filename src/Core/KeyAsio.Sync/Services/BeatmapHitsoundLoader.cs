using Coosu.Beatmap;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Plugins.Contracts.Sync;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Services;

public class BeatmapHitsoundLoader
{
    private const int CacheWindowMs = 13000;
    private const int CacheStepMs = 10000;
    private const int LookBehindMs = 200;

    private readonly ILogger<BeatmapHitsoundLoader> _logger;
    private readonly AppSettings _appSettings;
    private readonly GameplayAudioService _gameplayAudioService;
    private readonly SyncSessionContext? _syncSessionContext;

    private List<SampleEvent> _keyList = new();
    private List<PlaybackEvent> _playbackList = new();
    private int _nextCachingTime;
    private int _cacheVersion;

    public BeatmapHitsoundLoader(ILogger<BeatmapHitsoundLoader> logger, AppSettings appSettings,
        GameplayAudioService gameplayAudioService, SyncSessionContext? syncSessionContext = null)
    {
        _logger = logger;
        _appSettings = appSettings;
        _gameplayAudioService = gameplayAudioService;
        _syncSessionContext = syncSessionContext;
    }

    public IReadOnlyList<PlaybackEvent> PlaybackList => _playbackList;
    public List<SampleEvent> KeyList => _keyList;

    public async Task<OsuFile?> InitializeNodeListsAsync(string folder, string diffFilename,
        IHitsoundSequencer hitsoundSequencer, Mods playMods, IBeatmapResourceCatalog? resourceCatalog = null)
    {
        var (file, events) = await LoadBeatmapAsync(folder, diffFilename, playMods, resourceCatalog);
        InitializeNodeLists(hitsoundSequencer, events);
        return file;
    }

    internal async Task<(OsuFile? File, IReadOnlyList<PlaybackEvent> Events)> LoadBeatmapAsync(
        string folder, string diffFilename, Mods playMods, IBeatmapResourceCatalog? resourceCatalog)
    {
        var clientType = _syncSessionContext?.ClientType ?? GameClientType.Stable;
        var filters = _appSettings.Sync.GetEffectiveFilters(clientType);

        var beatmapSetContext = resourceCatalog != null
            ? new BeatmapSetContext(resourceCatalog)
            : new BeatmapSetContext(folder);
        using (DebugUtils.CreateTimer("InitFolder", _logger))
        {
            await beatmapSetContext.InitializeAsync(diffFilename,
                ignoreWaveFiles: filters.DisableBeatmapHitsounds);
        }

        if (beatmapSetContext.OsuFiles.Count <= 0)
        {
            _logger.LogWarning("There is no available beatmaps after scanning. Directory: {Folder}; File: {Filename}",
                folder, diffFilename);
            return (null, []);
        }

        var osuFile = beatmapSetContext.OsuFiles[0];

        using var _ = DebugUtils.CreateTimer("InitAudio", _logger);
        var hitsoundList = await beatmapSetContext.GetHitsoundNodesAsync(osuFile);

        var isNightcore = playMods != Mods.Unknown && (playMods & Mods.Nightcore) != 0;
        if (isNightcore || _appSettings.Sync.GetEffectiveNightcoreBeats(clientType))
        {
            if (isNightcore)
            {
                _logger.LogInformation("Current Mods: {PlayMods}", playMods);
            }

            var list = NightcoreBeatGenerator.GetHitsoundNodes(osuFile, TimeSpan.Zero);
            hitsoundList.AddRange(list);
            hitsoundList = hitsoundList.OrderBy(k => k.Offset).ToList();
        }

        return (osuFile, hitsoundList);
    }

    internal void InitializeNodeLists(IHitsoundSequencer sequencer, IReadOnlyList<PlaybackEvent> events)
    {
        // Background cache jobs may still be enumerating the previous difficulty.
        var keys = new List<SampleEvent>();
        var playback = new List<PlaybackEvent>();
        sequencer.FillAudioList(events, keys, playback);
        _keyList = keys;
        _playbackList = playback;
    }

    public void CacheAllHitsounds()
    {
        _gameplayAudioService.PrecacheHitsoundsRangeInBackground(0, int.MaxValue, _keyList);
        _gameplayAudioService.PrecacheHitsoundsRangeInBackground(0, int.MaxValue, _playbackList);
    }

    public void ResetNodes(IHitsoundSequencer hitsoundSequencer, int playTime, double playbackRate = 1.0)
    {
        hitsoundSequencer.SeekTo(playTime);
        CacheWindow(playTime, playbackRate);
    }

    public void AdvanceCachingWindow(int newMs, double playbackRate = 1.0)
    {
        if (newMs >= _nextCachingTime || _cacheVersion != _gameplayAudioService.CacheVersion)
            CacheWindow(newMs, playbackRate);
    }

    private void CacheWindow(int playTime, double playbackRate)
    {
        var scale = Math.Max(1.0, double.IsFinite(playbackRate) ? playbackRate : 1.0);
        var lookBehind = (int)Math.Ceiling(LookBehindMs * scale);
        var window = (int)Math.Ceiling(CacheWindowMs * scale);
        var step = (int)Math.Ceiling(CacheStepMs * scale);

        // Include late hits still in the judgement window. Jump straight to the new position on intro skips.
        var start = playTime - lookBehind;
        var anchor = Math.Max(0, playTime);
        _cacheVersion = _gameplayAudioService.CacheVersion;
        _gameplayAudioService.PrecacheHitsoundsRangeInBackground(start, anchor + window, _keyList);
        _gameplayAudioService.PrecacheHitsoundsRangeInBackground(start, anchor + window, _playbackList);
        _nextCachingTime = anchor + step;
    }
}

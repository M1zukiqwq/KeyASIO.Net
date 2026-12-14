using System.Diagnostics;
using Coosu.Beatmap.Sections.GamePlay;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.States;

public class PlayingState : IGameState
{
    private static readonly long s_hitsoundSyncIntervalTicks = Stopwatch.Frequency / 1000; // 1000hz

    private readonly ILogger<PlayingState> _logger;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly BeatmapHitsoundLoader _beatmapHitsoundLoader;
    private readonly SfxPlaybackService _sfxPlaybackService;
    private readonly IPlaybackRuntimeState _runtimeState;
    private readonly GameplaySessionManager _gameplaySessionManager;
    private readonly GameplayAudioService _gameplayAudioService;
    private readonly List<PlaybackInfo> _playbackBuffer = new(64);

    private long _lastHitsoundSyncTimestamp;
    private bool _disableComboBreakSfx;
    private bool? _lastIsReplay;
    private bool _wasAudioPaused;
    private int? _lastMemoryTime;
    private BeatmapIdentifier _loadedBeatmap;

    public PlayingState(
        ILogger<PlayingState> logger,
        AppSettings appSettings,
        IPlaybackEngine playbackEngine,
        BeatmapHitsoundLoader beatmapHitsoundLoader,
        SfxPlaybackService sfxPlaybackService,
        IPlaybackRuntimeState runtimeState,
        GameplaySessionManager gameplaySessionManager,
        GameplayAudioService gameplayAudioService)
    {
        _logger = logger;
        _playbackEngine = playbackEngine;
        _beatmapHitsoundLoader = beatmapHitsoundLoader;
        _sfxPlaybackService = sfxPlaybackService;
        _runtimeState = runtimeState;
        _gameplaySessionManager = gameplaySessionManager;
        _gameplayAudioService = gameplayAudioService;

        _disableComboBreakSfx = appSettings.Sync.Filters.DisableComboBreakSfx;
        appSettings.Sync.Filters.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettings.Sync.Filters.DisableComboBreakSfx))
            {
                _disableComboBreakSfx = appSettings.Sync.Filters.DisableComboBreakSfx;
            }
        };
    }

    public Task EnterAsync(SyncSessionContext ctx, OsuMemoryStatus from) => LoadBeatmapAsync(ctx.Beatmap);

    private Task LoadBeatmapAsync(BeatmapIdentifier beatmap)
    {
        _lastHitsoundSyncTimestamp = 0;
        _wasAudioPaused = false;
        _lastMemoryTime = null;
        _loadedBeatmap = beatmap;
        return beatmap == default
            ? Task.CompletedTask
            : _gameplaySessionManager.StartAsync(beatmap.FilenameFull?.Trim(), beatmap.Filename?.Trim());
    }

    public void Exit(SyncSessionContext ctx, OsuMemoryStatus to)
    {
        _loadedBeatmap = default;
        _gameplaySessionManager.EndPlayback();
    }

    public void OnTick(SyncSessionContext ctx, int prevMs, int currMs, bool isAudioPaused)
    {
        if (!ctx.IsStarted) return;

        if (_lastIsReplay != ctx.IsReplay)
        {
            _logger.LogInformation("IsReplay status changed: {Old} -> {New} (Mods: {Mods})", _lastIsReplay,
                ctx.IsReplay, ctx.PlayMods);
            _lastIsReplay = ctx.IsReplay;
        }

        // Memory-polled interpolated clocks (both stable and lazer) can correct backwards after a delayed scan.
        // Only a rewind of the underlying game clock should clear playing sounds and re-arm hit objects.
        var memoryTime = ctx.BaseMemoryTime;
        var previous = _lastMemoryTime ?? memoryTime;
        var rewind = prevMs > currMs;
        // Remember the high-water mark if the scan advances between the two clock reads.
        if (_lastMemoryTime.HasValue) rewind &= memoryTime < previous;
        // The sync loop advances prevMs even while IsStarted is false. A multiplayer
        // countdown can therefore already be at zero on both sides of the first tick.
        else if (ctx.ClientType == GameClientType.Stable)
            rewind |= memoryTime < _gameplaySessionManager.InitialMemoryTime;
        _lastMemoryTime = rewind ? memoryTime : Math.Max(previous, memoryTime);

        if (rewind)
        {
            OnRetry(memoryTime, ctx.PlaybackRate);
            return;
        }

        // Pause/resume loop audio on edge transitions
        if (isAudioPaused != _wasAudioPaused)
        {
            if (isAudioPaused)
            {
                _sfxPlaybackService.PauseAllLoops(_playbackEngine.EffectMixer);
            }
            else
            {
                _sfxPlaybackService.ResumeAllLoops(_playbackEngine.EffectMixer);
            }

            _wasAudioPaused = isAudioPaused;
        }

        // Skip hitsound sync while paused to avoid timing-window responses
        if (isAudioPaused) return;

        var timestamp = ctx.LastUpdateTimestamp;

        // Logic for Hitsounds
        if (timestamp - _lastHitsoundSyncTimestamp >= s_hitsoundSyncIntervalTicks)
        {
            try
            {
                SyncHitsounds(ctx, currMs);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error syncing hitsounds.");
            }

            _lastHitsoundSyncTimestamp = timestamp;
        }
    }

    public void OnComboChanged(SyncSessionContext ctx, int oldCombo, int newCombo)
    {
        if (_disableComboBreakSfx) return;
        if (!ctx.IsStarted) return;
        if (!ShouldPlayComboBreak(ctx.ClientType, ctx.Score, oldCombo, newCombo)) return;

        if (_gameplayAudioService.TryGetCachedAudio("combobreak", out var cachedAudio))
        {
            _sfxPlaybackService.PlayEffectsAudio(cachedAudio, 1, 0);
        }
    }

    internal static bool ShouldPlayComboBreak(GameClientType clientType, int score, int oldCombo, int newCombo)
    {
        if (clientType == GameClientType.Lazer)
            return newCombo == 0 && oldCombo > 20;

        // Stable memory values can be transient or stale. Preserve the original score guard and
        // decrease-based condition instead of applying lazer's event-driven combo semantics.
        return score != 0 && newCombo < oldCombo && oldCombo >= 20;
    }

    public void OnBeatmapChanged(SyncSessionContext ctx, BeatmapIdentifier beatmap)
    {
        // Both stable and lazer memory sources can report Playing slightly before the beatmap identifier arrives
        // (or on a difficulty switch). Deduplicate against the already-loaded identifier.
        if (ctx.OsuStatus != OsuMemoryStatus.Playing || beatmap == default || beatmap == _loadedBeatmap)
            return;

        _ = LoadBeatmapAsync(beatmap);
    }

    public void OnModsChanged(SyncSessionContext ctx, Mods oldMods, Mods newMods)
    {
    }

    private void OnRetry(int playTime, double playbackRate)
    {
        _wasAudioPaused = false;
        _lastHitsoundSyncTimestamp = 0;
        var mixer = _playbackEngine.EffectMixer;
        _sfxPlaybackService.ClearAllLoops(mixer);
        mixer?.RemoveAllMixerInputs();
        _beatmapHitsoundLoader.ResetNodes(_gameplaySessionManager.CurrentHitsoundSequencer, playTime, playbackRate);
    }

    private void SyncHitsounds(SyncSessionContext ctx, int newMs)
    {
        _beatmapHitsoundLoader.AdvanceCachingWindow(newMs, ctx.PlaybackRate);
        PlayAutoPlaybackIfNeeded(ctx);
        PlayManualPlaybackIfNeeded(ctx);
    }

    private void PlayAutoPlaybackIfNeeded(SyncSessionContext ctx)
    {
        var autoMods = ctx.PlayMods != Mods.Unknown && (ctx.PlayMods & (Mods.Autoplay | Mods.Relax)) != 0;
        if (!_runtimeState.AutoMode && !autoMods && !ctx.IsReplay) return;

        _playbackBuffer.Clear();
        _gameplaySessionManager.CurrentHitsoundSequencer.ProcessAutoPlay(_playbackBuffer, false);

        var count = _playbackBuffer.Count;
        for (int i = 0; i < count; i++)
        {
            var playbackObject = _playbackBuffer[i];
            _sfxPlaybackService.DispatchPlayback(playbackObject);
        }
    }

    private void PlayManualPlaybackIfNeeded(SyncSessionContext ctx)
    {
        _playbackBuffer.Clear();
        _gameplaySessionManager.CurrentHitsoundSequencer.ProcessAutoPlay(_playbackBuffer, true);

        var count = _playbackBuffer.Count;
        for (int i = 0; i < count; i++)
        {
            var playbackObject = _playbackBuffer[i];
            if (_gameplaySessionManager.OsuFile?.General?.Mode == GameMode.Mania &&
                playbackObject.PlaybackEvent is SampleEvent { Layer: SampleLayer.Sampling })
            {
                _sfxPlaybackService.DispatchPlayback(playbackObject,
                    playbackObject.PlaybackEvent.Volume * 0.866666666f);
                continue;
            }

            _sfxPlaybackService.DispatchPlayback(playbackObject);
        }
    }
}

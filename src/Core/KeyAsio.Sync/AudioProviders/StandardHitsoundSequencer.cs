using System.Diagnostics;
using System.Runtime.CompilerServices;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.Services;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.AudioProviders;

public class StandardHitsoundSequencer : IHitsoundSequencer
{
    private const int AudioLatencyTolerance = 200;

    private readonly ILogger<StandardHitsoundSequencer> _logger;
    private readonly AppSettings _appSettings;
    private readonly SyncSessionContext _syncSessionContext;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly GameplayAudioService _gameplayAudioService;
    private readonly GameplaySessionManager _gameplaySessionManager;

    private const int CacheWaitMs = 50;
    private readonly Lock _queueLock = new();
    private readonly List<(SampleEvent Event, int PlayTime, long Timestamp)> _pendingSamples = new();
    private Queue<SampleEvent> _hitQueue = new();
    private Queue<PlaybackEvent> _playbackQueue = new();

    public StandardHitsoundSequencer(ILogger<StandardHitsoundSequencer> logger,
        AppSettings appSettings,
        SyncSessionContext syncSessionContext,
        IPlaybackEngine playbackEngine,
        GameplayAudioService gameplayAudioService,
        GameplaySessionManager gameplaySessionManager)
    {
        _logger = logger;
        _appSettings = appSettings;
        _syncSessionContext = syncSessionContext;
        _playbackEngine = playbackEngine;
        _gameplayAudioService = gameplayAudioService;
        _gameplaySessionManager = gameplaySessionManager;
    }

    public int KeyThresholdMilliseconds { get; set; } = 100;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double GetRateScale() => Math.Max(1.0, _syncSessionContext.PlaybackRate);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int EffectiveKeyThresholdMs() => (int)Math.Ceiling(KeyThresholdMilliseconds * GetRateScale());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int EffectiveLatencyToleranceMs() => (int)Math.Ceiling(AudioLatencyTolerance * GetRateScale());

    public void SeekTo(int playTime)
    {
        var keyThreshold = EffectiveKeyThresholdMs();
        var hits = new Queue<SampleEvent>(_gameplaySessionManager.KeyList
            .Where(k => k.Offset >= playTime - keyThreshold));
        var playback = new Queue<PlaybackEvent>(_gameplaySessionManager.PlaybackList
            .Where(k => k.Offset >= playTime));

        lock (_queueLock)
        {
            _hitQueue = hits;
            _playbackQueue = playback;
            _pendingSamples.Clear();
        }
    }

    public void ProcessAutoPlay(List<PlaybackInfo> buffer, bool processHitQueueAsAuto)
    {
        if (!IsEngineReady()) return;

        lock (_queueLock)
        {
            var playTime = _syncSessionContext.PlayTime;
            if (processHitQueueAsAuto)
            {
                // PlayingState services this queue on every tick, including during manual play.
                RetryPendingSamples(buffer, playTime);
                ProcessTimeBasedQueue(buffer, _playbackQueue, playTime);
            }
            else
            {
                ProcessTimeBasedQueue(buffer, _hitQueue, playTime);
            }
        }
    }

    public void ProcessInteraction(List<PlaybackInfo> buffer, int keyIndex, int keyTotal)
    {
        if (!IsEngineReady()) return;

        lock (_queueLock)
        {
            var playTime = _syncSessionContext.PlayTime;
            var keyThreshold = EffectiveKeyThresholdMs();
            while (_hitQueue.TryPeek(out var expired) && playTime - expired.Offset > keyThreshold)
                _hitQueue.Dequeue();

            if (!_hitQueue.TryPeek(out var hit) || hit.Offset - playTime > keyThreshold) return;

            // After a miss in a stream, several objects can still be in the late window.
            // Prefer the latest due object, leaving future notes and ties for the next press.
            foreach (var candidate in _hitQueue)
            {
                if (candidate.Offset > playTime) break;
                if (candidate.Offset > hit.Offset) hit = candidate;
            }

            while (_hitQueue.Peek().Offset < hit.Offset) _hitQueue.Dequeue();
            while (_hitQueue.TryPeek(out var layer) && layer.Guid == hit.Guid)
                PlayOrDefer(buffer, _hitQueue.Dequeue(), playTime);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsEngineReady()
    {
        if (_playbackEngine.CurrentDevice == null)
        {
            _logger.LogWarning("Engine not ready.");
            return false;
        }

        if (!_syncSessionContext.IsStarted)
        {
            _logger.LogInformation("Game hasn't started.");
            return false;
        }

        return true;
    }

    public void FillAudioList(IReadOnlyList<PlaybackEvent> nodeList, List<SampleEvent> keyList,
        List<PlaybackEvent> playbackList)
    {
        bool? keepSecondary = null;
        var clientType = _syncSessionContext.ClientType;
        var filters = _appSettings.Sync.GetEffectiveFilters(clientType);
        var tailBehavior = _appSettings.Sync.GetEffectiveTailPlaybackBehavior(clientType);

        for (int i = 0; i < nodeList.Count; i++)
        {
            var hitsoundNode = nodeList[i];
            if (hitsoundNode is not SampleEvent playableNode)
            {
                if (hitsoundNode is ControlEvent controlNode &&
                    controlNode.ControlEventType != ControlEventType.Balance &&
                    controlNode.ControlEventType != ControlEventType.None &&
                    !filters.DisableSliderTicksAndSlides)
                {
                    playbackList.Add(controlNode);
                }

                continue;
            }

            switch (playableNode.Layer)
            {
                case SampleLayer.Primary:
                    keepSecondary = null;
                    keyList.Add(playableNode);
                    break;
                case SampleLayer.Secondary:
                    // Decide at the first edge so reverses stay ahead of later ticks and loop stops.
                    keepSecondary ??= tailBehavior switch
                    {
                        SliderTailPlaybackBehavior.Normal => true,
                        SliderTailPlaybackBehavior.KeepReverse => HasAnotherEdge(i, playableNode.Guid),
                        _ => false
                    };
                    if (keepSecondary.Value) playbackList.Add(playableNode);
                    break;
                case SampleLayer.Effects:
                    if (!filters.DisableSliderTicksAndSlides)
                        playbackList.Add(playableNode);
                    break;
                case SampleLayer.Sampling:
                    if (!filters.DisableStoryboardSamples)
                        playbackList.Add(playableNode);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }

        bool HasAnotherEdge(int index, Guid firstEdge)
        {
            for (int i = index + 1; i < nodeList.Count; i++)
            {
                if (nodeList[i] is not SampleEvent sample) continue;
                if (sample.Layer == SampleLayer.Primary) break;
                if (sample.Layer == SampleLayer.Secondary && sample.Guid != firstEdge) return true;
            }

            return false;
        }
    }

    private void ProcessTimeBasedQueue<T>(List<PlaybackInfo> buffer, Queue<T> queue, int playTime)
        where T : PlaybackEvent
    {
        while (queue.TryPeek(out var node))
        {
            if (playTime < node.Offset)
            {
                // 时间未到
                break;
            }

            bool mustDispatchControlSignal = node is ControlEvent
            {
                ControlEventType: ControlEventType.LoopStop or ControlEventType.Volume or ControlEventType.Balance
            };

            // LoopStop/Volume/Balance 是控制信号，绝不能因为延迟或缓存未命中被丢弃
            if (mustDispatchControlSignal)
            {
                buffer.Add(new PlaybackInfo(null, node));
            }

            // 其他事件仍遵循延迟容忍窗口（高倍速 DT 下按倍率等比缩放谱面时间窗口）
            else if (playTime < node.Offset + EffectiveLatencyToleranceMs())
            {
                if (node is SampleEvent sample)
                    PlayOrDefer(buffer, sample, playTime);
                else if (_gameplayAudioService.TryGetAudioByNode(node, out var cachedSound))
                    buffer.Add(new PlaybackInfo(cachedSound, node));
            }

            queue.Dequeue();
        }
    }

    private void PlayOrDefer(List<PlaybackInfo> buffer, SampleEvent sample, int playTime)
    {
        if (_gameplayAudioService.TryGetAudioByNode(sample, out var sound))
            buffer.Add(new PlaybackInfo(sound, sample));
        else
            _pendingSamples.Add((sample, playTime, Stopwatch.GetTimestamp()));
    }

    private void RetryPendingSamples(List<PlaybackInfo> buffer, int playTime)
    {
        var beatmapCacheWaitMs = (int)Math.Ceiling(CacheWaitMs * GetRateScale());
        // Only one-shots can be retried safely. Never block a later hit or a loop stop.
        for (int i = 0; i < _pendingSamples.Count;)
        {
            var (sample, requested, timestamp) = _pendingSamples[i];
            if (playTime - requested <= beatmapCacheWaitMs && Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds <= CacheWaitMs)
            {
                if (!_gameplayAudioService.TryGetAudioByNode(sample, out var sound))
                {
                    i++;
                    continue;
                }

                buffer.Add(new PlaybackInfo(sound, sample));
            }
            else
            {
                _logger.LogDebug("Hitsound cache miss at {Offset} ms: {Filename}", sample.Offset, sample.Filename);
            }

            _pendingSamples.RemoveAt(i);
        }
    }
}

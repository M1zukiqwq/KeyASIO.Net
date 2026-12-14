using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Sync.Events;
using KeyAsio.Sync.Sources;

namespace KeyAsio.Sync;

public class SyncSessionContext
{
    public ValueChangedAsyncEventHandler<int>? OnComboChanged;
    public ValueChangedAsyncEventHandler<Mods>? OnPlayModsChanged;
    public ValueChangedAsyncEventHandler<OsuMemoryStatus>? OnStatusChanged;
    public ValueChangedAsyncEventHandler<BeatmapIdentifier>? OnBeatmapChanged;

    private readonly AppSettings _appSettings;

    private long _anchorTick; // 锚点 Tick
    private int _anchorTime; // 锚点时间 (ms)
    private double _playbackRate = 1.0;
    private double? _explicitPlaybackRate;
    private bool? _explicitAdjustPitch;
    private bool? _explicitAudioPaused;
    private static readonly double s_tickToMs = 1000.0 / Stopwatch.Frequency;

    // 音频同步与防倒退
    private int _lastReturnedPlayTime = int.MinValue;

    private long _frozenStartTick; // 冻结检测
    private bool _isFrozen;
    private const int FrozenTimeoutMs = 200; // 冻结超时阈值

    public SyncSessionContext(AppSettings appSettings)
    {
        _appSettings = appSettings;
        ClientType = GameClientType.Stable; // 默认值

        _anchorTick = Stopwatch.GetTimestamp();
    }

    public GameClientType ClientType { get; set; }
    public bool IsConnected => ProcessId > 0 && OsuStatus is not (OsuMemoryStatus.NotRunning or OsuMemoryStatus.Unknown);
    public bool IsStarted
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }
    public bool IsReplay { get; set; }

    /// <summary>
    /// 音频是否处于暂停/冻结状态。
    /// 当数据源提供显式暂停状态（如 osu!lazer）时优先使用显式状态；否则回退到 PlayTime 单调性保护逻辑。
    /// </summary>
    public bool IsAudioPaused => _explicitAudioPaused ?? _isFrozen;

    public bool? ExplicitAudioPaused
    {
        get => _explicitAudioPaused;
        set
        {
            if (_explicitAudioPaused == value) return;
            var wasPaused = _explicitAudioPaused == true;
            _explicitAudioPaused = value;
            if (wasPaused && value != true)
            {
                // Resuming from explicit pause: reset anchor timestamp so no time jumps across the pause gap.
                _anchorTick = Stopwatch.GetTimestamp();
                _isFrozen = false;
            }
        }
    }

    public double PlaybackRate => _playbackRate;
    public bool AdjustPitch { get; private set; }

    public int ProcessId { get; set; } = -1;

    public string? Username
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (!string.IsNullOrEmpty(value))
            {
                _appSettings.Logging.PlayerBase64 = EncodeUtils.GetBase64String(value, Encoding.ASCII);
            }
        }
    }

    public Mods PlayMods
    {
        get;
        set
        {
            if (field == value) return;
            var oldValue = field;
            field = value;

            UpdatePlaybackRateFromMods(value);
            OnPlayModsChanged?.Invoke(oldValue, value);
        }
    }

    /// <summary>
    /// Sets an explicit playback rate and pitch-adjustment flag (used by osu!lazer custom DT/HT/NC/TimeRamp mods).
    /// Passing <see langword="null"/> reverts to deriving rate from <see cref="PlayMods"/> (osu!stable behavior).
    /// </summary>
    public void SetPlaybackRate(double? explicitRate, bool? explicitAdjustPitch = null)
    {
        _explicitPlaybackRate = explicitRate;
        _explicitAdjustPitch = explicitAdjustPitch;

        var targetRate = explicitRate.HasValue && double.IsFinite(explicitRate.Value) && explicitRate.Value > 0.05
            ? Math.Clamp(explicitRate.Value, 0.25, 4.0)
            : DeriveRateFromMods(PlayMods);

        AdjustPitch = explicitAdjustPitch ?? DeriveAdjustPitchFromMods(PlayMods);
        ApplyPlaybackRate(targetRate);
    }

    private void UpdatePlaybackRateFromMods(Mods mods)
    {
        if (_explicitAdjustPitch == null)
            AdjustPitch = DeriveAdjustPitchFromMods(mods);

        if (_explicitPlaybackRate != null)
            return;

        ApplyPlaybackRate(DeriveRateFromMods(mods));
    }

    private static double DeriveRateFromMods(Mods mods)
    {
        if (mods != Mods.Unknown && (mods.HasFlag(Mods.DoubleTime) || mods.HasFlag(Mods.Nightcore)))
            return 1.5;
        if (mods != Mods.Unknown && mods.HasFlag(Mods.HalfTime))
            return 0.75;
        return 1.0;
    }

    private static bool DeriveAdjustPitchFromMods(Mods mods)
        => mods != Mods.Unknown && mods.HasFlag(Mods.Nightcore);

    private void ApplyPlaybackRate(double newRate)
    {
        var oldRate = _playbackRate;
        if (Math.Abs(oldRate - newRate) <= 0.001)
        {
            _playbackRate = newRate;
            return;
        }

        // 倍率改变时，先用旧倍率算出当前预测位置，再以新倍率重新锚定以保证时间连续性
        int currentPredictedTime = CalculatePredictedTime();
        _playbackRate = newRate;

        _anchorTick = Stopwatch.GetTimestamp();
        _anchorTime = currentPredictedTime;
        _lastReturnedPlayTime = currentPredictedTime;
        _isFrozen = false;
    }

    /// <summary>
    /// 根据当前状态计算预测时间。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CalculatePredictedTime()
    {
        if (OsuStatus is OsuMemoryStatus.NotRunning or OsuMemoryStatus.Unknown || _explicitAudioPaused == true)
        {
            return _anchorTime;
        }

        double effectiveRate = OsuStatus == OsuMemoryStatus.Playing ? _playbackRate : 1.0;

        long currentTick = Stopwatch.GetTimestamp();
        double elapsedRealMs = (currentTick - _anchorTick) * s_tickToMs;

        // 限制最大预测范围（例如防止暂停后恢复时的瞬间飞跃），这里取 500ms 作为安全上限
        // 如果是正常游玩，BaseMemoryTime 会频繁更新，不会超过这个值
        const int realMs = 100;
        if (elapsedRealMs > realMs) elapsedRealMs = realMs;

        double interpolatedMs = elapsedRealMs * effectiveRate;
        return _anchorTime + (int)interpolatedMs;
    }

    public int PlayTime
    {
        get
        {
            // 1. 获取纯计算的目标时间
            int targetTime = CalculatePredictedTime();

            // 2. 音频同步关键：单调性与跳跃保护
            if (targetTime < _lastReturnedPlayTime)
            {
                int backwardAmount = _lastReturnedPlayTime - targetTime;

                // Case A: 大幅度倒退 (> 100ms) -> 视为 Seek 或 Retry
                if (backwardAmount > 100)
                {
                    _lastReturnedPlayTime = targetTime;
                    _isFrozen = false;
                }
                // Case B: 微小倒退 -> 启动/维持冻结逻辑
                else
                {
                    var currentTick = Stopwatch.GetTimestamp();

                    if (!_isFrozen)
                    {
                        // 刚开始倒退，进入冻结
                        _isFrozen = true;
                        _frozenStartTick = currentTick;
                    }
                    else
                    {
                        // 已经冻结，检查是否超时
                        double frozenDuration = (currentTick - _frozenStartTick) * s_tickToMs;
                        if (frozenDuration > FrozenTimeoutMs)
                        {
                            // 超时：强制同步（可能是游戏真的卡顿后回退了）
                            _lastReturnedPlayTime = targetTime;
                            _isFrozen = false;
                        }
                    }

                    // 冻结期间，返回旧值
                    return _lastReturnedPlayTime;
                }
            }
            else
            {
                // 正常前进
                _lastReturnedPlayTime = targetTime;
                _isFrozen = false;
            }

            return _lastReturnedPlayTime;
        }
    }

    public int BaseMemoryTime
    {
        get => _anchorTime;
        set
        {
            var currentTick = Stopwatch.GetTimestamp();
            var oldValue = _anchorTime;

            // 1. 极小抖动过滤 (内存读取误差)
            if (value < oldValue && oldValue - value < 5) return;

            // 2. 只有值真正改变才处理
            if (value != oldValue)
            {
                int predicted = CalculatePredictedTime();

                // 动态阈值：DT 模式下允许更大的预测误差
                double dynamicThreshold = 50 * Math.Max(1.0, _playbackRate);

                // 检测是否发生了“大跳跃”（Seek / Retry）
                // 如果内存读到的新值和我们预测的值差距过大，说明预测失效，需要硬同步
                if (Math.Abs(value - predicted) > dynamicThreshold)
                {
                    // 允许跳跃，重置单调性保护
                    _lastReturnedPlayTime = int.MinValue;
                    _isFrozen = false;
                }

                _anchorTime = value;
                _anchorTick = currentTick;
            }

            LastUpdateTimestamp = currentTick;
        }
    }

    public int Combo
    {
        get;
        set
        {
            if (field == value) return;
            var oldValue = field;
            field = value;
            OnComboChanged?.Invoke(oldValue, value);
        }
    }

    public double BeatmapOffset { get; set; }
    public int Score { get; set; }
    public SyncStatistics Statistics { get; set; } = SyncStatistics.Empty;
    public SyncHitErrors HitErrors { get; set; } = SyncHitErrors.Empty;
    public IBeatmapResourceCatalog? BeatmapResourceCatalog { get; set; }

    public OsuMemoryStatus OsuStatus
    {
        get;
        set
        {
            if (field == value) return;
            var oldValue = field;
            field = value;

            // 状态切换时，重置所有保护逻辑，允许时间跳变
            _lastReturnedPlayTime = int.MinValue;
            _isFrozen = false;

            if (value != OsuMemoryStatus.Playing)
            {
                Statistics = SyncStatistics.Empty;
                HitErrors = SyncHitErrors.Empty;
                if (value is OsuMemoryStatus.NotRunning or OsuMemoryStatus.Unknown)
                {
                    _explicitAudioPaused = null;
                }
            }

            // 重置锚点
            _anchorTick = Stopwatch.GetTimestamp();

            OnStatusChanged?.Invoke(oldValue, value);
        }
    } = OsuMemoryStatus.Unknown;

    public string SyncedStatusText => OsuStatus is OsuMemoryStatus.NotRunning or OsuMemoryStatus.Unknown
        ? "OFFLINE"
        : "SYNCED";

    public BeatmapIdentifier Beatmap
    {
        get;
        set
        {
            if (field == value) return;
            var oldValue = field;
            field = value;
            OnBeatmapChanged?.Invoke(oldValue, value);
        }
    }

    public long LastUpdateTimestamp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get;
        private set;
    }
}

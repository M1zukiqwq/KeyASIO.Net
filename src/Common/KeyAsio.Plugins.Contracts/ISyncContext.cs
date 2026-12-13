namespace KeyAsio.Plugins.Contracts;

public interface ISyncContext
{
    /// <summary>
    /// Current play time (ms)
    /// </summary>
    int PlayTime { get; }

    /// <summary>
    /// User-defined audio offset for the current beatmap (ms).
    /// </summary>
    double BeatmapOffset { get; }

    /// <summary>
    /// Whether started (Gameplay session active)
    /// </summary>
    bool IsStarted { get; }

    /// <summary>
    /// Current game state
    /// </summary>
    SyncOsuStatus OsuStatus { get; }

    /// <summary>
    /// Timestamp of last update (Ticks)
    /// </summary>
    long LastUpdateTimestamp { get; }

    /// <summary>
    /// Current mods (Bitmask)
    /// </summary>
    int PlayMods { get; }

    /// <summary>
    /// Gameplay judgement statistics.
    /// </summary>
    SyncStatistics Statistics { get; }

    /// <summary>
    /// Latest hit error stream update.
    /// </summary>
    SyncHitErrors HitErrors { get; }

    /// <summary>
    /// Current beatmap information
    /// </summary>
    SyncBeatmapInfo? Beatmap { get; }

    /// <summary>
    /// Whether audio is paused/frozen (predicted time is in micro-regression protection).
    /// </summary>
    bool IsAudioPaused { get; }

    /// <summary>
    /// Active playback speed multiplier (e.g. 1.0 normal, 1.5 DT, 0.75 HT, or osu!lazer custom rate).
    /// </summary>
    double PlaybackRate => 1.0;

    /// <summary>
    /// Whether playback pitch shifts proportionally with <see cref="PlaybackRate"/> (e.g. NC, DC, or lazer DT/HT with pitch adjustment enabled).
    /// </summary>
    bool AdjustPitch => false;
}

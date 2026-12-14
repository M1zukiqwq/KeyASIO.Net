using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;

namespace KeyAsio.Application.Services;

public enum PresetMode { Fast, Extreme }

public sealed class PresetManager(AppSettings settings)
{
    public readonly record struct Values(
        LimiterType Limiter,
        BalanceMode Balance,
        int StableGeneral,
        int StableTiming,
        int LazerGeneral,
        int LazerTiming)
    {
        public Values(LimiterType limiter, BalanceMode balance, int general, int timing)
            : this(
                limiter,
                balance,
                general,
                timing,
                Math.Max(AppSettingsSyncLazer.MinimumGeneralScanIntervalMs, general),
                timing)
        {
        }
    }

    public Values Current => new(
        settings.Sync.Playback.LimiterType,
        settings.Sync.Playback.BalanceMode,
        settings.Sync.Stable.GeneralScanInterval,
        settings.Sync.Stable.TimingScanInterval,
        settings.Sync.Lazer.GeneralScanInterval,
        settings.Sync.Lazer.TimingScanInterval);

    public static Values For(PresetMode mode) => mode switch
    {
        PresetMode.Fast => new(LimiterType.Peak, BalanceMode.ProMixFocus, 50, 2),
        PresetMode.Extreme => new(LimiterType.Off, BalanceMode.Off, 50, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public PresetMode? GetCurrentPresetMode()
    {
        var current = Current;
        foreach (var mode in Enum.GetValues<PresetMode>())
            if (For(mode) == current) return mode;
        return null;
    }

    public void Apply(Values values)
    {
        settings.Sync.Playback.LimiterType = values.Limiter;
        settings.Sync.Playback.BalanceMode = values.Balance;
        settings.Sync.Stable.GeneralScanInterval = values.StableGeneral;
        settings.Sync.Stable.TimingScanInterval = values.StableTiming;
        settings.Sync.Lazer.GeneralScanInterval = Math.Max(
            AppSettingsSyncLazer.MinimumGeneralScanIntervalMs,
            values.LazerGeneral);
        settings.Sync.Lazer.TimingScanInterval = values.LazerTiming;
    }
}

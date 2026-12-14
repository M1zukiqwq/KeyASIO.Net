using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;

namespace KeyAsio.Application.Services;

public enum PresetMode { Fast, Extreme }

public sealed class PresetManager(AppSettings settings)
{
    public readonly record struct Values(LimiterType Limiter, BalanceMode Balance, int General, int Timing);

    public Values Current => new(settings.Sync.Playback.LimiterType, settings.Sync.Playback.BalanceMode,
        settings.Sync.Scanning.GeneralScanInterval, settings.Sync.Scanning.TimingScanInterval);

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
        settings.Sync.Scanning.GeneralScanInterval = values.General;
        settings.Sync.Scanning.TimingScanInterval = values.Timing;
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio;
using Milki.Extensions.Configuration.Converters;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace KeyAsio.Configuration.Serialization;

public partial class MyYamlConfigurationConverter : YamlConfigurationConverter
{
    private static readonly string[] s_newYamlTokens = ["input", "paths", "audio", "logging", "performance", "sync"];

    private static readonly IDeserializer s_appSettingsDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .IgnoreFields()
        .WithTypeConverter(new BindKeysConverter())
        .Build();

    private static readonly ISerializer s_appSettingsSerializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithEmissionPhaseObjectGraphVisitor(args => new DescriptionCommentsObjectGraphVisitor(args.InnerVisitor))
        .DisableAliases()
        .IgnoreFields()
        .WithTypeConverter(new BindKeysConverter())
        .Build();

    [GeneratedRegex(@"(?im)^(\s*balanceMode\s*:\s*)[""']?MidSide[""']?(\s*(?:#.*)?)$")]
    private static partial Regex MidSideRegex();

    [GeneratedRegex(@"(?im)^(\s*balanceMode\s*:\s*)[""']?BinauralMix[""']?(\s*(?:#.*)?)$")]
    private static partial Regex BinauralMixRegex();

    [GeneratedRegex(@"(?im)^(\s*balanceMode\s*:\s*)[""']?CrossMix[""']?(\s*(?:#.*)?)$")]
    private static partial Regex CrossMixRegex();

    [GeneratedRegex(@"(?im)^(\s*limiterType\s*:\s*)[""']?Polynomial[""']?(\s*(?:#.*)?)$")]
    private static partial Regex PolynomialRegex();

    [GeneratedRegex(@"(?im)^(\s*limiterType\s*:\s*)[""']?Master[""']?(\s*(?:#.*)?)$")]
    private static partial Regex MasterRegex();

    private MyYamlConfigurationConverter()
    {
    }

    public static MyYamlConfigurationConverter Instance { get; } = new();

    protected override void ConfigSerializeBuilder(SerializerBuilder builder)
    {
        base.ConfigSerializeBuilder(builder);
        builder.WithTypeConverter(new BindKeysConverter());
    }

    protected override void ConfigDeserializeBuilder(DeserializerBuilder builder)
    {
        base.ConfigDeserializeBuilder(builder);
        builder.WithTypeConverter(new BindKeysConverter());
    }

    public override object DeserializeSettings(string content,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type type)
    {
        if (type == typeof(AppSettings))
        {
            // Migrate renamed and removed balance modes so existing user settings remain valid.
            content = MidSideRegex().Replace(content, "$1ProMixFocus$2");
            content = BinauralMixRegex().Replace(content, "$1LinearStereoPan$2");
            content = CrossMixRegex().Replace(content, "$1ConstantPower$2");
            content = PolynomialRegex().Replace(content, "$1Soft$2");
            content = MasterRegex().Replace(content, "$1Peak$2");

            if (!content.StartsWith("default:") && !LooksLikeNewYaml(content))
            {
                return ToYaml((LegacyAppSettings)base.DeserializeSettings(content, typeof(LegacyAppSettings)));
            }

            var settings = s_appSettingsDeserializer.Deserialize<AppSettings>(content) ?? new AppSettings();
            MigrateV4ClientSettings(settings, content);
            NormalizeClientIntervals(settings);
            return settings;
        }

        return base.DeserializeSettings(content, type);
    }

    private static void MigrateV4ClientSettings(AppSettings settings, string content)
    {
#pragma warning disable CS0618
        var legacyPaths = settings.Paths;
        var legacyScanning = settings.Sync.Scanning;
#pragma warning restore CS0618

        var hasStableSection = HasNestedYamlKey(content, "sync", "stable");
        var hasLazerSection = HasNestedYamlKey(content, "sync", "lazer");
        var hasLegacyScanning = HasNestedYamlKey(content, "sync", "scanning");
        var legacyPath = legacyPaths.OsuFolderPath;

        if (!hasStableSection)
        {
            if (!string.IsNullOrWhiteSpace(legacyPath) &&
                !IsLikelyLazerExecutableDirectory(legacyPath, legacyPaths.ClientType))
            {
                settings.Sync.Stable.InstallDirectory = legacyPath;
            }

            if (!string.IsNullOrWhiteSpace(legacyPaths.SelectedSkinNameStable))
            {
                settings.Sync.Stable.SelectedSkinName = legacyPaths.SelectedSkinNameStable;
            }

            settings.Sync.Stable.AllowAutoLoadSkins = legacyPaths.AllowAutoLoadSkins;

            if (hasLegacyScanning)
            {
                settings.Sync.Stable.GeneralScanInterval = legacyScanning.GeneralScanInterval;
                settings.Sync.Stable.TimingScanInterval = legacyScanning.TimingScanInterval;
            }
        }

        if (!hasLazerSection)
        {
            if (!string.IsNullOrWhiteSpace(legacyPath) &&
                IsLikelyLazerExecutableDirectory(legacyPath, legacyPaths.ClientType))
            {
                settings.Sync.Lazer.ExecutableDirectory = legacyPath;
            }

            if (!string.IsNullOrWhiteSpace(legacyPaths.SelectedSkinNameLazer))
            {
                settings.Sync.Lazer.SelectedSkinId = legacyPaths.SelectedSkinNameLazer;
            }

            settings.Sync.Lazer.AllowAutoLoadSkins = legacyPaths.AllowAutoLoadSkins;

            if (hasLegacyScanning)
            {
                settings.Sync.Lazer.GeneralScanInterval = Math.Max(
                    AppSettingsSyncLazer.MinimumGeneralScanIntervalMs,
                    legacyScanning.GeneralScanInterval);
                settings.Sync.Lazer.TimingScanInterval = legacyScanning.TimingScanInterval;
            }
        }
    }

    private static void NormalizeClientIntervals(AppSettings settings)
    {
        settings.Sync.Stable.GeneralScanInterval = Math.Clamp(settings.Sync.Stable.GeneralScanInterval, 1, 1000);
        settings.Sync.Stable.TimingScanInterval = Math.Clamp(settings.Sync.Stable.TimingScanInterval, 1, 1000);
        settings.Sync.Lazer.GeneralScanInterval = Math.Clamp(
            settings.Sync.Lazer.GeneralScanInterval,
            AppSettingsSyncLazer.MinimumGeneralScanIntervalMs,
            1000);
        settings.Sync.Lazer.TimingScanInterval = Math.Clamp(settings.Sync.Lazer.TimingScanInterval, 1, 1000);
    }

    private static bool IsLikelyLazerExecutableDirectory(string path, GameClientType legacyClientType)
    {
        if (File.Exists(Path.Combine(path, "osu.Game.Resources.dll")))
            return true;

        if (File.Exists(Path.Combine(path, "osu!gameplay.dll")))
            return false;

        if (path.Contains("osulazer", StringComparison.OrdinalIgnoreCase))
            return true;

        return legacyClientType == GameClientType.Lazer;
    }

    private static bool HasNestedYamlKey(string content, string parentKey, string childKey)
    {
        using var sr = new StringReader(content);
        string? line;
        bool inParent = false;
        int parentIndent = -1;

        while ((line = sr.ReadLine()) != null)
        {
            var span = line.AsSpan();
            int indent = 0;
            while (indent < span.Length && span[indent] == ' ') indent++;
            var trimmed = span[indent..];
            if (trimmed.IsEmpty || trimmed[0] == '#') continue;

            if (!inParent)
            {
                if (indent == 0 && IsMappingKey(trimmed, parentKey))
                {
                    inParent = true;
                    parentIndent = indent;
                }
                continue;
            }

            if (indent <= parentIndent)
            {
                inParent = indent == 0 && IsMappingKey(trimmed, parentKey);
                parentIndent = inParent ? indent : -1;
                continue;
            }

            if (IsMappingKey(trimmed, childKey))
                return true;
        }

        return false;
    }

    private static bool IsMappingKey(ReadOnlySpan<char> trimmed, string key)
    {
        return trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase) &&
               trimmed.Length > key.Length &&
               trimmed[key.Length] == ':';
    }

    private static bool LooksLikeNewYaml(string content)
    {
        using var sr = new StringReader(content);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var span = line.AsSpan().TrimStart();
            foreach (var t in s_newYamlTokens)
            {
                if (span.StartsWith(t, StringComparison.OrdinalIgnoreCase))
                {
                    var idx = span.IndexOf(':');
                    if (idx == t.Length) return true;
                }
            }
        }
        return false;
    }

    public override string SerializeSettings(object obj)
    {
        if (obj is AppSettings yamlModel)
        {
            return s_appSettingsSerializer.Serialize(yamlModel);
        }

        return base.SerializeSettings(obj);
    }

    private static AppSettings ToYaml(LegacyAppSettings s)
    {
        var generalInterval = Math.Clamp(s.RealtimeOptions.GeneralScanInterval, 1, 1000);
        var timingInterval = Math.Clamp(s.RealtimeOptions.TimingScanInterval, 1, 1000);
        return new AppSettings
        {
            Input = new AppSettingsInput
            {
                UseRawInput = s.UseRawInput,
                OsuKeys = s.Keys
            },
            Audio = new AppSettingsAudio
            {
                SampleRate = s.SampleRate,
                PlaybackDevice = s.Device,
                MasterVolume = (int)s.Volume,
                MusicVolume = s.RealtimeOptions.MusicTrackVolume,
                EffectVolume = s.RealtimeOptions.EffectTrackVolume
            },
            Logging = new AppSettingsLogging
            {
                EnableDebugConsole = s.Debugging,
                EnableErrorReporting = s.SendLogsToDeveloperConfirmed ? s.SendLogsToDeveloper : null,
                PlayerBase64 = s.PlayerBase64
            },
            Performance = new AppSettingsPerformance
            {
            },
            Sync = new AppSettingsSync
            {
                EnableSync = s.RealtimeOptions.RealtimeMode,
                EnableMixSync = s.RealtimeOptions.EnableMusicFunctions,
                Playback = new AppSettingsSyncPlayback
                {
                    TailPlaybackBehavior = s.RealtimeOptions.SliderTailPlaybackBehavior,
                    NightcoreBeats = s.RealtimeOptions.ForceNightcoreBeats,
                    LimiterType = s.EnableLimiter ? LimiterType.Peak : LimiterType.Off,
                    BalanceFactor = s.RealtimeOptions.BalanceFactor,
                },
                Filters = new AppSettingsSyncFilters
                {
                    DisableBeatmapHitsounds = s.RealtimeOptions.IgnoreBeatmapHitsound,
                    DisableStoryboardSamples = s.RealtimeOptions.IgnoreStoryboardSamples,
                    DisableSliderTicksAndSlides = s.RealtimeOptions.IgnoreSliderTicksAndSlides,
                    DisableComboBreakSfx = s.RealtimeOptions.IgnoreComboBreak,
                    IgnoreLineVolumes = s.RealtimeOptions.IgnoreLineVolumes
                },
                Stable = new AppSettingsSyncStable
                {
                    InstallDirectory = s.OsuFolder,
                    SelectedSkinName = string.IsNullOrWhiteSpace(s.SelectedSkin) ? null : s.SelectedSkin,
                    GeneralScanInterval = generalInterval,
                    TimingScanInterval = timingInterval
                },
                Lazer = new AppSettingsSyncLazer
                {
                    GeneralScanInterval = Math.Max(AppSettingsSyncLazer.MinimumGeneralScanIntervalMs, generalInterval),
                    TimingScanInterval = timingInterval
                }
            }
        };
    }

    private static LegacyAppSettings FromYaml(AppSettings y)
    {
        var s = new LegacyAppSettings();
        if (y.Input != null)
        {
            s.UseRawInput = y.Input.UseRawInput;
            if (y.Input.OsuKeys != null) s.Keys = y.Input.OsuKeys.ToList();
        }
        if (y.Audio != null)
        {
            s.SampleRate = y.Audio.SampleRate;
            s.Device = y.Audio.PlaybackDevice;
            s.Volume = y.Audio.MasterVolume;
            s.RealtimeOptions.MusicTrackVolume = y.Audio.MusicVolume;
            s.RealtimeOptions.EffectTrackVolume = y.Audio.EffectVolume;
        }
        if (y.Logging != null)
        {
            s.Debugging = y.Logging.EnableDebugConsole;
            s.SendLogsToDeveloper = y.Logging.EnableErrorReporting ?? true;
            s.SendLogsToDeveloperConfirmed = y.Logging.EnableErrorReporting.HasValue;
            s.PlayerBase64 = y.Logging.PlayerBase64 ?? "";
        }
        if (y.Performance != null)
        {
        }
        if (y.Sync != null)
        {
            s.RealtimeOptions.RealtimeMode = y.Sync.EnableSync;
            s.OsuFolder = y.Sync.Stable.InstallDirectory;
            s.SelectedSkin = y.Sync.Stable.SelectedSkinName ?? s.SelectedSkin;
            s.RealtimeOptions.GeneralScanInterval = y.Sync.Stable.GeneralScanInterval;
            s.RealtimeOptions.TimingScanInterval = y.Sync.Stable.TimingScanInterval;
            if (y.Sync.Playback != null)
            {
                s.RealtimeOptions.SliderTailPlaybackBehavior = y.Sync.Playback.TailPlaybackBehavior;
                s.RealtimeOptions.ForceNightcoreBeats = y.Sync.Playback.NightcoreBeats;
                s.EnableLimiter = y.Sync.Playback.LimiterType != LimiterType.Off;
                s.RealtimeOptions.BalanceFactor = y.Sync.Playback.BalanceFactor;
                s.RealtimeOptions.EnableMusicFunctions = y.Sync.EnableMixSync;
            }
            if (y.Sync.Filters != null)
            {
                s.RealtimeOptions.IgnoreBeatmapHitsound = y.Sync.Filters.DisableBeatmapHitsounds;
                s.RealtimeOptions.IgnoreStoryboardSamples = y.Sync.Filters.DisableStoryboardSamples;
                s.RealtimeOptions.IgnoreSliderTicksAndSlides = y.Sync.Filters.DisableSliderTicksAndSlides;
                s.RealtimeOptions.IgnoreComboBreak = y.Sync.Filters.DisableComboBreakSfx;
                s.RealtimeOptions.IgnoreLineVolumes = y.Sync.Filters.IgnoreLineVolumes;
            }
        }
        return s;
    }
}

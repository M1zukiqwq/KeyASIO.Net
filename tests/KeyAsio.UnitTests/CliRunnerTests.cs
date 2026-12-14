using System.Text.Json;
using KeyAsio.Application;
using KeyAsio.Application.Models;
using KeyAsio.Application.Services;
using KeyAsio.Cli;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Sync;
using KeyAsio.Sync.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Milki.Extensions.MouseKeyHook;
using Moq;

namespace KeyAsio.UnitTests;

public sealed class CliRunnerTests
{
    [Fact]
    public void JsonLoader_RoundTripFromExporter_PreservesAllSettings()
    {
        var original = new AppSettings
        {
            General = new AppSettingsGeneral
            {
                AllowMultipleInstance = true,
                Language = "zh-Hans",
                Theme = AppTheme.Dark,
                IsFirstRun = false
            },
            Input = new AppSettingsInput
            {
                UseRawInput = false,
                OsuKeys = [HookKeys.A, HookKeys.S],
                TaikoKeys = [HookKeys.D, HookKeys.F, HookKeys.J, HookKeys.K],
                CatchKeys = [HookKeys.Shift, HookKeys.Left, HookKeys.Right]
            },
            Audio = new AppSettingsAudio
            {
                SampleRate = 96000,
                PlaybackDevice = new DeviceDescription
                {
                    WavePlayerType = WavePlayerType.ASIO,
                    DeviceId = "Focusrite USB ASIO",
                    FriendlyName = "Focusrite USB ASIO",
                    Latency = 4,
                    ForceASIOBufferSize = 128,
                    IsExclusive = true
                },
                MasterVolume = 135,
                MusicVolume = 90,
                EffectVolume = 110,
                EnableExtendedVolume = true
            },
            Logging = new AppSettingsLogging
            {
                EnableDebugConsole = true,
                EnableErrorReporting = false,
                PlayerBase64 = "UGxheWVyMQ=="
            },
            Performance = new AppSettingsPerformance
            {
                EnableAvx512 = false,
                EnableMmcss = false
            },
            Sync = new AppSettingsSync
            {
                EnableSync = true,
                EnableMixSync = true,
                EnableRtssMonitoring = true,
                PreferredClient = GameClientType.Stable,
                KeyOnlySkinSource = KeyOnlySkinSource.Lazer,
                Playback = new AppSettingsSyncPlayback
                {
                    TailPlaybackBehavior = SliderTailPlaybackBehavior.KeepReverse,
                    NightcoreBeats = true,
                    LimiterType = LimiterType.Soft,
                    BalanceMode = BalanceMode.ConstantPower,
                    BalanceFactor = 0.45f
                },
                Filters = new AppSettingsSyncFilters
                {
                    DisableBeatmapHitsounds = true,
                    DisableStoryboardSamples = true,
                    DisableSliderTicksAndSlides = false,
                    DisableComboBreakSfx = true,
                    IgnoreLineVolumes = true
                },
                Stable = new AppSettingsSyncStable
                {
                    Enabled = true,
                    InstallDirectory = @"C:\Games\osu!",
                    AllowAutoLoadSkins = true,
                    SelectedSkinName = "中文皮肤",
                    GeneralScanInterval = 20,
                    TimingScanInterval = 1
                },
                Lazer = new AppSettingsSyncLazer
                {
                    Enabled = false,
                    DataDirectory = @"C:\Lazer\Data",
                    ExecutableDirectory = @"C:\Lazer\App",
                    AllowAutoLoadSkins = true,
                    SelectedSkinId = "{lazer-argon}",
                    GeneralScanInterval = 15,
                    TimingScanInterval = 3,
                    OverrideGameplaySettings = true,
                    HasCustomGameplayValues = true,
                    EnableMixSync = false,
                    TailPlaybackBehavior = SliderTailPlaybackBehavior.Ignore,
                    NightcoreBeats = false,
                    Filters = new AppSettingsSyncFilters
                    {
                        DisableBeatmapHitsounds = false,
                        DisableStoryboardSamples = true,
                        DisableSliderTicksAndSlides = true,
                        DisableComboBreakSfx = false,
                        IgnoreLineVolumes = false
                    }
                }
            }
        };

        var json = AppSettingsJsonExporter.Serialize(original);
        var loaded = AppSettingsJsonLoader.Deserialize(json);

        Assert.Equal(original.General.AllowMultipleInstance, loaded.General.AllowMultipleInstance);
        Assert.Equal(original.General.Language, loaded.General.Language);
        Assert.Equal(original.General.Theme, loaded.General.Theme);
        Assert.Equal(original.General.IsFirstRun, loaded.General.IsFirstRun);

        Assert.Equal(original.Input.UseRawInput, loaded.Input.UseRawInput);
        Assert.Equal(original.Input.OsuKeys, loaded.Input.OsuKeys);
        Assert.Equal(original.Input.TaikoKeys, loaded.Input.TaikoKeys);
        Assert.Equal(original.Input.CatchKeys, loaded.Input.CatchKeys);
        Assert.Equal(HookKeys.OemSemicolon, loaded.Input.ManiaKeys[8][7]);

        Assert.NotNull(loaded.Audio.PlaybackDevice);
        Assert.Equal(original.Audio.SampleRate, loaded.Audio.SampleRate);
        Assert.Equal(original.Audio.PlaybackDevice.WavePlayerType, loaded.Audio.PlaybackDevice.WavePlayerType);
        Assert.Equal(original.Audio.PlaybackDevice.DeviceId, loaded.Audio.PlaybackDevice.DeviceId);
        Assert.Equal(original.Audio.PlaybackDevice.Latency, loaded.Audio.PlaybackDevice.Latency);
        Assert.Equal(original.Audio.PlaybackDevice.ForceASIOBufferSize, loaded.Audio.PlaybackDevice.ForceASIOBufferSize);
        Assert.Equal(original.Audio.PlaybackDevice.IsExclusive, loaded.Audio.PlaybackDevice.IsExclusive);
        Assert.Equal(original.Audio.MasterVolume, loaded.Audio.MasterVolume);
        Assert.Equal(original.Audio.MusicVolume, loaded.Audio.MusicVolume);
        Assert.Equal(original.Audio.EffectVolume, loaded.Audio.EffectVolume);
        Assert.Equal(original.Audio.EnableExtendedVolume, loaded.Audio.EnableExtendedVolume);

        Assert.Equal(original.Logging.PlayerBase64, loaded.Logging.PlayerBase64);
        Assert.Equal(original.Performance.EnableAvx512, loaded.Performance.EnableAvx512);
        Assert.Equal(original.Performance.EnableMmcss, loaded.Performance.EnableMmcss);

        Assert.Equal(original.Sync.EnableSync, loaded.Sync.EnableSync);
        Assert.Equal(original.Sync.EnableMixSync, loaded.Sync.EnableMixSync);
        Assert.Equal(original.Sync.EnableRtssMonitoring, loaded.Sync.EnableRtssMonitoring);
        Assert.Equal(original.Sync.PreferredClient, loaded.Sync.PreferredClient);
        Assert.Equal(original.Sync.KeyOnlySkinSource, loaded.Sync.KeyOnlySkinSource);
        Assert.Equal(original.Sync.Playback.LimiterType, loaded.Sync.Playback.LimiterType);
        Assert.Equal(original.Sync.Playback.BalanceMode, loaded.Sync.Playback.BalanceMode);
        Assert.Equal(original.Sync.Playback.BalanceFactor, loaded.Sync.Playback.BalanceFactor);
        Assert.Equal(original.Sync.Playback.TailPlaybackBehavior, loaded.Sync.Playback.TailPlaybackBehavior);
        Assert.Equal(original.Sync.Stable.SelectedSkinName, loaded.Sync.Stable.SelectedSkinName);
        Assert.Equal(original.Sync.Lazer.OverrideGameplaySettings, loaded.Sync.Lazer.OverrideGameplaySettings);
        Assert.Equal(original.Sync.Lazer.Filters.DisableSliderTicksAndSlides, loaded.Sync.Lazer.Filters.DisableSliderTicksAndSlides);
    }

    [Fact]
    public void JsonLoader_SupportsCommentsTrailingCommasPartialConfigAndClampsRanges()
    {
        const string json = """
            {
              // Partial hand-edited JSON config
              "audio": {
                "sampleRate": 48000,
                "masterVolume": 200,
                "musicVolume": -10,
                "effectVolume": 140,
                "enableExtendedVolume": false,
              },
              "sync": {
                "stable": {
                  "generalScanInterval": 0,
                  "timingScanInterval": 5000,
                },
                "lazer": {
                  "generalScanInterval": 2,
                  "timingScanInterval": 0,
                },
              },
            }
            """;

        var loaded = AppSettingsJsonLoader.Deserialize(json);

        Assert.Equal(48000, loaded.Audio.SampleRate);
        Assert.Equal(100, loaded.Audio.MasterVolume);
        Assert.Equal(0, loaded.Audio.MusicVolume);
        Assert.Equal(100, loaded.Audio.EffectVolume);
        Assert.Equal(1, loaded.Sync.Stable.GeneralScanInterval);
        Assert.Equal(1000, loaded.Sync.Stable.TimingScanInterval);
        Assert.Equal(AppSettingsSyncLazer.MinimumGeneralScanIntervalMs, loaded.Sync.Lazer.GeneralScanInterval);
        Assert.Equal(1, loaded.Sync.Lazer.TimingScanInterval);
        Assert.True(loaded.Input.UseRawInput);
        Assert.Equal([HookKeys.Z, HookKeys.X], loaded.Input.OsuKeys);
    }

    [Fact]
    public void JsonLoader_InvalidInputsThrowExpectedExceptions()
    {
        Assert.Throws<InvalidDataException>(() => AppSettingsJsonLoader.Deserialize(""));
        Assert.Throws<InvalidDataException>(() => AppSettingsJsonLoader.Deserialize("null"));
        Assert.Throws<JsonException>(() => AppSettingsJsonLoader.Deserialize("{ invalid json"));
        Assert.Throws<FileNotFoundException>(() =>
            AppSettingsJsonLoader.LoadFromFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json")));
    }

    [Fact]
    public void CliOptions_TryParse_HandlesAllFlagsAndErrors()
    {
        Assert.True(CliOptions.TryParse([], out var defaults, out var err));
        Assert.Null(err);
        Assert.Equal(CliOptions.DefaultConfigPath, defaults.ConfigPath);
        Assert.False(defaults.ValidateOnly);
        Assert.False(defaults.DisablePlugins);
        Assert.False(defaults.AllowMultipleInstances);
        Assert.Equal(LogLevel.Information, defaults.LogLevel);

        Assert.True(CliOptions.TryParse(
            ["-c", "my.json", "--validate", "--no-plugins", "--allow-multiple", "--log-level=Trace"],
            out var custom, out err));
        Assert.Null(err);
        Assert.Equal("my.json", custom.ConfigPath);
        Assert.True(custom.ValidateOnly);
        Assert.True(custom.DisablePlugins);
        Assert.True(custom.AllowMultipleInstances);
        Assert.Equal(LogLevel.Trace, custom.LogLevel);

        Assert.True(CliOptions.TryParse(["custom.json", "-v"], out var positional, out err));
        Assert.Null(err);
        Assert.Equal("custom.json", positional.ConfigPath);
        Assert.Equal(LogLevel.Debug, positional.LogLevel);

        Assert.True(CliOptions.TryParse(["--help"], out var help, out err));
        Assert.True(help.ShowHelp);

        Assert.True(CliOptions.TryParse(["--version"], out var version, out err));
        Assert.True(version.ShowVersion);

        Assert.False(CliOptions.TryParse(["--unknown"], out _, out err));
        Assert.Contains("Unknown option", err);

        Assert.False(CliOptions.TryParse(["-c"], out _, out err));
        Assert.Contains("Missing value", err);

        Assert.False(CliOptions.TryParse(["a.json", "b.json"], out _, out err));
        Assert.Contains("Multiple configuration", err);

        Assert.False(CliOptions.TryParse(["--log-level", "Nope"], out _, out err));
        Assert.Contains("Invalid log level", err);
    }

    [Fact]
    public async Task HeadlessEngineHostedService_StartsSubsystemsAndStopsCleanly()
    {
        var originalAvx = SimdAudioConverter.EnableAvx512;
        var originalBalanceAvx = ProfessionalBalanceProvider.EnableAvx512;
        try
        {
            var device = new DeviceDescription
            {
                WavePlayerType = WavePlayerType.WASAPI,
                DeviceId = "test-wasapi",
                FriendlyName = "Test Speakers",
                Latency = 10
            };

            var settings = new AppSettings
            {
                Input = new AppSettingsInput
                {
                    UseRawInput = true,
                    OsuKeys = [HookKeys.Z, HookKeys.X],
                    TaikoKeys = [],
                    CatchKeys = [],
                    ManiaKeys = new()
                },
                Audio = new AppSettingsAudio
                {
                    SampleRate = 48000,
                    PlaybackDevice = device,
                    MasterVolume = 80,
                    MusicVolume = 60,
                    EffectVolume = 90
                },
                Performance = new AppSettingsPerformance
                {
                    EnableAvx512 = false
                },
                Sync = new AppSettingsSync
                {
                    EnableSync = false,
                    EnableRtssMonitoring = false,
                    Playback = new AppSettingsSyncPlayback
                    {
                        LimiterType = LimiterType.Soft
                    },
                    Stable = new AppSettingsSyncStable { Enabled = false },
                    Lazer = new AppSettingsSyncLazer { Enabled = false }
                }
            };

            var playback = new PlaybackEngineHarness(null, 48000);
            playback.Engine.SetupProperty(x => x.MainVolume);
            playback.Engine.SetupProperty(x => x.MusicVolume);
            playback.Engine.SetupProperty(x => x.EffectVolume);
            playback.Engine.SetupProperty(x => x.LimiterType);

            var hookMock = new Mock<IKeyboardHook>();
            hookMock.Setup(h => h.RegisterKey(It.IsAny<HookKeys>(), It.IsAny<KeyboardCallback>(), It.IsAny<bool>()))
                .Returns(() => Guid.NewGuid());
            hookMock.Setup(h => h.RegisterHotkey(It.IsAny<HookModifierKeys>(), It.IsAny<HookKeys>(), It.IsAny<KeyboardCallback>()))
                .Returns(() => Guid.NewGuid());

            var plugins = new Mock<IPluginManager>();
            plugins.Setup(p => p.GetAllPlugins()).Returns([]);

            var options = new CliOptions { ConfigPath = "test.json", DisablePlugins = false };

            await using var provider = new ServiceCollection()
                .AddLogging()
                .AddAudioModule()
                .AddSyncModule()
                .AddApplicationModule()
                .AddCliModule(options)
                .AddSingleton(settings)
                .AddSingleton(playback.Engine.Object)
                .AddSingleton(Mock.Of<IAudioDeviceManager>())
                .AddSingleton(plugins.Object)
                .AddSingleton<KeyboardBindingInitializer>(sp => new FakeHookKeyboardBindingInitializer(
                    sp.GetRequiredService<ILogger<KeyboardBindingInitializer>>(),
                    sp.GetRequiredService<AppSettings>(),
                    sp.GetRequiredService<AudioCacheManager>(),
                    sp.GetRequiredService<IPlaybackEngine>(),
                    sp.GetRequiredService<GameplaySessionManager>(),
                    sp.GetRequiredService<SfxPlaybackService>(),
                    sp.GetRequiredService<SkinManager>(),
                    sp.GetRequiredService<ApplicationState>(),
                    hookMock.Object))
                .BuildServiceProvider();

            var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<HeadlessEngineHostedService>());
            await hostedService.StartAsync(TestContext.Current.CancellationToken);

            Assert.False(SimdAudioConverter.EnableAvx512);
            Assert.False(ProfessionalBalanceProvider.EnableAvx512);
            Assert.Equal(0.8f, playback.Engine.Object.MainVolume, precision: 3);
            Assert.Equal(0.6f, playback.Engine.Object.MusicVolume, precision: 3);
            Assert.Equal(0.9f, playback.Engine.Object.EffectVolume, precision: 3);
            Assert.Equal(LimiterType.Soft, playback.Engine.Object.LimiterType);
            Assert.Equal("test-wasapi", playback.Engine.Object.CurrentDeviceDescription?.DeviceId);

            hookMock.Verify(h => h.RegisterKey(HookKeys.Z, It.IsAny<KeyboardCallback>(), It.IsAny<bool>()), Times.Once);
            hookMock.Verify(h => h.RegisterKey(HookKeys.X, It.IsAny<KeyboardCallback>(), It.IsAny<bool>()), Times.Once);
            plugins.Verify(p => p.LoadPlugins(It.IsAny<string>(), "KeyAsio.Plugins.*.dll", SearchOption.TopDirectoryOnly), Times.Once);
            plugins.Verify(p => p.InitializePlugins(), Times.Once);
            plugins.Verify(p => p.StartupPlugins(), Times.Once);

            await hostedService.StopAsync(TestContext.Current.CancellationToken);

            hookMock.Verify(h => h.TryUnregister(It.IsAny<Guid>()), Times.AtLeast(2));
            hookMock.Verify(h => h.Dispose(), Times.Once);
            Assert.Null(playback.Engine.Object.CurrentDevice);
        }
        finally
        {
            SimdAudioConverter.EnableAvx512 = originalAvx;
            ProfessionalBalanceProvider.EnableAvx512 = originalBalanceAvx;
        }
    }

    [Fact]
    public async Task HeadlessEngineHostedService_WhenAudioStartFails_ThrowsAndCleansUpHook()
    {
        var device = new DeviceDescription
        {
            WavePlayerType = WavePlayerType.ASIO,
            DeviceId = "Offline ASIO"
        };

        var settings = new AppSettings
        {
            Input = new AppSettingsInput
            {
                OsuKeys = [HookKeys.Z],
                TaikoKeys = [],
                CatchKeys = [],
                ManiaKeys = new()
            },
            Audio = new AppSettingsAudio
            {
                SampleRate = 48000,
                PlaybackDevice = device
            },
            Sync = new AppSettingsSync
            {
                EnableSync = false,
                Stable = new AppSettingsSyncStable { Enabled = false },
                Lazer = new AppSettingsSyncLazer { Enabled = false }
            }
        };

        var playback = new PlaybackEngineHarness(null, 48000);
        playback.Engine.SetupProperty(x => x.MainVolume);
        playback.Engine.SetupProperty(x => x.MusicVolume);
        playback.Engine.SetupProperty(x => x.EffectVolume);
        playback.Engine.SetupProperty(x => x.LimiterType);
        playback.StartFailure = _ => new InvalidOperationException("ASIO driver offline");

        var hookMock = new Mock<IKeyboardHook>();
        hookMock.Setup(h => h.RegisterKey(It.IsAny<HookKeys>(), It.IsAny<KeyboardCallback>(), It.IsAny<bool>()))
            .Returns(() => Guid.NewGuid());
        hookMock.Setup(h => h.RegisterHotkey(It.IsAny<HookModifierKeys>(), It.IsAny<HookKeys>(), It.IsAny<KeyboardCallback>()))
            .Returns(() => Guid.NewGuid());

        var plugins = new Mock<IPluginManager>();
        plugins.Setup(p => p.GetAllPlugins()).Returns([]);

        var options = new CliOptions { ConfigPath = "test.json", DisablePlugins = true };

        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddAudioModule()
            .AddSyncModule()
            .AddApplicationModule()
            .AddCliModule(options)
            .AddSingleton(settings)
            .AddSingleton(playback.Engine.Object)
            .AddSingleton(Mock.Of<IAudioDeviceManager>())
            .AddSingleton(plugins.Object)
            .AddSingleton<KeyboardBindingInitializer>(sp => new FakeHookKeyboardBindingInitializer(
                sp.GetRequiredService<ILogger<KeyboardBindingInitializer>>(),
                sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<AudioCacheManager>(),
                sp.GetRequiredService<IPlaybackEngine>(),
                sp.GetRequiredService<GameplaySessionManager>(),
                sp.GetRequiredService<SfxPlaybackService>(),
                sp.GetRequiredService<SkinManager>(),
                sp.GetRequiredService<ApplicationState>(),
                hookMock.Object))
            .BuildServiceProvider();

        var hostedService = Assert.Single(provider.GetServices<IHostedService>().OfType<HeadlessEngineHostedService>());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            hostedService.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal("ASIO driver offline", ex.Message);
        hookMock.Verify(h => h.Dispose(), Times.Once);
        plugins.Verify(p => p.LoadPlugins(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SearchOption>()), Times.Never);
    }

    private sealed class FakeHookKeyboardBindingInitializer(
        ILogger<KeyboardBindingInitializer> logger,
        AppSettings appSettings,
        AudioCacheManager audioCacheManager,
        IPlaybackEngine playbackEngine,
        GameplaySessionManager gameplaySessionManager,
        SfxPlaybackService sfxPlaybackService,
        SkinManager skinManager,
        ApplicationState sharedViewModel,
        IKeyboardHook hook)
        : KeyboardBindingInitializer(
            logger,
            appSettings,
            audioCacheManager,
            playbackEngine,
            gameplaySessionManager,
            sfxPlaybackService,
            skinManager,
            sharedViewModel)
    {
        protected override IKeyboardHook CreateKeyboardHook(bool useRawInput) => hook;
    }
}

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KeyAsio.Application;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Models;
using KeyAsio.Application.Plugins;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Services;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.Sources;
using KeyAsio.ViewModels;
using KeyAsio.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace KeyAsio.UnitTests;

public sealed class ClientSeparationTests
{
    private static readonly DeviceDescription Wasapi = new()
        { WavePlayerType = WavePlayerType.WASAPI, DeviceId = "A", FriendlyName = "Speakers", Latency = 10 };
    private static readonly DeviceDescription Asio = new()
        { WavePlayerType = WavePlayerType.ASIO, DeviceId = "B", FriendlyName = "Interface" };

    private sealed class TestHost : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
        public readonly AppSettings Settings = new();
        public readonly PlaybackEngineHarness Playback = new(Wasapi, 48000);
        public readonly Mock<IAudioDeviceManager> Devices = new();
        public readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory();
        public string FileName => Path.Combine(Directory.FullName, "appsettings.yaml");
        public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

        public TestHost()
        {
            Settings.Audio.PlaybackDevice = Wasapi;
            Devices.Setup(d => d.GetCachedAvailableDevicesAsync()).ReturnsAsync([Wasapi, Asio]);
            Playback.Engine.SetupProperty(x => x.MainVolume);
            Playback.Engine.SetupProperty(x => x.MusicVolume);
            Playback.Engine.SetupProperty(x => x.EffectVolume);
            Playback.Engine.SetupProperty(x => x.LimiterType);

            var plugins = new Mock<IPluginManager>();
            plugins.Setup(p => p.GetAllPlugins()).Returns([]);

            _provider = new ServiceCollection()
                .AddLogging()
                .AddAudioModule()
                .AddSyncModule()
                .AddApplicationModule()
                .AddGuiModule()
                .AddSingleton(Settings)
                .AddSingleton<IAppSettingsPersistence>(new AppSettingsPersistence(Settings, FileName))
                .AddSingleton(Devices.Object)
                .AddSingleton(Playback.Engine.Object)
                .AddSingleton(plugins.Object)
                .AddSingleton(Mock.Of<IWizardTestSoundService>())
                .AddSingleton(Mock.Of<IGameplayAudioCache>())
                .BuildServiceProvider();

            Get<SettingsManager>();
        }

        public AppSettings ReadDisk() => (AppSettings)MyYamlConfigurationConverter.Instance
            .DeserializeSettings(File.ReadAllText(FileName), typeof(AppSettings));

        public void Dispose()
        {
            Get<ClientDialogs>().Close();
            _provider.Dispose();
            LocalizationService.Instance.ApplyCulture(_culture);
            Directory.Delete(true);
        }
    }

    [Fact]
    public void LegacyV4Yaml_MigratesStablePathSkinsAndIntervalsAndOmitsObsoleteSectionsOnSave()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var stableDir = Path.Combine(tempDir.FullName, "osu-stable");
            Directory.CreateDirectory(stableDir);
            File.WriteAllText(Path.Combine(stableDir, "osu!gameplay.dll"), "");

            var oldYaml = $$"""
                paths:
                  osuFolderPath: "{{stableDir.Replace("\\", "\\\\")}}"
                  selectedSkinNameStable: MyStableSkin
                  selectedSkinNameLazer: "{lazer-argon}"
                  allowAutoLoadSkins: true
                  clientType: Stable
                sync:
                  enableSync: true
                  enableMixSync: true
                  scanning:
                    generalScanInterval: 4
                    timingScanInterval: 1
                """;

            var settings = (AppSettings)MyYamlConfigurationConverter.Instance
                .DeserializeSettings(oldYaml, typeof(AppSettings));

            Assert.Equal(stableDir, settings.Sync.Stable.InstallDirectory);
            Assert.Equal("MyStableSkin", settings.Sync.Stable.SelectedSkinName);
            Assert.True(settings.Sync.Stable.AllowAutoLoadSkins);
            Assert.Equal(4, settings.Sync.Stable.GeneralScanInterval);
            Assert.Equal(1, settings.Sync.Stable.TimingScanInterval);

            Assert.True(string.IsNullOrEmpty(settings.Sync.Lazer.ExecutableDirectory));
            Assert.Equal("{lazer-argon}", settings.Sync.Lazer.SelectedSkinId);
            Assert.True(settings.Sync.Lazer.AllowAutoLoadSkins);
            Assert.Equal(10, settings.Sync.Lazer.GeneralScanInterval); // Clamped to minimum 10ms
            Assert.Equal(1, settings.Sync.Lazer.TimingScanInterval);

            var serialized = MyYamlConfigurationConverter.Instance.SerializeSettings(settings);
            Assert.DoesNotContain("\npaths:", serialized);
            Assert.DoesNotContain("\n  scanning:", serialized);
            Assert.Contains("stable:", serialized);
            Assert.Contains("lazer:", serialized);
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [Fact]
    public void LegacyV4Yaml_MigratesLazerExecutablePathWithoutPollutingStable()
    {
        var tempDir = Directory.CreateTempSubdirectory();
        try
        {
            var lazerDir = Path.Combine(tempDir.FullName, "osulazer", "current");
            Directory.CreateDirectory(lazerDir);
            File.WriteAllText(Path.Combine(lazerDir, "osu.Game.Resources.dll"), "");

            var oldYaml = $"""
                paths:
                  osuFolderPath: "{lazerDir.Replace("\\", "\\\\")}"
                  clientType: Lazer
                sync:
                  enableSync: true
                """;

            var settings = (AppSettings)MyYamlConfigurationConverter.Instance
                .DeserializeSettings(oldYaml, typeof(AppSettings));

            Assert.Equal(lazerDir, settings.Sync.Lazer.ExecutableDirectory);
            Assert.True(string.IsNullOrEmpty(settings.Sync.Stable.InstallDirectory));
        }
        finally
        {
            tempDir.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task LazerOverrideSwitch_CopiesSharedOnFirstEnableAndIsolatesLazerFromStable()
    {
        using var host = new TestHost();
        host.Settings.Sync.EnableMixSync = true;
        host.Settings.Sync.Playback.TailPlaybackBehavior = SliderTailPlaybackBehavior.KeepReverse;
        host.Settings.Sync.Playback.NightcoreBeats = true;
        host.Settings.Sync.Filters.DisableBeatmapHitsounds = true;
        host.Settings.Sync.Filters.IgnoreLineVolumes = true;

        var syncVm = host.Get<SyncModeViewModel>();
        var page = new SyncModePage { DataContext = syncVm };
        var window = new Window { Content = page, Width = 820, Height = 700 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(syncVm.IsStableTabSelected);
            Assert.False(syncVm.LazerOverrideGameplaySettings);

            // While override is OFF, Lazer reads shared settings
            Assert.Equal(SliderTailPlaybackBehavior.KeepReverse,
                host.Settings.Sync.GetEffectiveTailPlaybackBehavior(GameClientType.Lazer));
            Assert.True(host.Settings.Sync.GetEffectiveFilters(GameClientType.Lazer).DisableBeatmapHitsounds);
            Assert.True(host.Settings.Sync.GetEffectiveMixSync(GameClientType.Lazer));

            // Switch to Lazer tab and enable override
            syncVm.SelectClientTabCommand.Execute(GameClientType.Lazer);
            Dispatcher.UIThread.RunJobs();
            Assert.True(syncVm.IsLazerTabSelected);

            var sharedBanner = page.FindControl<Border>("LazerSharedBanner")!;
            var overrideForm = page.FindControl<StackPanel>("LazerOverrideForm")!;
            Assert.True(sharedBanner.IsVisible);
            Assert.False(overrideForm.IsVisible);

            syncVm.LazerOverrideGameplaySettings = true;
            Dispatcher.UIThread.RunJobs();

            Assert.False(sharedBanner.IsVisible);
            Assert.True(overrideForm.IsVisible);
            // First enable inherits current shared values
            Assert.True(host.Settings.Sync.Lazer.EnableMixSync);
            Assert.Equal(SliderTailPlaybackBehavior.KeepReverse, host.Settings.Sync.Lazer.TailPlaybackBehavior);
            Assert.True(host.Settings.Sync.Lazer.NightcoreBeats);
            Assert.True(host.Settings.Sync.Lazer.Filters.DisableBeatmapHitsounds);

            // Mutating Lazer overrides must not affect Stable
            host.Settings.Sync.Lazer.TailPlaybackBehavior = SliderTailPlaybackBehavior.Ignore;
            host.Settings.Sync.Lazer.EnableMixSync = false;
            host.Settings.Sync.Lazer.Filters.DisableBeatmapHitsounds = false;

            Assert.Equal(SliderTailPlaybackBehavior.KeepReverse,
                host.Settings.Sync.GetEffectiveTailPlaybackBehavior(GameClientType.Stable));
            Assert.Equal(SliderTailPlaybackBehavior.Ignore,
                host.Settings.Sync.GetEffectiveTailPlaybackBehavior(GameClientType.Lazer));
            Assert.True(host.Settings.Sync.GetEffectiveMixSync(GameClientType.Stable));
            Assert.False(host.Settings.Sync.GetEffectiveMixSync(GameClientType.Lazer));

            // Turning override off falls back to shared without destroying Lazer's customized values
            syncVm.LazerOverrideGameplaySettings = false;
            Assert.Equal(SliderTailPlaybackBehavior.KeepReverse,
                host.Settings.Sync.GetEffectiveTailPlaybackBehavior(GameClientType.Lazer));

            // Re-enabling restores Lazer's custom values instead of overwriting them
            syncVm.LazerOverrideGameplaySettings = true;
            Assert.Equal(SliderTailPlaybackBehavior.Ignore,
                host.Settings.Sync.GetEffectiveTailPlaybackBehavior(GameClientType.Lazer));

            // Explicit sync-from-shared copies shared values back into Lazer
            syncVm.CopySharedSettingsToLazerCommand.Execute(null);
            Assert.Equal(SliderTailPlaybackBehavior.KeepReverse, host.Settings.Sync.Lazer.TailPlaybackBehavior);
            Assert.True(host.Settings.Sync.Lazer.EnableMixSync);

            Assert.True(await host.Get<SettingsManager>().FlushAsync());
            Assert.True(host.ReadDisk().Sync.Lazer.OverrideGameplaySettings);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task OfflineLazerSkinsRemainIndependentFromStableAndKeepBuiltinsWhenAutoLoadOff()
    {
        using var host = new TestHost();
        host.Settings.Sync.Stable.AllowAutoLoadSkins = false;
        host.Settings.Sync.Lazer.AllowAutoLoadSkins = false;

        var skinManager = host.Get<SkinManager>();
        var state = host.Get<ApplicationState>();

        await skinManager.ReloadSkinsAsync(GameClientType.Lazer);
        // Wait briefly for the sequential skin worker to publish built-in skins
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (state.LazerSkins.Count < 6 && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }

        Assert.Contains(state.LazerSkins, s => s.Folder == "{lazer-argon}");
        Assert.Contains(state.LazerSkins, s => s.Folder == "{lazer-triangles}");
        Assert.Contains(state.LazerSkins, s => s.Folder == "{lazer-classic}");

        var argon = state.LazerSkins.First(s => s.Folder == "{lazer-argon}");
        state.SelectedLazerSkin = argon;
        Assert.Equal("{lazer-argon}", host.Settings.Sync.Lazer.SelectedSkinId);
        Assert.Null(host.Settings.Sync.Stable.SelectedSkinName);

        var stableCustom = new SkinDescription("MyStableSkin", "D:\\osu!\\Skins\\MyStableSkin", "MyStableSkin", null);
        await skinManager.PublishSkinListAsync([SkinDescription.Internal, stableCustom], GameClientType.Stable, CancellationToken.None);
        state.SelectedStableSkin = stableCustom;

        Assert.Equal("MyStableSkin", host.Settings.Sync.Stable.SelectedSkinName);
        Assert.Equal("{lazer-argon}", host.Settings.Sync.Lazer.SelectedSkinId);
        Assert.Same(argon, state.SelectedLazerSkin);
    }

    [AvaloniaFact]
    public async Task AudioProcessingChangesOnAudioEnginePage_DoNotTriggerUnsavedAudioDeviceChanges()
    {
        using var host = new TestHost();
        var vm = host.Get<AudioSettingsViewModel>();
        await vm.Initialization;

        Assert.False(vm.HasUnsavedAudioChanges);

        vm.AudioProcessing.LimiterType = LimiterType.Soft;
        vm.AudioProcessing.BalanceMode = BalanceMode.ConstantPower;
        vm.AudioProcessing.BalanceFactor = 0.65f;

        Assert.False(vm.HasUnsavedAudioChanges);
        Assert.Equal(LimiterType.Soft, host.Playback.Engine.Object.LimiterType);
        Assert.True(await host.Get<SettingsManager>().FlushAsync());
        Assert.Equal(LimiterType.Soft, host.ReadDisk().Sync.Playback.LimiterType);
    }

    [AvaloniaFact]
    public async Task SettingsPageClientButtons_NavigateToSyncPageWithMatchingTab()
    {
        using var host = new TestHost();
        var nav = host.Get<NavigationService>();
        var syncVm = host.Get<SyncModeViewModel>();
        var settingsVm = host.Get<SettingsPageViewModel>();

        await settingsVm.ConfigureLazerCommand.ExecuteAsync(null);
        Assert.Equal(PageId.Sync, nav.CurrentPage);
        Assert.Equal(GameClientType.Lazer, syncVm.SelectedClientTab);

        await settingsVm.ConfigureStableCommand.ExecuteAsync(null);
        Assert.Equal(PageId.Sync, nav.CurrentPage);
        Assert.Equal(GameClientType.Stable, syncVm.SelectedClientTab);
    }

    [Fact]
    public async Task Coordinator_HonorsPreferredClientAndPerClientEnableFlags()
    {
        var settings = new AppSettings();
        var context = new SyncSessionContext(settings);
        var stable = new FakeSource(GameClientType.Stable, priority: 0, OsuMemoryStatus.NotRunning);
        var lazer = new FakeSource(GameClientType.Lazer, priority: 100, OsuMemoryStatus.Playing, pid: 200);
        var coordinator = new GameSyncSourceCoordinator(
            context,
            [stable, lazer],
            NullLogger<GameSyncSourceCoordinator>.Instance);

        // Even when PreferredClient is Stable, connected Lazer beats idle Stable
        coordinator.PreferredClient = GameClientType.Stable;
        coordinator.Start();
        Assert.Equal(GameClientType.Lazer, context.ClientType);
        Assert.Equal(200, context.ProcessId);

        // Once Stable connects, PreferredClient == Stable takes precedence
        stable.Publish(OsuMemoryStatus.Playing, pid: 100);
        Assert.Equal(GameClientType.Stable, context.ClientType);
        Assert.Equal(100, context.ProcessId);

        // Changing PreferredClient to Lazer switches immediately
        coordinator.PreferredClient = GameClientType.Lazer;
        Assert.Equal(GameClientType.Lazer, context.ClientType);
        Assert.Equal(200, context.ProcessId);

        // Disabling Lazer falls back to Stable
        await coordinator.SetClientEnabledAsync(GameClientType.Lazer, false);
        Assert.Equal(GameClientType.Stable, context.ClientType);
        Assert.Equal(100, context.ProcessId);
        Assert.False(lazer.IsRunning);
        Assert.True(stable.IsRunning);
    }

    [AvaloniaFact]
    public void DashboardAndPluginAdapter_TrackLazerStateAndOverrideMixSync()
    {
        using var host = new TestHost();
        var session = host.Get<SyncSessionContext>();
        var syncDisplay = host.Get<SyncDisplayViewModel>();
        var dashboard = host.Get<DashboardViewModel>();
        var pluginSettings = host.Get<PluginSettingsAdapter>();

        host.Settings.Sync.EnableMixSync = true;
        host.Settings.Sync.Lazer.OverrideGameplaySettings = true;
        host.Settings.Sync.Lazer.EnableMixSync = false;

        session.ClientType = GameClientType.Lazer;
        session.ProcessId = 4567;
        session.OsuStatus = OsuMemoryStatus.Playing;
        session.SetPlaybackRate(1.28, explicitAdjustPitch: false);
        session.ExplicitAudioPaused = true;

        syncDisplay.SetActive(true);

        Assert.True(syncDisplay.IsLazerActive);
        Assert.Equal("osu!lazer", syncDisplay.ActiveClientDisplayName);
        Assert.Equal("osu!lazer · PID 4567", syncDisplay.SphereSubtitle);
        Assert.True(syncDisplay.ShowPlaybackRate);
        Assert.Equal("1.28×", syncDisplay.PlaybackRateText);
        Assert.True(syncDisplay.IsExplicitPaused);

        Assert.True(dashboard.IsLazerMixOverrideActive);
        Assert.False(dashboard.EffectiveMixSync);
        Assert.False(pluginSettings.MusicMixingEnabled);

        dashboard.EffectiveMixSync = true;
        Assert.True(host.Settings.Sync.Lazer.EnableMixSync);
        Assert.True(pluginSettings.MusicMixingEnabled);

        // Shared setting remains untouched when toggling Lazer override
        host.Settings.Sync.EnableMixSync = false;
        Assert.True(dashboard.EffectiveMixSync);
    }

    [AvaloniaFact]
    public async Task Wizard_SupportsLazerOnlySetupAndCommitsCleanly()
    {
        using var host = new TestHost();
        var lazerDataDir = Directory.CreateDirectory(Path.Combine(host.Directory.FullName, "lazer-data")).FullName;
        File.WriteAllText(Path.Combine(lazerDataDir, "client.realm"), "");

        host.Settings.Sync.Stable.Enabled = false;
        host.Settings.Sync.Stable.InstallDirectory = "";
        host.Settings.Sync.Lazer.Enabled = true;
        host.Settings.Sync.Lazer.DataDirectory = lazerDataDir;

        var wizard = host.Get<WizardViewModel>();
        try
        {
            await wizard.NextCommand.ExecuteAsync(null); // 0 -> 1
            await wizard.NextCommand.ExecuteAsync(null); // 1 -> 2
            Assert.Equal(2, wizard.StepIndex);
            Assert.False(wizard.ConfigureStable);
            Assert.True(wizard.ConfigureLazer);
            Assert.True(wizard.IsLazerDataValid);
            Assert.True(wizard.NextCommand.CanExecute(null));

            wizard.LazerAllowAutoLoadSkins = true;
            await wizard.NextCommand.ExecuteAsync(null); // 2 -> 3
            Assert.Equal(3, wizard.StepIndex);

            wizard.WizardAudioConfigViewModel.SelectModeCommand.Execute(WizardMode.Hardware);
            await wizard.NextCommand.ExecuteAsync(null);
            wizard.WizardAudioConfigViewModel.ConfirmSameDeviceAudioCommand.Execute(null);
            await wizard.NextCommand.ExecuteAsync(null); // 3 -> 4
            Assert.Equal(4, wizard.StepIndex);

            await wizard.NextCommand.ExecuteAsync(null); // finish
            var saved = host.ReadDisk();
            Assert.False(saved.Sync.Stable.Enabled);
            Assert.True(saved.Sync.Lazer.Enabled);
            Assert.Equal(lazerDataDir, saved.Sync.Lazer.DataDirectory);
            Assert.True(saved.Sync.Lazer.AllowAutoLoadSkins);
        }
        finally
        {
            await wizard.CloseAsync();
        }
    }

    [AvaloniaFact]
    public void LocalizationResourcesIncludeAllClientSeparationKeys()
    {
        string[] keys =
        [
            "Client_Stable",
            "Client_Lazer",
            "KeyOnlySkinSource_Label",
            "KeyOnlySkinSource_Internal",
            "KeyOnlySkinSource_Stable",
            "KeyOnlySkinSource_Lazer",
            "Sync_MasterControl",
            "Sync_EnableSync",
            "Sync_PreferredClient",
            "Sync_StableIntegration",
            "Sync_LazerIntegration",
            "Sync_LazerDataDirectory",
            "Sync_LazerExeDirectory",
            "Sync_LazerOverrideTitle",
            "Sync_LazerUsingSharedNotice",
            "Sync_EditSharedSettings",
            "Sync_CopyFromShared",
            "Audio_RealtimeApplied",
            "Settings_GameIntegration",
            "Settings_Configure",
            "Wizard_ConnectSubtitle"
        ];

        var original = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var cultureName in new[] { "en-US", "zh-Hans", "ja-JP" })
            {
                LocalizationService.Instance.ApplyCulture(new CultureInfo(cultureName));
                foreach (var key in keys)
                {
                    var text = LocalizationService.Instance[key];
                    Assert.False(string.IsNullOrWhiteSpace(text), $"Missing '{key}' for {cultureName}");
                    Assert.NotEqual(key, text);
                }
            }
        }
        finally
        {
            LocalizationService.Instance.ApplyCulture(original);
        }
    }

    private sealed class FakeSource : IGameSyncSource
    {
        private readonly GameSyncSnapshot _snapshot;

        public FakeSource(GameClientType clientType, int priority, OsuMemoryStatus status, int pid = 0)
        {
            ClientType = clientType;
            Priority = priority;
            _snapshot = new GameSyncSnapshot
            {
                ClientType = clientType,
                Status = status,
                ProcessId = pid
            };
        }

        public string Name => $"fake-{ClientType}";
        public GameClientType ClientType { get; }
        public int Priority { get; }
        public bool IsRunning { get; private set; }
        public bool IsAvailable => IsRunning;
        public GameSyncSnapshot CurrentSnapshot => _snapshot;

        public event Action<IGameSyncSource, bool>? AvailabilityChanged;
        public event Action<IGameSyncSource, GameSyncSnapshot>? SnapshotReceived;

        public void Start()
        {
            IsRunning = true;
            AvailabilityChanged?.Invoke(this, true);
        }

        public Task StopAsync()
        {
            IsRunning = false;
            _snapshot.ResetToNotRunning(ClientType);
            AvailabilityChanged?.Invoke(this, false);
            return Task.CompletedTask;
        }

        public void Publish(OsuMemoryStatus status, int pid)
        {
            _snapshot.Status = status;
            _snapshot.ProcessId = pid;
            SnapshotReceived?.Invoke(this, _snapshot);
        }
    }
}

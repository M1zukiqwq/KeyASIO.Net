using System.Globalization;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeyAsio.Application;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Models;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Core.Audio;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Services;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.ViewModels;
using KeyAsio.ViewModels.Dialogs;
using KeyAsio.Views;
using KeyAsio.Views.Dialogs;
using KeyAsio.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Milki.Extensions.MouseKeyHook;
using Moq;
using SukiUI.Controls;
using SukiUI.Dialogs;

namespace KeyAsio.UnitTests;

public sealed class ClientInteractionTests
{
    private static readonly DeviceDescription Wasapi = new()
        { WavePlayerType = WavePlayerType.WASAPI, DeviceId = "A", FriendlyName = "Speakers", Latency = 10 };
    private static readonly DeviceDescription Asio = new()
        { WavePlayerType = WavePlayerType.ASIO, DeviceId = "B", FriendlyName = "Interface" };

    // Use the production DI graph, views and dialog manager. No desktop lifetime, real drivers or game processes.
    private sealed class Client : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly CultureInfo _culture = CultureInfo.CurrentUICulture;
        public readonly AppSettings Settings = new();
        public readonly PlaybackEngineHarness Playback = new(Wasapi, 48000);
        public readonly Mock<IAudioDeviceManager> Devices = new();
        public readonly Mock<IWizardTestSoundService> TestSound = new();
        public readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory();
        public string FileName => Path.Combine(Directory.FullName, "appsettings.yaml");
        public ISukiDialog? Shown { get; private set; }
        public ISukiDialogManager Manager => Get<ISukiDialogManager>();
        public AudioSettingsViewModel Audio => Get<AudioSettingsViewModel>();
        public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

        public Client()
        {
            Settings.Audio.PlaybackDevice = Wasapi;
            Settings.Paths.OsuFolderPath = Directory.FullName;
            File.WriteAllText(Path.Combine(Directory.FullName, "osu!.exe"), "");
            Devices.Setup(d => d.GetCachedAvailableDevicesAsync()).ReturnsAsync([Wasapi, Asio]);
            Playback.Engine.SetupProperty(x => x.MainVolume);
            Playback.Engine.SetupProperty(x => x.MusicVolume);
            Playback.Engine.SetupProperty(x => x.EffectVolume);
            var plugins = new Mock<IPluginManager>();
            plugins.Setup(p => p.GetAllPlugins()).Returns([]);
            _provider = new ServiceCollection().AddLogging().AddAudioModule().AddSyncModule()
                .AddApplicationModule().AddGuiModule()
                .AddSingleton(Settings)
                .AddSingleton<IAppSettingsPersistence>(new AppSettingsPersistence(Settings, FileName))
                .AddSingleton(Devices.Object).AddSingleton(Playback.Engine.Object)
                .AddSingleton(plugins.Object).AddSingleton(TestSound.Object)
                .AddSingleton(Mock.Of<IGameplayAudioCache>())
                .BuildServiceProvider();
            Get<SettingsManager>();
            Manager.OnDialogShown += (_, e) => Shown = e.Dialog;
        }

        public void Click(int index)
        {
            var button = Assert.IsAssignableFrom<Button>(Shown!.ActionButtons[index]);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        public AppSettings Read() => (AppSettings)MyYamlConfigurationConverter.Instance
            .DeserializeSettings(File.ReadAllText(FileName), typeof(AppSettings));

        public void Dispose()
        {
            Get<ClientDialogs>().Close();
            _provider.Dispose();
            LocalizationService.Instance.ApplyCulture(_culture);
            Directory.Delete(true);
        }
    }

    [AvaloniaTheory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SkipPreservesConsentAndDoesNotApplyDraft(bool? consent, bool first)
    {
        using var c = new Client();
        c.Settings.Logging.EnableErrorReporting = consent;
        c.Settings.General.IsFirstRun = first;
        c.Get<IAppSettingsPersistence>().Save();
        var wizard = c.Get<WizardViewModel>();
        Assert.Equal(consent == true, wizard.EnableCrashReport);
        Assert.False(wizard.PreviousCommand.CanExecute(null));
        wizard.EnableCrashReport = consent != true;
        wizard.AllowAutoLoadSkins = true;
        wizard.PresetSelectionViewModel.SelectPreset(wizard.PresetSelectionViewModel.Presets.Last());
        wizard.SkipCommand.Execute(null);
        await wizard.CloseAsync();
        var saved = c.Read();
        Assert.Equal(consent, saved.Logging.EnableErrorReporting);
        Assert.False(saved.General.IsFirstRun);
        Assert.False(saved.Paths.AllowAutoLoadSkins);
        Assert.Equal(PresetMode.Fast, new PresetManager(saved).GetCurrentPresetMode());
        Assert.Empty(c.Playback.Events);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WizardPreviewIsCommittedOnlyOnFinish(bool finish)
    {
        using var c = new Client();
        c.Settings.Sync.EnableMixSync = true;
        Assert.True(await c.Get<SettingsManager>().FlushAsync());
        var wizard = c.Get<WizardViewModel>();
        var audio = c.Audio;
        var config = wizard.WizardAudioConfigViewModel;
        await wizard.NextCommand.ExecuteAsync(null);
        wizard.PresetSelectionViewModel.SelectPreset(wizard.PresetSelectionViewModel.Presets.Last());
        await wizard.NextCommand.ExecuteAsync(null);
        await wizard.NextCommand.ExecuteAsync(null);
        Assert.Equal(3, wizard.StepIndex);
        config.SelectModeCommand.Execute(WizardMode.Hardware);
        await wizard.NextCommand.ExecuteAsync(null);
        Assert.True(audio.Runtime.IsPreview);
        Assert.Equal("A", c.Read().Audio.PlaybackDevice?.DeviceId);
        Assert.True(c.Settings.Sync.EnableMixSync);
        Assert.False(c.Get<IPluginSettings>().MusicMixingEnabled);
        config.ConfirmSameDeviceAudioCommand.Execute(null);
        await wizard.NextCommand.ExecuteAsync(null);
        Assert.Equal(4, wizard.StepIndex);
        wizard.EnableCrashReport = true;
        if (finish) await wizard.NextCommand.ExecuteAsync(null);
        await wizard.CloseAsync();

        Assert.False(audio.Runtime.IsPreview);
        Assert.False(audio.HasUnsavedAudioChanges);
        var saved = c.Read();
        Assert.Equal(finish ? "B" : "A", saved.Audio.PlaybackDevice?.DeviceId);
        Assert.Equal(saved.Audio.PlaybackDevice?.DeviceId, audio.SelectedAudioDevice?.DeviceId);
        Assert.Equal(saved.Audio.PlaybackDevice?.DeviceId, audio.Runtime.ActiveDevice?.DeviceId);
        Assert.Equal(!finish, saved.Sync.EnableMixSync);
        Assert.Equal(!finish, c.Get<IPluginSettings>().MusicMixingEnabled);
        Assert.Equal(finish ? true : (bool?)null, saved.Logging.EnableErrorReporting);
        Assert.Equal(finish ? PresetMode.Extreme : PresetMode.Fast,
            c.Get<PresetSelectionDialogViewModel>().CurrentPresetMode);
        if (finish) Assert.Equal(["stop:A", "start:B"], c.Playback.Events);
        else Assert.Equal(["stop:A", "start:B", "stop:B", "start:A"], c.Playback.Events);
    }

    [AvaloniaFact]
    public async Task OccupiedAndExternallyDismissedDialogsAlwaysComplete()
    {
        using var c = new Client();
        var preferences = c.Get<SettingsPageViewModel>();
        Assert.True(c.Manager.CreateDialog().WithContent("busy").TryShow());
        await preferences.OpenWizard().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("busy", c.Shown!.Content);
        c.Manager.DismissDialog();
        var pending = preferences.OpenWizard();
        Assert.IsType<WizardDialogView>(c.Shown!.Content);
        Assert.False(pending.IsCompleted);
        c.Get<IPluginInteractionService>().DismissDialog();
        Dispatcher.UIThread.RunJobs();
        Assert.False(pending.IsCompleted);
        c.Manager.DismissDialog();
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(c.Get<ClientDialogs>().HasDialog);
    }

    [AvaloniaFact]
    public async Task NavigationWaitsForChoiceAndForSuccessfulApply()
    {
        using var c = new Client();
        var nav = c.Get<NavigationService>();
        Assert.True(await nav.RequestAsync(PageId.Audio));
        c.Audio.SelectedDriverType = WavePlayerType.ASIO;
        Assert.False(c.Audio.Runtime.IsAsio);
        Assert.False(c.Audio.Runtime.OpenAsioPanelCommand.CanExecute(null));
        c.Playback.StartFailure = d => d?.DeviceId == "B" ? new IOException("Busy") : null;
        var request = nav.RequestAsync(PageId.Settings);
        Assert.Equal(PageId.Audio, nav.CurrentPage);
        Assert.False(await nav.RequestAsync(PageId.Sync));
        c.Click(0);
        Assert.False(await request.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(c.Audio.HasUnsavedAudioChanges);
        Assert.Equal(PageId.Audio, nav.CurrentPage);
        Assert.True(c.Audio.Runtime.HasError);
        Assert.Equal(Wasapi, c.Audio.Runtime.ActiveDevice);
        request = nav.RequestAsync(PageId.Settings);
        c.Click(2);
        Assert.False(await request);
        request = nav.RequestAsync(PageId.Settings);
        c.Click(1);
        Assert.True(await request);
        Assert.False(c.Audio.HasUnsavedAudioChanges);
        Assert.Equal(PageId.Settings, nav.CurrentPage);
    }

    [AvaloniaFact]
    public async Task MenuAndPageStayOnAudioUntilLeaveIsConfirmed()
    {
        using var c = new Client();
        var window = c.Get<MainWindow>();
        var shell = Assert.IsType<MainWindowViewModel>(window.DataContext);
        var menu = window.FindControl<SukiSideMenu>("NavigationMenu")!;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Same(menu.Items[0], menu.SelectedItem);
            var page = Assert.IsType<SukiSideMenuItem>(menu.Items[2]);
            menu.SelectedItem = page;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PageId.Audio, shell.Navigation.CurrentPage);
            Assert.Same(c.Audio, Assert.IsType<AudioEnginePage>(page.PageContent).DataContext);
            c.Audio.SelectedDriverType = WavePlayerType.ASIO;
            menu.SelectedItem = menu.Items[3];
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.Dialogs.HasDialog);
            Assert.Same(page, menu.SelectedItem);
            Assert.Equal(PageId.Audio, shell.Navigation.CurrentPage);
            c.Click(2);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(page, menu.SelectedItem);
            Assert.True(c.Audio.HasUnsavedAudioChanges);
            c.Audio.DiscardAudioSettings();
            var wizard = shell.Preferences.OpenWizard();
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.Dialogs.HasDialog);
            window.Close();
            await wizard.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(shell.Dialogs.HasDialog);
            Assert.False(window.IsVisible);
        }
        finally
        {
            c.Get<ClientDialogs>().Close();
            c.Audio.DiscardAudioSettings();
            await shell.ExitApplicationCommand.ExecuteAsync(null);
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AudioPageTracksLanguageLatencyAndOfflineSelection()
    {
        using var c = new Client();
        var vm = c.Audio;
        var view = new AudioEnginePage { DataContext = vm };
        var host = new Window { Content = view, Width = 730, Height = 650 };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var bar = view.FindControl<InfoBar>("AudioInfoBar")!;
            LocalizationService.Instance.ApplyCulture(CultureInfo.GetCultureInfo("zh-CN"));
            var chinese = vm.InfoBarMessage;
            Assert.Equal(chinese, bar.Message);
            LocalizationService.Instance.ApplyCulture(CultureInfo.GetCultureInfo("en"));
            Assert.NotEqual(chinese, vm.InfoBarMessage);
            Assert.Equal(vm.InfoBarMessage, bar.Message);
            Assert.Equal(vm.InfoBarSeverity, bar.Severity);
            var latency = view.GetVisualDescendants().OfType<Slider>().Single(x => x.Maximum == 200);
            Assert.True(latency.IsSnapToTickEnabled);
            latency.SetCurrentValue(Slider.ValueProperty, 11d);
            Assert.Equal(11, vm.TargetBufferSize);
            Assert.True(vm.HasUnsavedAudioChanges);
            vm.DiscardAudioSettings();

            c.Devices.Setup(x => x.GetCachedAvailableDevicesAsync()).ReturnsAsync([Asio]);
            await vm.RefreshDevicesAsync(true);
            Assert.True(vm.IsOffline);
            Assert.Equal(Wasapi, vm.SelectedAudioDevice);
            Assert.False(vm.HasUnsavedAudioChanges);
            Assert.Equal(vm.InfoBarSeverity, bar.Severity);
            Assert.False(vm.ApplyAudioSettingsCommand.CanExecute(null));
            vm.SelectedDriverType = WavePlayerType.DirectSound;
            Assert.Null(vm.SelectedAudioDevice);
            Assert.False(await vm.ApplyAudioSettings());
            Assert.Equal(Wasapi, c.Settings.Audio.PlaybackDevice);
            vm.DiscardAudioSettings();
            Assert.False(vm.HasUnsavedAudioChanges);
            Assert.Equal(Wasapi, vm.SelectedAudioDevice);
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public async Task RefreshCannotOverwriteNewerDeviceListOrDraft()
    {
        using var c = new Client();
        var vm = c.Audio;
        vm.SelectedSampleRate = 44100;
        var delayed = new TaskCompletionSource<IReadOnlyList<DeviceDescription>>();
        c.Devices.SetupSequence(x => x.GetCachedAvailableDevicesAsync())
            .Returns(delayed.Task).ReturnsAsync([Wasapi]);
        var first = vm.RefreshDevicesAsync(true);
        await vm.RefreshDevicesAsync(true);
        delayed.SetResult([Asio]);
        await first;
        Assert.False(vm.IsOffline);
        Assert.Equal(44100, vm.SelectedSampleRate);
        Assert.True(vm.HasUnsavedAudioChanges);
        Assert.True(vm.ApplyAudioSettingsCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task RepeatedSkinRefreshPreservesChoiceInComboAndOnDisk()
    {
        using var c = new Client();
        var manager = c.Get<SkinManager>();
        var page = new SyncModePage { DataContext = c.Get<SyncModeViewModel>() };
        var host = new Window { Content = page, Width = 730, Height = 650 };
        host.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var state = c.Get<ApplicationState>();
            var combo = page.GetVisualDescendants().OfType<ComboBox>().First(x => x.ItemsSource == state.Skins);
            var custom = new SkinDescription("My Skin", "FolderA", "A", null);
            state.Skins.Add(custom);
            combo.SetCurrentValue(ComboBox.SelectedItemProperty, custom);
            Assert.True(await c.Get<SettingsManager>().FlushAsync());
            Assert.Equal(custom.FolderName, c.Read().Paths.SelectedSkinNameStable);
            for (var i = 0; i < 2; i++)
            {
                var publish = typeof(SkinManager).GetMethod("PublishSkinListAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;
                await (Task)publish.Invoke(manager, [new List<SkinDescription> { SkinDescription.Internal, custom },
                    c.Get<SyncSessionContext>().ClientType, CancellationToken.None])!;
                Dispatcher.UIThread.RunJobs();
                Assert.True(await c.Get<SettingsManager>().FlushAsync());
                Assert.Equal(custom.FolderName, c.Read().Paths.SelectedSkinNameStable);
                Assert.Same(custom, combo.SelectedItem);
            }
        }
        finally { host.Close(); }
    }

    [AvaloniaFact]
    public void DeactivationRejectsQueuedAndSubsequentKeysAndPreservesManiaColumns()
    {
        var hook = new Mock<IKeyboardHook>();
        using var editor = new KeyEditorDialogViewModel(hook.Object, [HookKeys.D, HookKeys.F, HookKeys.J, HookKeys.K], 4);
        editor.RemoveKeyCommand.Execute(editor.DisplayKeys[1]);
        Assert.False(editor.IsValid);
        void Press(HookKeys key) => hook.Raise(x => x.KeyPressed += null,
            HookModifierKeys.None, key, KeyAction.KeyDown);
        editor.SetRecording(true);
        Press(HookKeys.P);
        editor.SetRecording(false);
        Press(HookKeys.X);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([HookKeys.D, HookKeys.None, HookKeys.J, HookKeys.K], editor.Draft);
        editor.SetRecording(true);
        Press(HookKeys.Z);
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.IsValid);
        Assert.Equal([HookKeys.D, HookKeys.Z, HookKeys.J, HookKeys.K], editor.Draft);
        editor.Dispose();
        hook.VerifyRemove(x => x.KeyPressed -= It.IsAny<KeyboardCallback>(), Times.Exactly(2));
    }

    [AvaloniaFact]
    public async Task MixerClampsAllChannelsAndExitFlushesLatestEdit()
    {
        using var c = new Client();
        var audio = c.Settings.Audio;
        audio.EnableExtendedVolume = true;
        audio.MasterVolume = 127;
        audio.MusicVolume = 142;
        audio.EffectVolume = 119;
        audio.EnableExtendedVolume = false;
        Assert.True(await c.Get<SettingsManager>().FlushAsync());
        var saved = c.Read().Audio;
        Assert.Equal((100, 100, 100), (saved.MasterVolume, saved.MusicVolume, saved.EffectVolume));
        var engine = c.Playback.Engine.Object;
        Assert.Equal((1f, 1f, 1f), (engine.MainVolume, engine.MusicVolume, engine.EffectVolume));
        audio.MusicVolume = 78;
        Assert.Equal(100, c.Read().Audio.MusicVolume);
        Assert.True(await c.Get<SettingsManager>().FlushAsync());
        Assert.Equal(78, c.Read().Audio.MusicVolume);
    }

    [AvaloniaFact]
    public async Task FailedWizardSaveRevertsDevicePresetAndPrivacyAndAllowsRetry()
    {
        using var c = new Client();
        c.Get<IAppSettingsPersistence>().Save();
        var wizard = c.Get<WizardViewModel>();
        try
        {
            wizard.PresetSelectionViewModel.SelectPreset(wizard.PresetSelectionViewModel.Presets.Last());
            for (var i = 0; i < 3; i++) await wizard.NextCommand.ExecuteAsync(null);
            var config = wizard.WizardAudioConfigViewModel;
            config.SelectModeCommand.Execute(WizardMode.Hardware);
            await wizard.NextCommand.ExecuteAsync(null);
            config.ConfirmSameDeviceAudioCommand.Execute(null);
            await wizard.NextCommand.ExecuteAsync(null);
            wizard.EnableCrashReport = true;
            using (File.Open(c.FileName, FileMode.Open, FileAccess.Read, FileShare.None))
                await wizard.NextCommand.ExecuteAsync(null);
            Assert.Equal(3, wizard.StepIndex);
            Assert.False(config.ValidationSuccess);
            Assert.Equal(Wasapi, c.Playback.Engine.Object.CurrentDeviceDescription);
            Assert.Equal(Wasapi, c.Settings.Audio.PlaybackDevice);
            Assert.Null(c.Settings.Logging.EnableErrorReporting);
            Assert.Equal(PresetMode.Fast, c.Get<PresetManager>().GetCurrentPresetMode());
            Assert.True(c.Read().General.IsFirstRun);
            await wizard.NextCommand.ExecuteAsync(null);
            Assert.True(config.IsConcurrencyTestSoundPlaying);
        }
        finally { await wizard.CloseAsync(); }
    }

    [AvaloniaFact]
    public async Task FailedSaveKeepsLanguageUsableAndCanBeRetried()
    {
        using var c = new Client();
        var language = c.Get<LanguageManager>();
        c.Get<IAppSettingsPersistence>().Save();
        using (File.Open(c.FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            language.SelectedLanguageItem = language.AvailableLanguages.Single(i => i.Code == "en");
            Assert.Equal("en", c.Settings.General.Language);
            Assert.Equal("en", CultureInfo.CurrentUICulture.Name);
            Assert.False(await c.Get<SettingsManager>().FlushAsync());
        }
        Assert.True(await c.Get<SettingsManager>().FlushAsync());
        Assert.Equal("en", c.Read().General.Language);
        Assert.Empty(c.Directory.EnumerateFiles("*.tmp"));
    }

    [AvaloniaFact]
    public async Task SecondInstanceCannotOverwriteANewerFile()
    {
        using var c = new Client();
        c.Get<IAppSettingsPersistence>().Save();
        var second = AppSettingsPersistence.Load(c.FileName);
        c.Settings.General.AllowMultipleInstance = true;
        Assert.True(await c.Get<SettingsManager>().FlushAsync());
        second.Settings.Logging.EnableErrorReporting = true;
        Assert.Throws<IOException>(() => second.Save());
        Assert.True(c.Read().General.AllowMultipleInstance);
        Assert.Null(c.Read().Logging.EnableErrorReporting);
        Assert.Empty(c.Directory.EnumerateFiles("*.tmp"));
    }

    [AvaloniaFact]
    public async Task WindowHideAndCancelDiscardCapturedKeysAndOkCommitsOnce()
    {
        using var c = new Client();
        var shell = c.Get<MainWindow>();
        var vm = Assert.IsType<MainWindowViewModel>(shell.DataContext);
        var binding = vm.Dashboard.KeyBinding;
        var hook = new Mock<IKeyboardHook>();
        var keyboard = c.Get<KeyboardBindingInitializer>();
        typeof(KeyboardBindingInitializer).GetField("_keyboardHook", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(keyboard, hook.Object);
        void Press() => hook.Raise(x => x.KeyPressed += null, HookModifierKeys.None, HookKeys.P, KeyAction.KeyDown);

        for (int i = 0; i < 3; i++)
        {
            shell.Show();
            binding.SetWindowActive(true);
            var opening = binding.AddKeyCommand.ExecuteAsync(null);
            Press();
            Dispatcher.UIThread.RunJobs();
            var view = Assert.IsType<KeyEditorDialogView>(c.Shown!.Content);
            var editor = Assert.IsType<KeyEditorDialogViewModel>(view.DataContext);
            Assert.Contains(HookKeys.P, editor.Draft);
            Assert.DoesNotContain(HookKeys.P, c.Settings.Input.OsuKeys);
            if (i == 0) shell.Hide();
            else c.Click(i - 1);
            await opening.WaitAsync(TimeSpan.FromSeconds(2));
            Press();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(i == 2, c.Settings.Input.OsuKeys.Contains(HookKeys.P));
        }
        Assert.Contains(HookKeys.P, c.Read().Input.OsuKeys);
        await vm.ExitApplicationCommand.ExecuteAsync(null);
        shell.Close();
    }

    [AvaloniaFact]
    public async Task DeviceRemovalDisablesApplyUntilReconnected()
    {
        using var c = new Client();
        var vm = c.Audio;
        vm.TargetBufferSize = 22;
        c.Devices.Setup(x => x.GetCachedAvailableDevicesAsync()).ReturnsAsync([Asio]);
        c.Devices.Raise(x => x.AvailableDevicesChanged += null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsOffline);
        Assert.False(await vm.ApplyAudioSettings());
        c.Devices.Setup(x => x.GetCachedAvailableDevicesAsync()).ReturnsAsync([Asio, Wasapi]);
        c.Devices.Raise(x => x.AvailableDevicesChanged += null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsOffline);
        Assert.Equal(22, vm.TargetBufferSize);
        Assert.True(await vm.ApplyAudioSettings());
        Assert.Equal(22, c.Read().Audio.PlaybackDevice!.Latency);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExitRequiresExplicitDiscardIfDiskIsUnavailable(bool discard)
    {
        using var c = new Client();
        var vm = c.Get<MainWindowViewModel>();
        var saved = c.Settings.Audio.MasterVolume;
        c.Get<IAppSettingsPersistence>().Save();
        using (File.Open(c.FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            c.Settings.Audio.MasterVolume = 21;
            var exit = vm.ExitApplicationCommand.ExecuteAsync(null);
            for (int i = 0; i < 100 && !vm.Dialogs.HasDialog; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.True(vm.Dialogs.HasDialog);
            Assert.False(vm.IsExiting);
            c.Click(discard ? 1 : 0);
            await exit.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(discard, vm.IsExiting);
        }
        Assert.True(await c.Get<SettingsManager>().FlushBeforeExitAsync());
        Assert.Equal(discard ? saved : 21, c.Read().Audio.MasterVolume);
    }

    [AvaloniaFact]
    public async Task ExitWaitsForInFlightAudioChange()
    {
        using var c = new Client();
        var vm = c.Get<MainWindowViewModel>();
        await vm.Navigation.RequestAsync(PageId.Audio);
        vm.Audio.SelectedDriverType = WavePlayerType.ASIO;
        var change = vm.Audio.ApplyAudioSettings();
        Assert.True(vm.Runtime.IsBusy);
        var exit = vm.ExitApplicationCommand.ExecuteAsync(null);
        Assert.True(await change);
        await exit.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(vm.IsExiting);
        Assert.Equal("B", c.Read().Audio.PlaybackDevice!.DeviceId);
    }

    [AvaloniaFact]
    public async Task AudioPageRespectsMinimumLatencyWhenSwitchingModes()
    {
        using var c = new Client();
        var vm = c.Audio;
        vm.TargetBufferSize = 0;
        vm.IsExclusiveMode = true;
        Assert.Equal(3, vm.TargetBufferSize);
        vm.TargetBufferSize = 1;
        Assert.False(await vm.ApplyAudioSettings());
        Assert.Empty(c.Playback.Events);
        Assert.DoesNotContain(WavePlayerType.SDL, vm.AvailableDriverTypes);
    }

    [AvaloniaFact]
    public async Task ClosingPathStepCancelsScanAndDoesNotAcceptAnInvalidPath()
    {
        using var c = new Client();
        var invalidPath = Path.Combine(c.Directory.FullName, "missing");
        c.Settings.Paths.OsuFolderPath = invalidPath;
        var wizard = c.Get<WizardViewModel>();
        await wizard.NextCommand.ExecuteAsync(null);
        await wizard.NextCommand.ExecuteAsync(null);
        Assert.Equal(2, wizard.StepIndex);
        Assert.False(wizard.NextCommand.CanExecute(null));
        wizard.SkipCommand.Execute(null);
        await wizard.CloseAsync();
        Assert.Equal(invalidPath, c.Settings.Paths.OsuFolderPath);
        Assert.False(wizard.NextCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void StartupLoadsDefaultAndLegacyYamlWithoutRewritingAnExistingFile()
    {
        using var c = new Client();
        var path = Path.Combine(c.Directory.FullName, "old.yaml");
        var fresh = AppSettingsPersistence.Load(path);
        Assert.True(fresh.Settings.General.IsFirstRun);
        Assert.True(File.Exists(path));
        const string legacy = "SampleRate: 44100\nVolume: 37\n";
        File.WriteAllText(path, legacy, System.Text.Encoding.UTF8);
        var existing = AppSettingsPersistence.Load(path);
        Assert.Equal(44100, existing.Settings.Audio.SampleRate);
        Assert.Equal(37, existing.Settings.Audio.MasterVolume);
        Assert.Equal(legacy, File.ReadAllText(path));
        existing.Save();
        Assert.Equal(37, AppSettingsPersistence.Load(path).Settings.Audio.MasterVolume);
    }
}

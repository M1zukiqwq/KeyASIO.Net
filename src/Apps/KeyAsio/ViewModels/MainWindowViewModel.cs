using System.ComponentModel;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Configuration;
using KeyAsio.Lang;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Secrets;
using KeyAsio.Services;
using KeyAsio.Utils;
using SukiUI.Dialogs;
using SukiUI.Toasts;

namespace KeyAsio.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly LanguageManager _language;
    private readonly SettingsManager _settingsManager;
    private bool _exiting;

    public MainWindowViewModel(AppSettings settings, SettingsManager settingsManager,
        DashboardViewModel dashboard, SyncModeViewModel syncMode, AudioSettingsViewModel audio,
        SettingsPageViewModel preferences, AboutPageViewModel about, MixerViewModel mixer,
        NavigationService navigation, ClientDialogs dialogs, ISukiDialogManager manager,
        ISukiToastManager toasts, LanguageManager language, IPluginManager plugins)
    {
        AppSettings = settings;
        _settingsManager = settingsManager;
        Dashboard = dashboard;
        SyncMode = syncMode;
        Audio = audio;
        Preferences = preferences;
        About = about;
        Mixer = mixer;
        Navigation = navigation;
        Dialogs = dialogs;
        DialogManager = manager;
        MainToastManager = toasts;
        _language = language;
        _language.PropertyChanged += LanguageChanged;
        PluginUI = plugins.GetAllPlugins().OfType<IUserInterfacePlugin>().FirstOrDefault()?.CreateView() as Control;
    }

    public AppSettings AppSettings { get; }
    public DashboardViewModel Dashboard { get; }
    public SyncModeViewModel SyncMode { get; }
    public AudioSettingsViewModel Audio { get; }
    public AudioRuntimeViewModel Runtime => Audio.Runtime;
    public SettingsPageViewModel Preferences { get; }
    public AboutPageViewModel About { get; }
    public MixerViewModel Mixer { get; }
    public NavigationService Navigation { get; }
    public ClientDialogs Dialogs { get; }
    public ISukiDialogManager DialogManager { get; }
    public ISukiToastManager MainToastManager { get; }
    public Control? PluginUI { get; }
    public string AppVersion => AppVersionInfo.Current;
    public string WindowTitle => VerifyUtils.IsOfficialBuildUnsafe() ? SR.App_Title : $"{SR.App_Title} (Development Build)";
    public bool IsExiting { get; private set; }

    [ObservableProperty] public partial int Hue { get; set; } = 150;

    private void LanguageChanged(object? sender, PropertyChangedEventArgs args) => OnPropertyChanged(nameof(WindowTitle));

    [RelayCommand]
    private void ShowMainWindow() => WindowActivation.Show();

    [RelayCommand]
    private async Task ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (Dialogs.HasDialog || Audio.HasUnsavedAudioChanges || Runtime.IsBusy) WindowActivation.Show();
            if (Dialogs.HasDialog) Dialogs.Close();
            await Preferences.PendingWizard;
            await Runtime.PendingOperation;
            if (!await Navigation.CanLeaveAsync()) return;
            if (!await _settingsManager.FlushBeforeExitAsync())
            {
                WindowActivation.Show();
                if (!await Dialogs.ConfirmExitWithoutSavingAsync()) return;
                _settingsManager.DiscardPendingSave();
            }
            IsExiting = true;
            AppExtensions.CurrentDesktop?.Shutdown();
        }
        finally { _exiting = false; }
    }

    public void Dispose() => _language.PropertyChanged -= LanguageChanged;
}

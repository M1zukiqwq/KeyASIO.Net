using System.ComponentModel;
using Avalonia.Controls.Notifications;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Models;
using KeyAsio.Application.Services;
using KeyAsio.Application.Utils;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Lang;
using KeyAsio.Services;
using KeyAsio.Sync.Sources;
using KeyAsio.ViewModels.Dialogs;
using KeyAsio.Views.Dialogs;
using Microsoft.Extensions.Logging;
using SukiUI.Dialogs;
using SukiUI.Toasts;

namespace KeyAsio.ViewModels;

public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly NavigationService _navigation;
    private readonly ClientDialogs _dialogs;
    private bool _disposed;

    public DashboardViewModel(
        AppSettings settings,
        AudioRuntimeViewModel runtime,
        SyncDisplayViewModel syncDisplay,
        PluginManagerViewModel plugins,
        KeyBindingViewModel keys,
        NavigationService navigation,
        ClientDialogs dialogs)
    {
        _settings = settings;
        _navigation = navigation;
        _dialogs = dialogs;
        Runtime = runtime;
        SyncDisplay = syncDisplay;
        PluginManager = plugins;
        KeyBinding = keys;

        _settings.Sync.PropertyChanged += OnSyncPropertyChanged;
        _settings.Sync.Lazer.PropertyChanged += OnLazerPropertyChanged;
        SyncDisplay.PropertyChanged += OnSyncDisplayPropertyChanged;
    }

    public AppSettingsSync Sync => _settings.Sync;
    public AudioRuntimeViewModel Runtime { get; }
    public SyncDisplayViewModel SyncDisplay { get; }
    public PluginManagerViewModel PluginManager { get; }
    public KeyBindingViewModel KeyBinding { get; }
    public KeyOnlySkinSource[] AvailableKeyOnlySkinSources { get; } = Enum.GetValues<KeyOnlySkinSource>();

    public bool IsLazerMixOverrideActive => SyncDisplay.IsLazerActive && Sync.Lazer.OverrideGameplaySettings;

    public bool EffectiveMixSync
    {
        get => IsLazerMixOverrideActive ? Sync.Lazer.EnableMixSync : Sync.EnableMixSync;
        set
        {
            if (IsLazerMixOverrideActive)
            {
                if (Sync.Lazer.EnableMixSync == value) return;
                Sync.Lazer.EnableMixSync = value;
            }
            else
            {
                if (Sync.EnableMixSync == value) return;
                Sync.EnableMixSync = value;
            }

            OnPropertyChanged();
        }
    }

    private void OnSyncPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSync.EnableMixSync))
        {
            OnPropertyChanged(nameof(EffectiveMixSync));
        }
    }

    private void OnLazerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsSyncLazer.OverrideGameplaySettings)
            or nameof(AppSettingsSyncLazer.EnableMixSync))
        {
            OnPropertyChanged(nameof(IsLazerMixOverrideActive));
            OnPropertyChanged(nameof(EffectiveMixSync));
        }
    }

    private void OnSyncDisplayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SyncDisplayViewModel.IsLazerActive))
        {
            OnPropertyChanged(nameof(IsLazerMixOverrideActive));
            OnPropertyChanged(nameof(EffectiveMixSync));
        }
    }

    [RelayCommand]
    private Task NavigateToAudioEngine() => _navigation.RequestAsync(PageId.Audio);

    [RelayCommand]
    private Task ShowDeviceError() => Runtime.DeviceFullErrorMessage is { } error
        ? _dialogs.ShowErrorAsync(error) : Task.CompletedTask;

    [RelayCommand]
    private Task ShowSyncPermissionGuide() => _dialogs.ShowSyncPermissionGuideAsync(SyncDisplay.CurrentPermissionSnapshot);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Sync.PropertyChanged -= OnSyncPropertyChanged;
        _settings.Sync.Lazer.PropertyChanged -= OnLazerPropertyChanged;
        SyncDisplay.PropertyChanged -= OnSyncDisplayPropertyChanged;
    }
}

public sealed partial class SyncModeViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly SkinManager _skinManager;
    private readonly MemoryScan _stableScan;
    private readonly NavigationService _navigation;
    private readonly ISukiToastManager _toasts;
    private bool _disposed;

    public SyncModeViewModel(
        AppSettings settings,
        ApplicationState shared,
        SkinManager skinManager,
        SyncDisplayViewModel syncDisplay,
        MemoryScan stableScan,
        NavigationService navigation,
        PluginManagerViewModel pluginManager,
        ISukiToastManager toasts)
    {
        _settings = settings;
        Shared = shared;
        _skinManager = skinManager;
        SyncDisplay = syncDisplay;
        _stableScan = stableScan;
        _navigation = navigation;
        PluginManager = pluginManager;
        _toasts = toasts;

        SelectedClientTab = syncDisplay.ActiveClientType ?? GameClientType.Stable;

        _navigation.SyncClientTabRequested += OnSyncClientTabRequested;
        _skinManager.EnvironmentChanged += OnEnvironmentChanged;
        SyncDisplay.PropertyChanged += OnSyncDisplayPropertyChanged;
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;

        _settings.Sync.PropertyChanged += OnSyncChanged;
        _settings.Sync.Playback.PropertyChanged += OnSharedGameplayChanged;
        _settings.Sync.Filters.PropertyChanged += OnSharedGameplayChanged;
        _settings.Sync.Stable.PropertyChanged += OnStableSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged += OnLazerSettingsChanged;
        _settings.Sync.Lazer.Filters.PropertyChanged += OnLazerSettingsChanged;
        PluginManager.PropertyChanged += OnPluginManagerChanged;

        RefreshEnvironmentStatus();
        RefreshScopeTexts();
    }

    public ApplicationState Shared { get; }
    public AppSettingsSync Sync => _settings.Sync;
    public SyncDisplayViewModel SyncDisplay { get; }
    public PluginManagerViewModel PluginManager { get; }

    public GameClientType[] PreferredClients { get; } = Enum.GetValues<GameClientType>();
    public SliderTailPlaybackBehavior[] SliderTailBehaviors { get; } = Enum.GetValues<SliderTailPlaybackBehavior>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStableTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsLazerTabSelected))]
    public partial GameClientType SelectedClientTab { get; set; }

    public bool IsStableTabSelected => SelectedClientTab == GameClientType.Stable;
    public bool IsLazerTabSelected => SelectedClientTab == GameClientType.Lazer;

    public bool IsStableConnected => SyncDisplay.IsStableActive;
    public bool IsLazerConnected => SyncDisplay.IsLazerActive;

    public string StableTabStatusText => !Sync.Stable.Enabled
        ? UiText.Get("Sync_ClientDisabled")
        : IsStableConnected
            ? UiText.Get("Sync_ClientRunning")
            : UiText.Get("Sync_ClientIdle");

    public string LazerTabStatusText => !Sync.Lazer.Enabled
        ? UiText.Get("Sync_ClientDisabled")
        : IsLazerConnected
            ? UiText.Get("Sync_ClientRunning")
            : UiText.Get("Sync_ClientIdle");

    public bool IsBothClientsEnabled => Sync.Stable.Enabled && Sync.Lazer.Enabled;
    public bool IsMixPluginAvailable => PluginManager.ActivePlugin != null;

    [ObservableProperty] public partial bool HasStableGameplayDll { get; private set; }
    [ObservableProperty] public partial bool HasStableSkinsDir { get; private set; }
    [ObservableProperty] public partial bool HasLazerRealmFile { get; private set; }
    [ObservableProperty] public partial bool HasLazerResourcesDll { get; private set; }
    [ObservableProperty] public partial string LazerDataWatermark { get; private set; } = string.Empty;
    [ObservableProperty] public partial string LazerExeWatermark { get; private set; } = string.Empty;
    [ObservableProperty] public partial string StableGameplayScopeBadge { get; private set; } = string.Empty;
    [ObservableProperty] public partial string SharedGameplaySummary { get; private set; } = string.Empty;

    public bool HasManualLazerDataDirectory => !string.IsNullOrWhiteSpace(Sync.Lazer.DataDirectory);
    public bool HasManualLazerExeDirectory => !string.IsNullOrWhiteSpace(Sync.Lazer.ExecutableDirectory);

    public bool LazerOverrideGameplaySettings
    {
        get => Sync.Lazer.OverrideGameplaySettings;
        set
        {
            if (Sync.Lazer.OverrideGameplaySettings == value) return;
            if (value && !Sync.Lazer.HasCustomGameplayValues)
            {
                Sync.CopySharedGameplaySettingsToLazer();
            }

            Sync.Lazer.OverrideGameplaySettings = value;
            OnPropertyChanged();
            RefreshScopeTexts();
        }
    }

    [RelayCommand]
    private void SelectClientTab(GameClientType clientType)
    {
        SelectedClientTab = clientType;
    }

    [RelayCommand]
    private void EditSharedSettings()
    {
        SelectedClientTab = GameClientType.Stable;
    }

    [RelayCommand]
    private void CopySharedSettingsToLazer()
    {
        Sync.CopySharedGameplaySettingsToLazer();
        RefreshScopeTexts();
    }

    [RelayCommand]
    private void AutoDetectStablePath()
    {
        var detected = OsuLocator.FindFromRunningProcess();
        if (detected == null && OperatingSystem.IsWindows())
        {
            detected = OsuLocator.FindStableFromRegistry();
        }

        if (!string.IsNullOrWhiteSpace(detected))
        {
            Sync.Stable.InstallDirectory = detected;
            RefreshEnvironmentStatus();
        }
        else
        {
            _toasts.CreateSimpleInfoToast()
                .OfType(NotificationType.Warning)
                .WithTitle(UiText.Get("Sync_AutoDetect"))
                .WithContent(UiText.Get("Sync_AutoDetectNotFound"))
                .Dismiss().ByClicking()
                .Queue();
        }
    }

    [RelayCommand]
    private void ResetLazerDataDirectory()
    {
        Sync.Lazer.DataDirectory = string.Empty;
        RefreshEnvironmentStatus();
    }

    [RelayCommand]
    private void ResetLazerExecutableDirectory()
    {
        Sync.Lazer.ExecutableDirectory = string.Empty;
        RefreshEnvironmentStatus();
    }

    [RelayCommand]
    private Task ReloadStableSkins() => _skinManager.ReloadSkinsAsync(GameClientType.Stable);

    [RelayCommand]
    private Task ReloadLazerSkins() => _skinManager.ReloadSkinsAsync(GameClientType.Lazer);

    [RelayCommand]
    private void ReloadStableMemoryRules()
    {
        _stableScan.ReloadRules();
        _toasts.CreateSimpleInfoToast()
            .OfType(NotificationType.Success)
            .WithTitle(UiText.Get("Sync_ReloadMemoryRules"))
            .WithContent(UiText.Get("Sync_RulesReloaded"))
            .Dismiss().ByClicking()
            .Queue();
    }

    private void OnSyncClientTabRequested(GameClientType tab) => SelectedClientTab = tab;

    private void OnEnvironmentChanged() => PostToUi(RefreshEnvironmentStatus);

    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshEnvironmentStatus();
        RefreshScopeTexts();
        OnPropertyChanged(nameof(StableTabStatusText));
        OnPropertyChanged(nameof(LazerTabStatusText));
    }

    private void OnSyncDisplayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SyncDisplayViewModel.IsStableActive) or nameof(SyncDisplayViewModel.IsLazerActive))
        {
            OnPropertyChanged(nameof(IsStableConnected));
            OnPropertyChanged(nameof(IsLazerConnected));
            OnPropertyChanged(nameof(StableTabStatusText));
            OnPropertyChanged(nameof(LazerTabStatusText));
        }
    }

    private void OnSyncChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSync.EnableMixSync))
        {
            RefreshScopeTexts();
        }
    }

    private void OnSharedGameplayChanged(object? sender, PropertyChangedEventArgs e) => RefreshScopeTexts();

    private void OnStableSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSyncStable.InstallDirectory))
        {
            RefreshEnvironmentStatus();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncStable.Enabled))
        {
            OnPropertyChanged(nameof(StableTabStatusText));
            OnPropertyChanged(nameof(IsBothClientsEnabled));
        }
    }

    private void OnLazerSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsSyncLazer.DataDirectory) or nameof(AppSettingsSyncLazer.ExecutableDirectory))
        {
            OnPropertyChanged(nameof(HasManualLazerDataDirectory));
            OnPropertyChanged(nameof(HasManualLazerExeDirectory));
            RefreshEnvironmentStatus();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncLazer.Enabled))
        {
            OnPropertyChanged(nameof(LazerTabStatusText));
            OnPropertyChanged(nameof(IsBothClientsEnabled));
        }
        else if (e.PropertyName == nameof(AppSettingsSyncLazer.OverrideGameplaySettings))
        {
            OnPropertyChanged(nameof(LazerOverrideGameplaySettings));
            RefreshScopeTexts();
        }
    }

    private void OnPluginManagerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginManagerViewModel.ActivePlugin))
        {
            OnPropertyChanged(nameof(IsMixPluginAvailable));
        }
    }

    private void RefreshEnvironmentStatus()
    {
        if (_disposed) return;

        var stableDir = _skinManager.EffectiveStableDirectory;
        HasStableGameplayDll = OsuLocator.HasStableGameplayResources(stableDir);
        HasStableSkinsDir = OsuLocator.HasStableSkinsDirectory(stableDir);

        var lazerDataDir = _skinManager.EffectiveLazerDataDirectory;
        HasLazerRealmFile = OsuLocator.IsValidLazerDataDirectory(lazerDataDir);
        LazerDataWatermark = !string.IsNullOrWhiteSpace(lazerDataDir)
            ? UiText.Get("Sync_AutoPathWatermark", lazerDataDir)
            : UiText.Get("Sync_AutoPathNotFound");

        var lazerExeDir = _skinManager.EffectiveLazerExecutableDirectory;
        HasLazerResourcesDll = OsuLocator.IsValidLazerExecutableDirectory(lazerExeDir);
        LazerExeWatermark = !string.IsNullOrWhiteSpace(lazerExeDir)
            ? UiText.Get("Sync_AutoPathWatermark", lazerExeDir)
            : UiText.Get("Sync_AutoPathNotFound");
    }

    private void RefreshScopeTexts()
    {
        if (_disposed) return;

        StableGameplayScopeBadge = Sync.Lazer.OverrideGameplaySettings
            ? UiText.Get("Sync_ScopeStableOnlyBadge")
            : UiText.Get("Sync_ScopeSharedBadge");

        var filters = Sync.Filters;
        int activeFilterCount =
            (filters.DisableBeatmapHitsounds ? 1 : 0) +
            (filters.DisableStoryboardSamples ? 1 : 0) +
            (filters.DisableSliderTicksAndSlides ? 1 : 0) +
            (filters.DisableComboBreakSfx ? 1 : 0) +
            (filters.IgnoreLineVolumes ? 1 : 0);

        SharedGameplaySummary = UiText.Get(
            "Sync_SharedSummaryFormat",
            Sync.Playback.TailPlaybackBehavior.ToString(),
            activeFilterCount);
    }

    private void PostToUi(Action action)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _navigation.SyncClientTabRequested -= OnSyncClientTabRequested;
        _skinManager.EnvironmentChanged -= OnEnvironmentChanged;
        SyncDisplay.PropertyChanged -= OnSyncDisplayPropertyChanged;
        LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
        _settings.Sync.PropertyChanged -= OnSyncChanged;
        _settings.Sync.Playback.PropertyChanged -= OnSharedGameplayChanged;
        _settings.Sync.Filters.PropertyChanged -= OnSharedGameplayChanged;
        _settings.Sync.Stable.PropertyChanged -= OnStableSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged -= OnLazerSettingsChanged;
        _settings.Sync.Lazer.Filters.PropertyChanged -= OnLazerSettingsChanged;
        PluginManager.PropertyChanged -= OnPluginManagerChanged;
    }
}

public sealed class MixerViewModel(AppSettings settings)
{
    public AppSettingsAudio Audio => settings.Audio;
}

public sealed record WizardSession(WizardViewModel Model, IDisposable Lifetime) : IDisposable
{
    public void Dispose() => Lifetime.Dispose();
}

public sealed partial class SettingsPageViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly ISukiDialogManager _manager;
    private readonly ClientDialogs _dialogs;
    private readonly Func<WizardSession> _createWizard;
    private readonly Func<PresetSelectionDialogViewModel> _createPreset;
    private readonly SkinManager _skinManager;
    private readonly NavigationService _navigation;
    private readonly ISukiToastManager _toasts;
    private readonly ILogger<SettingsPageViewModel> _logger;
    private Task? _wizard;
    private bool _disposed;

    public SettingsPageViewModel(
        AppSettings settings,
        LanguageManager language,
        ISukiDialogManager manager,
        ClientDialogs dialogs,
        Func<WizardSession> createWizard,
        Func<PresetSelectionDialogViewModel> createPreset,
        SkinManager skinManager,
        NavigationService navigation,
        ISukiToastManager toasts,
        ILogger<SettingsPageViewModel> logger)
    {
        _settings = settings;
        LanguageManager = language;
        _manager = manager;
        _dialogs = dialogs;
        _createWizard = createWizard;
        _createPreset = createPreset;
        _skinManager = skinManager;
        _navigation = navigation;
        _toasts = toasts;
        _logger = logger;

        _skinManager.EnvironmentChanged += OnEnvironmentChanged;
        _settings.Sync.Stable.PropertyChanged += OnClientSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged += OnClientSettingsChanged;
        LocalizationService.Instance.PropertyChanged += OnLanguageChanged;
        RefreshClientSummaries();
    }

    public AppSettingsGeneral General => _settings.General;
    public AppSettingsInput Input => _settings.Input;
    public AppSettingsPerformance Performance => _settings.Performance;
    public AppSettingsLogging Logging => _settings.Logging;
    public AppSettingsSync Sync => _settings.Sync;
    public AppSettingsAudio Audio => _settings.Audio;
    public LanguageManager LanguageManager { get; }
    public AppTheme[] AvailableThemes { get; } = Enum.GetValues<AppTheme>();
    public Task PendingWizard => _wizard ?? Task.CompletedTask;

    [ObservableProperty] public partial string StableSummaryText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string LazerSummaryText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool IsExportingConfig { get; private set; }

    public async Task<bool> ExportConfigJsonAsync(IStorageProvider storageProvider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storageProvider);
        if (IsExportingConfig || _disposed) return false;

        IsExportingConfig = true;
        try
        {
            using var file = await storageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = UiText.Get("Settings_ExportJsonDialogTitle"),
                SuggestedFileName = "appsettings.json",
                DefaultExtension = "json",
                ShowOverwritePrompt = true,
                FileTypeChoices =
                [
                    new FilePickerFileType(UiText.Get("Settings_ExportJsonFileType"))
                    {
                        Patterns = ["*.json"],
                        MimeTypes = ["application/json"]
                    }
                ]
            });

            if (file == null) return false;

            await using var stream = await file.OpenWriteAsync();
            await AppSettingsJsonExporter.ExportToStreamAsync(_settings, stream, cancellationToken);

            var targetDisplay = file.TryGetLocalPath() ?? file.Name;
            _toasts.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle(UiText.Get("Settings_ExportJson"))
                .WithContent(UiText.Get("Settings_ExportJsonSuccess", targetDisplay))
                .Dismiss().ByClicking()
                .Queue();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export configuration to JSON");
            _toasts.CreateToast()
                .OfType(NotificationType.Error)
                .WithTitle(UiText.Get("Settings_ExportJsonFailed"))
                .WithContent(ex.Message)
                .Dismiss().ByClicking()
                .Queue();
            return false;
        }
        finally
        {
            IsExportingConfig = false;
        }
    }

    [RelayCommand]
    private Task ConfigureStable() => _navigation.RequestSyncPageAsync(GameClientType.Stable);

    [RelayCommand]
    private Task ConfigureLazer() => _navigation.RequestSyncPageAsync(GameClientType.Lazer);

    [RelayCommand]
    public Task OpenWizard() => _wizard is { IsCompleted: false } ? _wizard : _wizard = RunWizardAsync();

    private async Task RunWizardAsync()
    {
        if (_dialogs.HasDialog) return;
        using var session = _createWizard();
        var wizard = session.Model;
        var builder = _manager.CreateDialog().WithContent(new WizardDialogView { DataContext = wizard });
        void Close() => _manager.TryDismissDialog(builder.Dialog);
        wizard.OnRequestClose += Close;
        try
        {
            await _dialogs.PresentAsync(builder, onClosed: wizard.CancelPending);
        }
        catch (Exception e) { _dialogs.ReportError(e); }
        finally
        {
            wizard.OnRequestClose -= Close;
            await wizard.CloseAsync();
        }
    }

    [RelayCommand]
    private async Task OpenPresetSelection()
    {
        var vm = _createPreset();
        var builder = _manager.CreateDialog().WithTitle(SR.Preset_SelectionTitle)
            .WithContent(new PresetSelectionDialog { DataContext = vm });
        vm.RequestClose = () => _manager.TryDismissDialog(builder.Dialog);
        await _dialogs.PresentAsync(builder);
    }

    private void OnEnvironmentChanged()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) RefreshClientSummaries();
        else Dispatcher.UIThread.Post(RefreshClientSummaries);
    }

    private void OnClientSettingsChanged(object? sender, PropertyChangedEventArgs e) => RefreshClientSummaries();
    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e) => RefreshClientSummaries();

    private void RefreshClientSummaries()
    {
        if (_disposed) return;

        var stablePath = _skinManager.EffectiveStableDirectory;
        StableSummaryText = !Sync.Stable.Enabled
            ? UiText.Get("Sync_ClientDisabled")
            : !string.IsNullOrWhiteSpace(stablePath)
                ? stablePath
                : UiText.Get("Settings_NotConfigured");

        var lazerData = _skinManager.EffectiveLazerDataDirectory;
        LazerSummaryText = !Sync.Lazer.Enabled
            ? UiText.Get("Sync_ClientDisabled")
            : !string.IsNullOrWhiteSpace(lazerData)
                ? lazerData
                : UiText.Get("Settings_NotConfigured");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _skinManager.EnvironmentChanged -= OnEnvironmentChanged;
        _settings.Sync.Stable.PropertyChanged -= OnClientSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged -= OnClientSettingsChanged;
        LocalizationService.Instance.PropertyChanged -= OnLanguageChanged;
    }
}

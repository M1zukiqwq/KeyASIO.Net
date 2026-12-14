using System.Collections.ObjectModel;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Application.Utils;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Lang;
using KeyAsio.Services;
using KeyAsio.ViewModels.Dialogs;

namespace KeyAsio.ViewModels;

public sealed partial class WizardViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly SettingsManager _changes;
    private readonly PresetManager _presets;
    private readonly ClientDialogs _dialogs;
    private CancellationTokenSource? _scan;
    private Task _scanning = Task.CompletedTask;
    private bool _closed;
    private bool _privacyEdited;
    private bool _stableChoiceEdited;
    private bool _lazerChoiceEdited;

    public WizardViewModel(AppSettings settings, SettingsManager changes, PresetManager presets,
        WizardAudioConfigViewModel audio, PresetSelectionDialogViewModel preset, ClientDialogs dialogs)
    {
        _settings = settings;
        _changes = changes;
        _presets = presets;
        _dialogs = dialogs;
        WizardAudioConfigViewModel = audio;
        PresetSelectionViewModel = preset;
        preset.DismissOnSelect = preset.ShowCloseButton = false;

        StableFolderPath = settings.Sync.Stable.InstallDirectory;
        StableAllowAutoLoadSkins = settings.Sync.Stable.AllowAutoLoadSkins;

        LazerDataDirectory = settings.Sync.Lazer.DataDirectory;
        LazerExecutableDirectory = settings.Sync.Lazer.ExecutableDirectory;
        LazerAllowAutoLoadSkins = settings.Sync.Lazer.AllowAutoLoadSkins;

        var hasValidStable = IsStablePathValid;
        var hasExplicitStable = !string.IsNullOrWhiteSpace(StableFolderPath);
        var hasValidLazer = IsLazerDataValid;
        var hasExplicitLazer = !string.IsNullOrWhiteSpace(LazerDataDirectory);

        ConfigureStable = settings.Sync.Stable.Enabled && (hasExplicitStable || !hasValidLazer || hasValidStable);
        ConfigureLazer = settings.Sync.Lazer.Enabled && (hasExplicitLazer || hasValidLazer);
        if (!ConfigureStable && !ConfigureLazer)
        {
            ConfigureStable = true;
        }

        _stableChoiceEdited = false;
        _lazerChoiceEdited = false;

        EnableCrashReport = settings.Logging.EnableErrorReporting == true;
        _privacyEdited = false;
        audio.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(audio.CanGoForward) or nameof(audio.CurrentAudioSubStep)
                or nameof(audio.ValidationSuccess) or nameof(audio.IsValidationRunning)) UpdateNavigation();
        };
    }

    public event Action? OnRequestClose;
    public WizardAudioConfigViewModel WizardAudioConfigViewModel { get; }
    public PresetSelectionDialogViewModel PresetSelectionViewModel { get; }
    public ObservableCollection<string> Steps { get; } =
        [SR.Wizard_Title, SR.Preset_SelectionTitle, UiText.Get("ConnectGame"), SR.Wizard_Config_Title, SR.Wizard_Privacy_Title];

    [ObservableProperty]
    public partial int StepIndex { get; private set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial bool EnableCrashReport { get; set; }

    [ObservableProperty]
    public partial bool ConfigureStable { get; set; }

    [ObservableProperty]
    public partial bool StableAllowAutoLoadSkins { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStablePathValid))]
    [NotifyPropertyChangedFor(nameof(StableScanStatus))]
    public partial string? StableFolderPath { get; set; }

    [ObservableProperty]
    public partial bool ConfigureLazer { get; set; }

    [ObservableProperty]
    public partial bool LazerAllowAutoLoadSkins { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveLazerDataDirectory))]
    [NotifyPropertyChangedFor(nameof(IsLazerDataValid))]
    [NotifyPropertyChangedFor(nameof(LazerScanStatus))]
    public partial string? LazerDataDirectory { get; set; }

    [ObservableProperty]
    public partial string? LazerExecutableDirectory { get; set; }

    public string? EffectiveLazerDataDirectory =>
        !string.IsNullOrWhiteSpace(LazerDataDirectory)
            ? LazerDataDirectory
            : OsuLocator.ResolveDefaultLazerDataDirectory();

    public bool IsStablePathValid => OsuLocator.IsValidStableDirectory(StableFolderPath);

    public bool IsLazerDataValid => OsuLocator.IsValidLazerDataDirectory(EffectiveLazerDataDirectory);

    public string StableScanStatus => IsStablePathValid
        ? UiText.Get("GameFound", StableFolderPath)
        : UiText.Get("Wizard_StableNotFound");

    public string LazerScanStatus => IsLazerDataValid
        ? UiText.Get("Wizard_LazerDataFound", EffectiveLazerDataDirectory)
        : UiText.Get("Wizard_LazerDataNotFound");

    private bool HasValidClientSelection =>
        (ConfigureStable || ConfigureLazer) &&
        (!ConfigureStable || IsStablePathValid) &&
        (!ConfigureLazer || IsLazerDataValid);

    partial void OnEnableCrashReportChanged(bool value) => _privacyEdited = true;
    partial void OnIsBusyChanged(bool value) => UpdateNavigation();
    partial void OnConfigureStableChanged(bool value)
    {
        _stableChoiceEdited = true;
        UpdateNavigation();
    }

    partial void OnConfigureLazerChanged(bool value)
    {
        _lazerChoiceEdited = true;
        UpdateNavigation();
    }

    partial void OnStableFolderPathChanged(string? value) => UpdateNavigation();
    partial void OnLazerDataDirectoryChanged(string? value) => UpdateNavigation();

    partial void OnStepIndexChanged(int value)
    {
        StopScanning();
        if (value == 2 && (!IsStablePathValid || !IsLazerDataValid))
        {
            _scan = new();
            _scanning = ScanAsync(_scanning, _scan.Token);
        }
        UpdateNavigation();
    }

    private void StopScanning()
    {
        _scan?.Cancel();
        _scan?.Dispose();
        _scan = null;
    }

    private async Task ScanAsync(Task previous, CancellationToken token)
    {
        await previous;
        try
        {
            while (!token.IsCancellationRequested)
            {
                string? foundStable = null;
                string? foundLazerData = null;
                string? foundLazerExe = null;
                try
                {
                    (foundStable, foundLazerData, foundLazerExe) = await Task.Run(() =>
                    {
                        var stable = IsStablePathValid
                            ? null
                            : OsuLocator.FindFromRunningProcess()
                              ?? (OperatingSystem.IsWindows() ? OsuLocator.FindStableFromRegistry() : null);

                        var lazerData = IsLazerDataValid
                            ? null
                            : OsuLocator.ResolveDefaultLazerDataDirectory();

                        var lazerExe = string.IsNullOrWhiteSpace(LazerExecutableDirectory)
                            ? OsuLocator.FindLazerExeDirectoryFromRunningProcess()
                              ?? OsuLocator.FindDefaultLazerExecutableDirectory()
                            : null;

                        return (stable, lazerData, lazerExe);
                    }, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The game can exit during enumeration. Keep manual pickers available.
                }

                if (token.IsCancellationRequested || StepIndex != 2 || _closed) return;

                if (string.IsNullOrWhiteSpace(StableFolderPath) && OsuLocator.IsValidStableDirectory(foundStable))
                {
                    StableFolderPath = foundStable;
                    if (!_stableChoiceEdited) ConfigureStable = true;
                }

                if (string.IsNullOrWhiteSpace(LazerDataDirectory) && OsuLocator.IsValidLazerDataDirectory(foundLazerData))
                {
                    OnPropertyChanged(nameof(EffectiveLazerDataDirectory));
                    OnPropertyChanged(nameof(IsLazerDataValid));
                    OnPropertyChanged(nameof(LazerScanStatus));
                    if (!_lazerChoiceEdited) ConfigureLazer = true;
                }

                if (string.IsNullOrWhiteSpace(LazerExecutableDirectory) &&
                    OsuLocator.IsValidLazerExecutableDirectory(foundLazerExe))
                {
                    LazerExecutableDirectory = foundLazerExe;
                }

                UpdateNavigation();
                if (IsStablePathValid && IsLazerDataValid)
                {
                    return;
                }

                await Task.Delay(3000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [RelayCommand]
    private async Task BrowseStableExecutable()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            { MainWindow: { } window }) return;
        IsBusy = true;
        try
        {
            var result = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = UiText.Get("BrowseGame"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("osu!.exe") { Patterns = ["osu!.exe"] }]
            });
            if (_closed || StepIndex != 2 || result.Count == 0) return;
            var folder = Path.GetDirectoryName(result[0].TryGetLocalPath());
            if (!OsuLocator.IsValidStableDirectory(folder)) throw new InvalidDataException(UiText.Get("BrowseGame"));
            StableFolderPath = folder;
            ConfigureStable = true;
        }
        catch (Exception ex) { _dialogs.ReportError(ex); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task BrowseLazerDataDirectory()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            { MainWindow: { } window }) return;
        IsBusy = true;
        try
        {
            var result = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = UiText.Get("Wizard_SelectLazerData"),
                AllowMultiple = false
            });
            if (_closed || StepIndex != 2 || result.Count == 0) return;
            var folder = result[0].TryGetLocalPath();
            if (!OsuLocator.IsValidLazerDataDirectory(folder))
                throw new InvalidDataException(UiText.Get("Wizard_LazerDataNotFound"));
            LazerDataDirectory = folder;
            ConfigureLazer = true;
        }
        catch (Exception ex) { _dialogs.ReportError(ex); }
        finally { IsBusy = false; }
    }

    public string SkipButtonText => _settings.General.IsFirstRun ? SR.Wizard_Skip : SR.Common_Cancel;
    public string PreviousButtonText => StepIndex != 3 ? SRKeys.Wizard_Previous :
        WizardAudioConfigViewModel.CurrentAudioSubStep switch
        {
            AudioSubStep.Configuration => SRKeys.Wizard_BackToSelection,
            AudioSubStep.Selection => SRKeys.Wizard_Previous,
            _ => SRKeys.Wizard_BackToConfig
        };

    public string NextButtonText => StepIndex switch
    {
        4 => SRKeys.Wizard_Finish,
        3 when WizardAudioConfigViewModel.CurrentAudioSubStep == AudioSubStep.Configuration => "TestOutput",
        3 when WizardAudioConfigViewModel.IsValidationStep && !WizardAudioConfigViewModel.ValidationSuccess => SRKeys.Wizard_Retry,
        _ => SRKeys.Wizard_Next
    };

    private bool Available => !_closed && !IsBusy && !WizardAudioConfigViewModel.IsValidationRunning;
    public bool CanGoBack => StepIndex > 0 && Available;
    public bool CanGoNext() => Available && StepIndex switch
    {
        2 => HasValidClientSelection,
        3 => WizardAudioConfigViewModel.CanGoForward,
        4 => WizardAudioConfigViewModel.ValidationSuccess,
        _ => true
    };

    private void UpdateNavigation()
    {
        OnPropertyChanged(nameof(PreviousButtonText));
        OnPropertyChanged(nameof(NextButtonText));
        OnPropertyChanged(nameof(CanGoBack));
        NextCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
        SkipCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task Next()
    {
        if (!CanGoNext()) return;
        IsBusy = true;
        try
        {
            if (StepIndex == 3 && await WizardAudioConfigViewModel.TryGoForwardAsync()) return;
            if (_closed) return;
            if (StepIndex < Steps.Count - 1) StepIndex++;
            else if (!HasValidClientSelection) StepIndex = 2;
            else if (await WizardAudioConfigViewModel.CommitAsync(Commit)) OnRequestClose?.Invoke();
            else if (!_closed) StepIndex = 3;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private async Task Previous()
    {
        if (!CanGoBack) return;
        IsBusy = true;
        try
        {
            if (StepIndex == 3 && await WizardAudioConfigViewModel.TryGoBackAsync()) return;
            if (!_closed) StepIndex--;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(Available))]
    private void Skip()
    {
        if (!Available) return;
        if (_settings.General.IsFirstRun)
        {
            try { _changes.Commit(() => _settings.General.IsFirstRun = false, () => _settings.General.IsFirstRun = true); }
            catch (Exception error) { _dialogs.ReportError(error); return; }
        }
        CancelPending();
        OnRequestClose?.Invoke();
    }

    private void Commit(DeviceDescription device, int rate)
    {
        var audio = _settings.Audio;
        var stable = _settings.Sync.Stable;
        var lazer = _settings.Sync.Lazer;

        var oldDevice = audio.PlaybackDevice;
        var oldRate = audio.SampleRate;
        var oldStableEnabled = stable.Enabled;
        var oldStableDir = stable.InstallDirectory;
        var oldStableAutoLoad = stable.AllowAutoLoadSkins;
        var oldLazerEnabled = lazer.Enabled;
        var oldLazerDataDir = lazer.DataDirectory;
        var oldLazerExeDir = lazer.ExecutableDirectory;
        var oldLazerAutoLoad = lazer.AllowAutoLoadSkins;
        var oldMix = _settings.Sync.EnableMixSync;
        var oldConsent = _settings.Logging.EnableErrorReporting;
        var firstRun = _settings.General.IsFirstRun;
        var oldPreset = _presets.Current;

        _changes.Commit(() =>
        {
            audio.PlaybackDevice = device;
            audio.SampleRate = rate;
            stable.Enabled = ConfigureStable;
            if (ConfigureStable)
            {
                stable.InstallDirectory = StableFolderPath;
                stable.AllowAutoLoadSkins = StableAllowAutoLoadSkins;
            }

            lazer.Enabled = ConfigureLazer;
            if (ConfigureLazer)
            {
                lazer.DataDirectory = LazerDataDirectory ?? string.Empty;
                lazer.ExecutableDirectory = LazerExecutableDirectory ?? string.Empty;
                lazer.AllowAutoLoadSkins = LazerAllowAutoLoadSkins;
            }

            _settings.Sync.EnableMixSync = WizardAudioConfigViewModel.SelectedMode == WizardMode.Software;
            if (_privacyEdited) _settings.Logging.EnableErrorReporting = EnableCrashReport;
            if (PresetSelectionViewModel.DraftMode is { } mode) _presets.Apply(PresetManager.For(mode));
            _settings.General.IsFirstRun = false;
        }, () =>
        {
            audio.PlaybackDevice = oldDevice;
            audio.SampleRate = oldRate;
            stable.Enabled = oldStableEnabled;
            stable.InstallDirectory = oldStableDir;
            stable.AllowAutoLoadSkins = oldStableAutoLoad;
            lazer.Enabled = oldLazerEnabled;
            lazer.DataDirectory = oldLazerDataDir;
            lazer.ExecutableDirectory = oldLazerExeDir;
            lazer.AllowAutoLoadSkins = oldLazerAutoLoad;
            _settings.Sync.EnableMixSync = oldMix;
            _settings.Logging.EnableErrorReporting = oldConsent;
            _settings.General.IsFirstRun = firstRun;
            _presets.Apply(oldPreset);
        });
    }

    public void CancelPending()
    {
        if (_closed) return;
        _closed = true;
        StopScanning();
        WizardAudioConfigViewModel.CancelPending();
        UpdateNavigation();
    }

    public async Task CloseAsync()
    {
        CancelPending();
        await Task.WhenAll(_scanning, WizardAudioConfigViewModel.CloseAsync());
    }
}

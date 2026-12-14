using System.Collections.ObjectModel;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Application.Plugins;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Services;
using SukiUI.Toasts;

namespace KeyAsio.ViewModels;

public enum WizardMode
{
    NotSelected,
    Hardware,
    Software
}

public enum AudioSubStep
{
    Selection,
    Configuration,
    ConcurrencyCheck,
    AlternativeDeviceCheck,
    ProMixRequired,
    Validation
}

public partial class WizardAudioConfigViewModel : ViewModelBase
{
    private const string ProMixPluginId = "KeyAsio.Plugins.ProMix";

    private readonly IAudioDeviceManager _audioDeviceManager;
    private readonly IAudioDeviceOperationCoordinator _deviceOperations;
    private readonly IWizardTestSoundService _testSoundService;
    private readonly ISukiToastManager _toastManager;
    private readonly AppSettings _appSettings;
    private readonly PluginSettingsAdapter _plugins;
    private readonly Guid _owner = Guid.NewGuid();
    private readonly CancellationTokenSource _life = new();
    private Task _transition = Task.CompletedTask;
    private bool _hasPreview;
    private int _refresh;
    private IReadOnlyList<DeviceDescription> _allAudioDevices = [];

    public WizardAudioConfigViewModel(
        IAudioDeviceManager audioDeviceManager,
        IAudioDeviceOperationCoordinator deviceOperations,
        ISukiToastManager toastManager,
        AppSettings appSettings,
        IPluginManager pluginManager,
        IWizardTestSoundService testSoundService,
        PluginSettingsAdapter plugins)
    {
        _plugins = plugins;
        _audioDeviceManager = audioDeviceManager;
        _deviceOperations = deviceOperations;
        _testSoundService = testSoundService;
        _toastManager = toastManager;
        _appSettings = appSettings;
        IsProMixAvailable = pluginManager.GetAllPlugins()
            .Any(plugin => string.Equals(plugin.Id, ProMixPluginId, StringComparison.Ordinal));

        AvailableDriverTypes = [WavePlayerType.ASIO, WavePlayerType.WASAPI];
        SelectedDriverType = WavePlayerType.ASIO;

        _audioDeviceManager.AvailableDevicesChanged += DevicesChanged;
        Initialization = LoadDevicesAsync();
    }

    public Task Initialization { get; }
    public bool IsProMixAvailable { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHardwareConfig))]
    [NotifyPropertyChangedFor(nameof(IsSoftwareConfig))]
    [NotifyPropertyChangedFor(nameof(IsHardwareMode))]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial WizardMode SelectedMode { get; set; } = WizardMode.NotSelected;

    // Config Page
    [ObservableProperty]
    public partial ObservableCollection<WavePlayerType> AvailableDriverTypes { get; set; }

    [ObservableProperty]
    public partial WavePlayerType SelectedDriverType { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<DeviceDescription> AvailableAudioDevices { get; set; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial DeviceDescription? SelectedAudioDevice { get; set; }

    // ProMix specific
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial bool IsVirtualDriverDetected { get; set; }

    // Audio Config Sub-stepper
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectionMode))]
    [NotifyPropertyChangedFor(nameof(IsHardwareConfig))]
    [NotifyPropertyChangedFor(nameof(IsSoftwareConfig))]
    [NotifyPropertyChangedFor(nameof(IsConcurrencyCheck))]
    [NotifyPropertyChangedFor(nameof(IsAlternativeDeviceCheck))]
    [NotifyPropertyChangedFor(nameof(IsProMixRequired))]
    [NotifyPropertyChangedFor(nameof(IsValidationStep))]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial AudioSubStep CurrentAudioSubStep { get; set; } = AudioSubStep.Selection;

    public bool IsSelectionMode => CurrentAudioSubStep == AudioSubStep.Selection;

    public bool IsHardwareConfig =>
        CurrentAudioSubStep == AudioSubStep.Configuration && SelectedMode == WizardMode.Hardware;

    public bool IsSoftwareConfig =>
        CurrentAudioSubStep == AudioSubStep.Configuration && SelectedMode == WizardMode.Software;

    public bool IsConcurrencyCheck => CurrentAudioSubStep == AudioSubStep.ConcurrencyCheck;

    public bool IsAlternativeDeviceCheck => CurrentAudioSubStep == AudioSubStep.AlternativeDeviceCheck;

    public bool IsProMixRequired => CurrentAudioSubStep == AudioSubStep.ProMixRequired;

    public bool IsHardwareMode => SelectedMode == WizardMode.Hardware;

    public bool IsValidationStep => CurrentAudioSubStep == AudioSubStep.Validation;

    [ObservableProperty]
    public partial bool IsAudioConfigFinished { get; set; }

    [ObservableProperty]
    public partial string HardwareDriverWarning { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowHardwareDriverWarning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial bool IsValidationRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoForward))]
    public partial bool ValidationSuccess { get; set; }

    [ObservableProperty]
    public partial string ValidationMessage { get; set; } = "";

    [ObservableProperty]
    public partial string ValidationInstruction { get; set; } = "";

    [ObservableProperty]
    public partial string ProMixRequiredMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool HasAlternativeGameDevices { get; set; }

    [ObservableProperty]
    public partial bool IsConcurrencyTestSoundPlaying { get; set; }


    public async Task<bool> TryGoBackAsync()
    {
        if (IsSelectionMode) return false;
        if (CurrentAudioSubStep == AudioSubStep.Configuration)
        {
            SelectedMode = WizardMode.NotSelected;
            CurrentAudioSubStep = AudioSubStep.Selection;
        }
        else await ReturnToConfigurationAsync();
        return true;
    }

    public async Task<bool> TryGoForwardAsync()
    {
        if (IsValidationStep && ValidationSuccess) return false;
        if (CurrentAudioSubStep is AudioSubStep.Configuration or AudioSubStep.Validation)
            await RunTransitionAsync(ApplyAndTestConfigAsync);
        return true;
    }

    public bool CanGoForward => !_life.IsCancellationRequested && !IsLoading && !IsValidationRunning &&
        (IsValidationStep || ((IsHardwareConfig || IsSoftwareConfig) && SelectedAudioDevice != null));

    private Task RunTransitionAsync(Func<Task> action)
    {
        if (_life.IsCancellationRequested || IsValidationRunning) return _transition;
        return _transition = RunAsync();

        async Task RunAsync()
        {
            IsValidationRunning = true;
            try { await action(); }
            catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
            catch (Exception ex)
            {
                await RestoreAsync();
                ValidationMessage = UiText.Get("PreviewFailed", ex.Message);
                CurrentAudioSubStep = AudioSubStep.Validation;
            }
            finally { IsValidationRunning = false; }
        }
    }

    public void CancelPending()
    {
        if (_life.IsCancellationRequested) return;
        _audioDeviceManager.AvailableDevicesChanged -= DevicesChanged;
        _life.Cancel();
        StopTestSound();
    }

    public async Task CloseAsync()
    {
        CancelPending();
        await _transition;
        await RestoreAsync();
        _life.Dispose();
    }

    private async Task RestoreAsync()
    {
        StopTestSound();
        ValidationSuccess = IsAudioConfigFinished = false;
        if (!_hasPreview) return;
        _hasPreview = false;
        var result = await _deviceOperations.CancelPreviewAsync(_owner);
        _plugins.SetMixingPreview(null);
        if (!result.IsSuccess)
            _toastManager.CreateToast().WithTitle(UiText.Get("DeviceFault"))
                .WithContent(UiText.Get("RollbackFailed", result.Error?.Message))
                .OfType(NotificationType.Error).Queue();
    }

    public async Task<bool> CommitAsync(Action<DeviceDescription, int> commit)
    {
        if (!_hasPreview || !ValidationSuccess || _life.IsCancellationRequested) return false;
        var saved = false;
        await RunTransitionAsync(async () =>
        {
            var result = await _deviceOperations.CommitPreviewAsync(_owner, commit, _life.Token);
            _hasPreview = false;
            saved = result.IsSuccess;
            _plugins.SetMixingPreview(null);
            if (saved) return;
            ValidationSuccess = IsAudioConfigFinished = false;
            ValidationMessage = UiText.Get("PreviewFailed", result.Error?.Message);
            CurrentAudioSubStep = AudioSubStep.Validation;
        });
        return saved;
    }

    public void StopTestSound()
    {
        _testSoundService.Stop();
        IsConcurrencyTestSoundPlaying = false;
    }

    [ObservableProperty]
    public partial bool ShowVirtualDriverWarning { get; set; }

    [ObservableProperty]
    public partial string VirtualDriverWarning { get; set; } = "";

    private bool CanSelectMode(WizardMode mode) => mode != WizardMode.Software || IsProMixAvailable;

    [RelayCommand(CanExecute = nameof(CanSelectMode))]
    private void SelectMode(WizardMode mode)
    {
        StopTestSound();
        SelectedMode = mode;
        SelectedDriverType = mode == WizardMode.Hardware ? WavePlayerType.ASIO : WavePlayerType.WASAPI;
        UpdateDeviceList(_allAudioDevices);
        CurrentAudioSubStep = AudioSubStep.Configuration;
    }

    private async Task ApplyAndTestConfigAsync()
    {
        CurrentAudioSubStep = AudioSubStep.Validation;
        ValidationMessage = UiText.Get("StartingOutput");
        ValidationSuccess = IsAudioConfigFinished = false;
        if (SelectedAudioDevice is not { } device)
        {
            ValidationMessage = UiText.Get("SelectOutput");
            return;
        }

        var result = await _deviceOperations.PreviewAsync(_owner, device, _appSettings.Audio.SampleRate, _life.Token);
        _hasPreview = result.IsSuccess;
        if (_life.IsCancellationRequested) return;
        if (!result.IsSuccess)
        {
            ValidationMessage = UiText.Get("PreviewFailed", result.Error?.Message);
            return;
        }

        _plugins.SetMixingPreview(SelectedMode == WizardMode.Software);
        if (SelectedMode == WizardMode.Hardware)
        {
            _testSoundService.Start();
            IsConcurrencyTestSoundPlaying = true;
            CurrentAudioSubStep = AudioSubStep.ConcurrencyCheck;
        }
        else CompleteRouting("SoftwareInstructions");
    }

    [RelayCommand]
    private void ConfirmSameDeviceAudio() => CompleteRouting("SharedInstructions");

    [RelayCommand]
    private Task ReportSameDeviceSilent()
    {
        if (!HasAlternativeGameDevices) return RequireProMixAsync("NoSecondOutput");
        CurrentAudioSubStep = AudioSubStep.AlternativeDeviceCheck;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void ConfirmAlternativeDeviceAudio() => CompleteRouting("SeparateInstructions");

    [RelayCommand]
    private Task ReportNoAlternativeDevice() => RequireProMixAsync("NoAlternativeOutput");

    [RelayCommand]
    private Task RetryHardwareSetup() => ReturnToConfigurationAsync();

    [RelayCommand(CanExecute = nameof(IsProMixAvailable))]
    private Task SwitchToProMix() => RunTransitionAsync(async () =>
    {
        await RestoreAsync();
        if (!_life.IsCancellationRequested) SelectMode(WizardMode.Software);
    });

    private void CompleteRouting(string instructionKey)
    {
        if (!_hasPreview || _life.IsCancellationRequested) return;
        StopTestSound();
        ValidationSuccess = IsAudioConfigFinished = true;
        ValidationMessage = UiText.Get("OutputReady");
        ValidationInstruction = UiText.Get(instructionKey);
        CurrentAudioSubStep = AudioSubStep.Validation;
    }

    private Task RequireProMixAsync(string reason) => RunTransitionAsync(async () =>
    {
        await RestoreAsync();
        ProMixRequiredMessage = UiText.Get(reason);
        CurrentAudioSubStep = AudioSubStep.ProMixRequired;
    });

    private Task ReturnToConfigurationAsync() => RunTransitionAsync(async () =>
    {
        await RestoreAsync();
        CurrentAudioSubStep = AudioSubStep.Configuration;
    });

    [RelayCommand]
    private void DownloadVirtualDriver()
    {
        try
        {
            var url = "https://vb-audio.com/Cable/";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _toastManager.CreateToast()
                .WithTitle(UiText.Get("LinkFailed"))
                .WithContent(ex.Message)
                .OfType(NotificationType.Error)
                .Queue();
        }
    }

    [RelayCommand]
    private Task RetryVirtualDriverCheck() => LoadDevicesAsync(true);

    private void DevicesChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_life.IsCancellationRequested && !_hasPreview && !IsValidationRunning) _ = LoadDevicesAsync();
    }, DispatcherPriority.Background);

    private async Task LoadDevicesAsync(bool refresh = false)
    {
        var revision = ++_refresh;
        IsLoading = true;
        try
        {
            if (refresh) _audioDeviceManager.ClearCache();
            var devices = await _audioDeviceManager.GetCachedAvailableDevicesAsync();
            if (revision != _refresh || _life.IsCancellationRequested) return;
            _allAudioDevices = devices;
            var outputs = devices.Where(d => d.WavePlayerType == WavePlayerType.WASAPI).ToArray();
            HasAlternativeGameDevices = outputs.Where(d => d.DeviceId != null)
                .Select(d => d.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            IsVirtualDriverDetected = outputs.Any(d =>
                d.FriendlyName?.Contains("CABLE", StringComparison.OrdinalIgnoreCase) == true ||
                d.FriendlyName?.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) == true);
            ShowVirtualDriverWarning = !IsVirtualDriverDetected;
            VirtualDriverWarning = UiText.Get(IsVirtualDriverDetected ? "Wizard_VirtualDriver_Detected" : "NoVirtualDriver");
            UpdateDeviceList(devices);
        }
        catch (Exception ex)
        {
            if (revision != _refresh || _life.IsCancellationRequested) return;
            _allAudioDevices = [];
            UpdateDeviceList([]);
            ShowVirtualDriverWarning = true;
            VirtualDriverWarning = UiText.Get("DeviceLoadFailed");
            _toastManager.CreateToast().WithTitle(VirtualDriverWarning).WithContent(ex.Message)
                .OfType(NotificationType.Error).Queue();
        }
        finally { if (revision == _refresh) IsLoading = false; }
    }

    partial void OnSelectedDriverTypeChanged(WavePlayerType value)
    {
        UpdateDeviceList(_allAudioDevices);
    }

    private void UpdateDeviceList(IReadOnlyList<DeviceDescription> allDevices)
    {
        var filtered = allDevices
            .Where(device => device.WavePlayerType == SelectedDriverType)
            .Where(device => SelectedMode != WizardMode.Hardware ||
                             SelectedDriverType != WavePlayerType.WASAPI ||
                             device.DeviceId is not null)
            .Select(device => SelectedMode == WizardMode.Hardware &&
                              device.WavePlayerType == WavePlayerType.WASAPI
                ? device with { IsExclusive = true, Latency = 3 }
                : device)
            .ToList();

        var previous = SelectedAudioDevice?.WavePlayerType == SelectedDriverType
            ? SelectedAudioDevice : _appSettings.Audio.PlaybackDevice;
        AvailableAudioDevices = new ObservableCollection<DeviceDescription>(filtered);
        SelectedAudioDevice = filtered.FirstOrDefault(d => DeviceComparer.Instance.Equals(d, previous)) ?? filtered.FirstOrDefault();

        if (SelectedMode == WizardMode.Hardware)
        {
            ShowHardwareDriverWarning = AvailableAudioDevices.Count == 0;
            HardwareDriverWarning = SelectedDriverType == WavePlayerType.ASIO
                ? UiText.Get("NoAsio") : UiText.Get("NoWasapi");
        }
        else
        {
            ShowHardwareDriverWarning = false;
        }
    }

}

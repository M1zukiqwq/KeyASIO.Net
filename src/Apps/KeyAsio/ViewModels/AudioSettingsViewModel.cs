using System.ComponentModel;
using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Application.Services;
using Microsoft.Extensions.Logging;

namespace KeyAsio.ViewModels;

public sealed record AudioDraft(DeviceDescription? Device, int SampleRate)
{
    public bool Matches(AudioDraft other) => DeviceComparer.AreSettingsEqual(Device, other.Device)
        && SampleRate == other.SampleRate;
}

public sealed partial class AudioSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ILogger<AudioSettingsViewModel> _logger;
    private readonly AppSettings _settings;
    private readonly IAudioDeviceManager _devices;
    private IReadOnlyList<DeviceDescription> _all = [];
    private AudioDraft _baseline;
    private int _generation;
    private bool _disposed;
    private bool _binding;
    private bool _applying;
    private bool _conflict;
    private string? _loadError;

    public AudioSettingsViewModel(ILogger<AudioSettingsViewModel> logger, AppSettings settings,
        IAudioDeviceManager devices, AudioRuntimeViewModel runtime)
    {
        _logger = logger;
        _settings = settings;
        _devices = devices;
        Runtime = runtime;
        _baseline = Configured;
        _devices.AvailableDevicesChanged += DevicesChanged;
        Runtime.Changed += OnRuntimeChanged;
        Runtime.PropertyChanged += OnRuntimePropertyChanged;
        LocalizationService.Instance.PropertyChanged += LanguageChanged;
        Restore(_baseline);
        Initialization = RefreshDevicesAsync();
    }

    public Task Initialization { get; }
    public AudioRuntimeViewModel Runtime { get; }
    public AppSettingsSyncPlayback AudioProcessing => _settings.Sync.Playback;
    public LimiterType[] AvailableLimiterTypes { get; } = Enum.GetValues<LimiterType>();
    public BalanceMode[] AvailableBalanceModes { get; } = Enum.GetValues<BalanceMode>();
    public int[] SupportedSampleRates { get; } = [44100, 48000, 96000, 192000];
    public WavePlayerType[] AvailableDriverTypes { get; } =
        [WavePlayerType.DirectSound, WavePlayerType.WASAPI, WavePlayerType.ASIO];

    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial bool HasUnsavedAudioChanges { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<DeviceDescription> AvailableAudioDevices { get; private set; } = [];
    [ObservableProperty] public partial WavePlayerType SelectedDriverType { get; set; }
    [ObservableProperty] public partial DeviceDescription? SelectedAudioDevice { get; set; }
    [ObservableProperty] public partial int TargetBufferSize { get; set; }
    [ObservableProperty] public partial int ForceAsioBufferSize { get; set; }
    [ObservableProperty] public partial bool IsExclusiveMode { get; set; }
    [ObservableProperty] public partial int SelectedSampleRate { get; set; }
    [ObservableProperty] public partial NotificationType InfoBarSeverity { get; private set; }
    [ObservableProperty] public partial string InfoBarTitle { get; private set; } = "";
    [ObservableProperty] public partial string InfoBarMessage { get; private set; } = "";

    public bool CanEdit => !IsLoading && Runtime.CanConfigure && !_applying;
    public bool IsAsio => SelectedDriverType == WavePlayerType.ASIO;
    public bool IsWasapi => SelectedDriverType == WavePlayerType.WASAPI;
    public bool IsOffline => SelectedAudioDevice != null && !_all.Contains(SelectedAudioDevice, DeviceComparer.Instance);

    private AudioDraft Configured => new(_settings.Audio.PlaybackDevice, _settings.Audio.SampleRate);
    private AudioDraft Draft => new(SelectedAudioDevice is not { } device ? null : device with
    {
        Latency = TargetBufferSize,
        IsExclusive = IsWasapi && IsExclusiveMode,
        ForceASIOBufferSize = IsAsio ? (ushort)Math.Clamp(ForceAsioBufferSize, 0, 2048) : (ushort)0
    }, SelectedSampleRate);

    private int MinimumLatency => AudioDeviceOperationCoordinator.MinimumLatency(SelectedDriverType, IsExclusiveMode);

    private bool CanApply() => CanEdit && !_conflict && HasUnsavedAudioChanges &&
        _loadError == null && !IsOffline && SelectedAudioDevice?.WavePlayerType == SelectedDriverType &&
        SupportedSampleRates.Contains(SelectedSampleRate) && TargetBufferSize >= MinimumLatency && TargetBufferSize <= 200 &&
        ForceAsioBufferSize is >= 0 and <= 2048;

    [RelayCommand(CanExecute = nameof(CanApply))]
    public async Task<bool> ApplyAudioSettings()
    {
        if (!CanApply() || !_baseline.Matches(Configured)) return false;
        var submitted = Draft;
        _applying = true;
        Update();
        try
        {
            if (!await Runtime.ApplyAsync(submitted.Device!, submitted.SampleRate)) return false;
            _baseline = submitted;
            return Draft.Matches(submitted);
        }
        finally
        {
            _applying = false;
            Update();
        }
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    public void DiscardAudioSettings()
    {
        if (_applying) return;
        _baseline = Configured;
        _conflict = false;
        Restore(_baseline);
    }

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private Task RefreshDevices() => RefreshDevicesAsync(true);

    private void DevicesChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) _ = RefreshDevicesAsync();
    }, DispatcherPriority.Background);

    public async Task RefreshDevicesAsync(bool invalidate = false)
    {
        var generation = ++_generation;
        IsLoading = true;
        Update();
        try
        {
            if (invalidate) _devices.ClearCache();
            var devices = await _devices.GetCachedAvailableDevicesAsync();
            if (generation != _generation) return;
            _all = devices;
            _loadError = null;
            Restore(Draft, SelectedDriverType);
        }
        catch (Exception e)
        {
            if (generation != _generation) return;
            _loadError = e.Message;
            _logger.LogError(e, "Device enumeration failed");
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoading = false;
                Update();
            }
        }
    }

    private void Restore(AudioDraft values, WavePlayerType? driver = null)
    {
        _binding = true;
        try
        {
            SelectedDriverType = driver ?? values.Device?.WavePlayerType ?? WavePlayerType.WASAPI;
            Populate(values.Device, false);
            SelectedSampleRate = values.SampleRate;
            ReadOptions(values.Device);
        }
        finally { _binding = false; }
        Update();
    }

    private void Populate(DeviceDescription? preferred, bool chooseFirst)
    {
        var filtered = _all.Where(d => d.WavePlayerType == SelectedDriverType).ToList();
        var selected = filtered.FirstOrDefault(d => DeviceComparer.Instance.Equals(d, preferred));
        if (preferred != null && selected == null)
        {
            selected = preferred;
            filtered.Insert(0, selected);
        }
        AvailableAudioDevices = filtered;
        SelectedAudioDevice = selected ?? (chooseFirst ? filtered.FirstOrDefault() : null);
    }

    private void ReadOptions(DeviceDescription? value)
    {
        TargetBufferSize = value?.Latency ?? 0;
        if (value is { WavePlayerType: WavePlayerType.DirectSound, Latency: 0 } &&
            !DeviceComparer.Instance.Equals(_baseline.Device, value)) TargetBufferSize = 20;
        IsExclusiveMode = value?.IsExclusive ?? false;
        ForceAsioBufferSize = value?.ForceASIOBufferSize ?? 0;
    }

    partial void OnSelectedDriverTypeChanged(WavePlayerType value)
    {
        if (_binding) return;
        _binding = true;
        try
        {
            var saved = _baseline.Device?.WavePlayerType == value ? _baseline.Device : null;
            Populate(saved, true);
            ReadOptions(saved ?? SelectedAudioDevice);
        }
        finally { _binding = false; }
        Update();
    }

    partial void OnSelectedAudioDeviceChanged(DeviceDescription? value)
    {
        if (_binding) return;
        ReadOptions(DeviceComparer.Instance.Equals(_baseline.Device, value) ? _baseline.Device : value);
        Update();
    }

    partial void OnSelectedSampleRateChanged(int value) => Update();
    partial void OnTargetBufferSizeChanged(int value) => Update();
    partial void OnForceAsioBufferSizeChanged(int value) => Update();
    partial void OnIsExclusiveModeChanged(bool value)
    {
        if (!_binding && TargetBufferSize < MinimumLatency) TargetBufferSize = MinimumLatency;
        Update();
    }
    private void LanguageChanged(object? sender, PropertyChangedEventArgs e) => Update();

    private void OnRuntimeChanged()
    {
        if (!_applying && !_baseline.Matches(Configured))
        {
            if (HasUnsavedAudioChanges) _conflict = true;
            else DiscardAudioSettings();
        }
        Update();
    }

    private void OnRuntimePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Runtime.CanConfigure)) Update();
    }

    private void Update()
    {
        if (_binding) return;
        HasUnsavedAudioChanges = _conflict || !Draft.Matches(_baseline);
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(IsAsio));
        OnPropertyChanged(nameof(IsWasapi));
        OnPropertyChanged(nameof(IsOffline));
        ApplyAudioSettingsCommand.NotifyCanExecuteChanged();
        DiscardAudioSettingsCommand.NotifyCanExecuteChanged();
        RefreshDevicesCommand.NotifyCanExecuteChanged();
        var hasAsio = _all.Any(d => d.WavePlayerType == WavePlayerType.ASIO);
        var (title, message, severity) = (_conflict, _loadError, IsOffline, SelectedAudioDevice, SelectedDriverType) switch
        {
            (true, _, _, _, _) => ("Audio_InfoBar_Title_Attention", "AudioConflict", NotificationType.Warning),
            (_, not null, _, _, _) => ("Audio_InfoBar_Title_Error", "DeviceLoadFailed", NotificationType.Error),
            (_, _, true, _, _) => ("Audio_InfoBar_Title_Attention", "DeviceOffline", NotificationType.Warning),
            (_, _, _, null, _) => ("Audio_InfoBar_Title_Attention", "SelectOutput", NotificationType.Information),
            _ when TargetBufferSize < MinimumLatency => ("Audio_InfoBar_Title_Attention", "LatencyHint", NotificationType.Warning),
            (_, _, _, _, WavePlayerType.ASIO) => ("Audio_InfoBar_Title_Ready", "Audio_InfoBar_Message_AsioReady", NotificationType.Success),
            (_, _, _, _, WavePlayerType.DirectSound) => ("Audio_InfoBar_Title_Attention", hasAsio
                ? "Audio_InfoBar_Message_DirectSound_AsioAvailable" : "Audio_InfoBar_Message_DirectSound_WasapiAvailable", NotificationType.Warning),
            _ when hasAsio => ("Audio_InfoBar_Title_Suggestion", "Audio_InfoBar_Message_AsioDetected", NotificationType.Information),
            _ when IsExclusiveMode => ("Audio_InfoBar_Title_Ready", "Audio_InfoBar_Message_WasapiExclusiveReady", NotificationType.Success),
            _ => ("Audio_InfoBar_Title_Attention", "Audio_InfoBar_Message_WasapiNonExclusive", NotificationType.Warning)
        };
        InfoBarTitle = UiText.Get(title);
        InfoBarMessage = UiText.Get(message);
        InfoBarSeverity = severity;
    }

    public void Dispose()
    {
        _disposed = true;
        _generation++;
        _devices.AvailableDevicesChanged -= DevicesChanged;
        Runtime.Changed -= OnRuntimeChanged;
        Runtime.PropertyChanged -= OnRuntimePropertyChanged;
        LocalizationService.Instance.PropertyChanged -= LanguageChanged;
    }
}

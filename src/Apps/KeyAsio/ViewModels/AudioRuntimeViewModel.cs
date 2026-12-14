using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KeyAsio.Application.Localization;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Lang;
using SukiUI.Toasts;

namespace KeyAsio.ViewModels;

public sealed partial class AudioRuntimeViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IAudioDeviceOperationCoordinator _operations;
    private readonly ISukiToastManager _toasts;
    private bool _disposed;
    private TaskCompletionSource? _pending;
    public Task PendingOperation => _pending?.Task ?? Task.CompletedTask;

    private void BeginOperation()
    {
        _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IsBusy = true;
    }

    private void EndOperation()
    {
        var pending = _pending;
        _pending = null;
        IsBusy = false;
        pending?.TrySetResult();
    }

    public AudioRuntimeViewModel(AppSettings settings, IPlaybackEngine engine,
        IAudioDeviceOperationCoordinator operations, ISukiToastManager toasts)
    {
        _settings = settings;
        PlaybackEngine = engine;
        _operations = operations;
        _toasts = toasts;
        _operations.Completed += OnCompleted;
        engine.DeviceStarted += OnStarted;
        engine.DeviceStopped += OnStopped;
        engine.DeviceError += OnError;
        Refresh();
    }

    public event Action? Changed;
    public IPlaybackEngine PlaybackEngine { get; }
    public DeviceDescription? ActiveDevice => PlaybackEngine.CurrentDeviceDescription;
    public bool HasConfiguredDevice => _settings.Audio.PlaybackDevice != null;
    public bool HasOutput => ActiveDevice != null;
    public bool IsAsio => ActiveDevice?.WavePlayerType == WavePlayerType.ASIO;
    public bool IsPreview => _operations.IsPreviewActive;
    public bool HasError => DeviceErrorMessage != null;
    public bool CanConfigure => !IsBusy && !IsPreview && !_operations.IsBusy;
    public bool ShowBusy => IsBusy && !HasOutput && !HasError;
    public bool ShowEmpty => !HasOutput && !HasError && !IsBusy;
    public bool ShowFailureDetails => !HasOutput && HasError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfigure), nameof(ShowEmpty), nameof(ShowBusy))]
    [NotifyCanExecuteChangedFor(nameof(ReloadAudioDeviceCommand), nameof(ClearAudioDeviceCommand), nameof(OpenAsioPanelCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string FramesPerBuffer { get; set; } = "—";

    [ObservableProperty]
    public partial string AsioOutputLatency { get; set; } = "—";

    [ObservableProperty]
    public partial string AsioRenderTime { get; set; } = "—";

    [ObservableProperty]
    public partial string AsioKeyTime { get; set; } = "—";

    [ObservableProperty]
    public partial string? AsioKeyDetails { get; set; }

    [ObservableProperty]
    public partial long AsioOverruns { get; set; }

    [ObservableProperty]
    public partial string? DeviceErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? DeviceFullErrorMessage { get; set; }


    private bool CanManage() => CanConfigure && HasConfiguredDevice;
    private bool CanOpenPanel() => IsAsio && CanConfigure;

    [RelayCommand(CanExecute = nameof(CanOpenPanel))]
    private async Task OpenAsioPanel()
    {
        if (!CanOpenPanel()) return;
        BeginOperation();
        try { await PlaybackEngine.ShowAsioControlPanelAsync(); }
        catch (Exception e) { ShowFailure(e.Message); }
        finally { EndOperation(); }
    }

    [RelayCommand(CanExecute = nameof(CanManage))]
    private Task ReloadAudioDevice() => RunAsync(() => _operations.ReloadAsync());

    [RelayCommand(CanExecute = nameof(CanManage))]
    private Task ClearAudioDevice() => RunAsync(() => _operations.ClearAsync());

    public Task<bool> InitializeAsync() => RunAsync(() => _operations.InitializeConfiguredAsync());

    public Task<bool> ApplyAsync(DeviceDescription device, int rate) =>
        RunAsync(() => _operations.ApplyAsync(device, rate));

    private async Task<bool> RunAsync(Func<Task<AudioDeviceOperationResult>> operation)
    {
        if (!CanConfigure) return false;
        BeginOperation();
        try
        {
            var result = await operation();
            if (!result.IsSuccess) ShowFailure(DeviceErrorMessage ?? result.Error?.Message ?? "");
            return result.IsSuccess;
        }
        catch (Exception e)
        {
            ShowFailure(e.Message);
            return false;
        }
        finally { EndOperation(); }
    }

    private void OnCompleted(AudioDeviceOperationResult result) => OnUi(() =>
    {
        var error = result.WasRolledBack && result.Error is OperationCanceledException ? null : result.Error;
        DeviceErrorMessage = error?.Message;
        DeviceFullErrorMessage = error?.ToString();
        if (error != null && result.WasRolledBack && result.ActiveDevice != null)
            DeviceErrorMessage += " " + UiText.Get("PlaybackRestored");
        if (result.SettingsRestoreError != null)
            DeviceFullErrorMessage += Environment.NewLine + result.SettingsRestoreError;
        if (result.RollbackError != null)
        {
            DeviceErrorMessage += " " + UiText.Get("RollbackFailed", result.RollbackError.Message);
            DeviceFullErrorMessage += Environment.NewLine + result.RollbackError;
        }
        Refresh();
    });

    private void OnStarted(DeviceDescription device)
    {
        if (!_operations.IsBusy) OnUi(Refresh);
    }

    private void OnStopped()
    {
        if (!_operations.IsBusy) OnUi(Refresh);
    }

    private void OnError(Exception error)
    {
        // A transaction publishes its own error after rollback.
        if (_operations.IsBusy) return;
        OnUi(() =>
        {
            DeviceErrorMessage = error.Message;
            DeviceFullErrorMessage = error.ToString();
            Refresh();
            ShowFailure(error.Message);
        });
    }

    private void OnUi(Action update)
    {
        if (Dispatcher.UIThread.CheckAccess()) { if (!_disposed) update(); }
        else Dispatcher.UIThread.Post(() => { if (!_disposed) update(); });
    }

    private void ShowFailure(string message) => _toasts.CreateToast()
        .WithTitle(UiText.Get("DeviceFault")).WithContent(message)
        .OfType(NotificationType.Error).Dismiss().ByClicking().Queue();

    private void Refresh()
    {
        OnPropertyChanged(nameof(ActiveDevice));
        OnPropertyChanged(nameof(HasConfiguredDevice));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(IsAsio));
        OnPropertyChanged(nameof(IsPreview));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowBusy));
        OnPropertyChanged(nameof(ShowFailureDetails));
        OnPropertyChanged(nameof(CanConfigure));
        ReloadAudioDeviceCommand.NotifyCanExecuteChanged();
        ClearAudioDeviceCommand.NotifyCanExecuteChanged();
        OpenAsioPanelCommand.NotifyCanExecuteChanged();
        RefreshAsioTiming();
        Changed?.Invoke();
    }

    internal void RefreshAsioTiming()
    {
        if (PlaybackEngine.CurrentDeviceDescription is not { WavePlayerType: WavePlayerType.ASIO } device) return;

        var requested = device.ForceASIOBufferSize;
        FramesPerBuffer = requested != 0 && requested != device.AsioBufferFrames
            ? $"{requested} → {device.AsioBufferFrames}"
            : device.AsioBufferFrames.ToString();
        AsioOutputLatency = device.AsioActualSamples < 0 ? "—" : $"{device.AsioLatencyMs:F2} ms";
        var stats = PlaybackEngine.Timing?.Read() ?? default;
        AsioRenderTime = $"{stats.RenderP99Us:F1} / {stats.RenderP999Us:F1} µs";
        AsioOverruns = stats.Overruns;
        AsioKeyTime = stats.SampledHits == 0 ? "—" : $"{stats.KeyToFillP99Ms:F2} ms";
        AsioKeyDetails = stats.SampledHits == 0 ? null : string.Format(SR.Audio_AsioKeyHint,
            stats.DispatchP99Ms, stats.QueueP99Ms, stats.SampledHits);
    }


    public void Dispose()
    {
        _disposed = true;
        _operations.Completed -= OnCompleted;
        PlaybackEngine.DeviceStarted -= OnStarted;
        PlaybackEngine.DeviceStopped -= OnStopped;
        PlaybackEngine.DeviceError -= OnError;
    }
}

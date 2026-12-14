using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Sync.Abstractions;
using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace KeyAsio.Application.Services;

public sealed record AudioDeviceOperationResult(
    bool IsSuccess,
    DeviceDescription? ActiveDevice,
    Exception? Error = null,
    Exception? RollbackError = null)
{
    public bool WasRolledBack { get; init; }
    public Exception? SettingsRestoreError { get; init; }
}

public interface IAudioDeviceOperationCoordinator
{
    Task<AudioDeviceOperationResult> InitializeConfiguredAsync(CancellationToken cancellationToken = default);

    Task<AudioDeviceOperationResult> ApplyAsync(
        DeviceDescription? device,
        int sampleRate,
        CancellationToken cancellationToken = default);

    Task<AudioDeviceOperationResult> ReloadAsync(CancellationToken cancellationToken = default);

    bool IsPreviewActive { get; }
    bool IsBusy { get; }
    event Action<AudioDeviceOperationResult>? Completed;
    Task<AudioDeviceOperationResult> PreviewAsync(Guid owner, DeviceDescription device, int sampleRate,
        CancellationToken cancellationToken = default);
    Task<AudioDeviceOperationResult> CancelPreviewAsync(Guid owner, CancellationToken cancellationToken = default);
    Task<AudioDeviceOperationResult> CommitPreviewAsync(Guid owner, Action<DeviceDescription, int> commit,
        CancellationToken cancellationToken = default);

    Task<AudioDeviceOperationResult> ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Owns the complete audio-device transition. Operations are serialized and
/// settings are committed only after the requested device is running.
/// </summary>
public sealed class AudioDeviceOperationCoordinator : IAudioDeviceOperationCoordinator, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IAppSettingsPersistence _persistence;
    private readonly IPlaybackEngine _engine;
    private readonly IGameplayAudioCache _gameplayAudio;
    private readonly ILogger<AudioDeviceOperationCoordinator> _logger;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public AudioDeviceOperationCoordinator(
        AppSettings settings,
        IAppSettingsPersistence persistence,
        IPlaybackEngine engine,
        IGameplayAudioCache gameplayAudio,
        ILogger<AudioDeviceOperationCoordinator> logger)
    {
        _settings = settings;
        _persistence = persistence;
        _engine = engine;
        _gameplayAudio = gameplayAudio;
        _logger = logger;
    }

    private sealed record Output(DeviceDescription? Device, int Rate);
    private sealed record Preview(Guid Owner, Output Original, Output Requested, Output Committed);
    private Preview? _preview;

    public bool IsPreviewActive => _preview != null;
    public bool IsBusy => _operationGate.CurrentCount == 0;
    public event Action<AudioDeviceOperationResult>? Completed;

    private Output Configured => new(_settings.Audio.PlaybackDevice, _settings.Audio.SampleRate);
    private Output Current => _engine.CurrentDevice is null
        ? new(null, _settings.Audio.SampleRate)
        : new(_engine.CurrentDeviceDescription, _engine.SourceWaveFormat.SampleRate);

    public Task<AudioDeviceOperationResult> InitializeConfiguredAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() => Current.Device != null || Configured.Device is null
            ? Task.FromResult(Success())
            : TransitionAsync(Configured, false, cancellationToken), cancellationToken);

    public Task<AudioDeviceOperationResult> ApplyAsync(DeviceDescription? device, int sampleRate,
        CancellationToken cancellationToken = default) =>
        RunAsync(() => TransitionAsync(Validate(device, sampleRate), true, cancellationToken), cancellationToken);

    // Read the target only after obtaining the gate. A queued apply can change both values.
    public Task<AudioDeviceOperationResult> ReloadAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() => TransitionAsync(Configured, false, cancellationToken), cancellationToken);

    public Task<AudioDeviceOperationResult> ClearAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() => TransitionAsync(new(null, Configured.Rate), true, cancellationToken), cancellationToken);

    public Task<AudioDeviceOperationResult> PreviewAsync(Guid owner, DeviceDescription device, int sampleRate,
        CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            var preview = new Preview(owner, Current, Validate(device, sampleRate), Configured);
            var result = await TransitionAsync(preview.Requested, false, cancellationToken);
            if (result.IsSuccess) _preview = preview;
            return result;
        }, cancellationToken);

    public Task<AudioDeviceOperationResult> CancelPreviewAsync(Guid owner, CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            if (_preview is not { } preview) return Success();
            _preview = null;
            try { await SwitchAsync(preview.Original, CancellationToken.None); }
            finally { InvalidateGameplayAudio(); }
            return Success();
        }, cancellationToken, owner);

    public Task<AudioDeviceOperationResult> CommitPreviewAsync(Guid owner, Action<DeviceDescription, int> commit,
        CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            var preview = _preview ?? throw new InvalidOperationException("No audio preview to commit.");
            _preview = null;
            try
            {
                var output = preview.Requested;
                if (Configured != preview.Committed || _engine.CurrentDevice == null ||
                    !DeviceComparer.AreSettingsEqual(Current.Device, output.Device) || Current.Rate != output.Rate)
                    throw new InvalidOperationException("The output changed during the preview.");

                // The caller commits all wizard fields as one reversible change.
                commit(output.Device!, output.Rate);
                return Success();
            }
            catch (Exception error)
            {
                return await RestoreAsync(error, preview.Original, false);
            }
        }, cancellationToken, owner);

    private static Output Validate(DeviceDescription? device, int rate)
    {
        if (device is null || device.WavePlayerType is not
            (WavePlayerType.ASIO or WavePlayerType.WASAPI or WavePlayerType.DirectSound))
            throw new ArgumentException("Select an available output device.", nameof(device));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
        if (device.Latency < MinimumLatency(device.WavePlayerType, device.IsExclusive))
            throw new ArgumentOutOfRangeException(nameof(device), "The output latency is too low for this mode.");
        return new(device, rate);
    }

    public static int MinimumLatency(WavePlayerType type, bool exclusive) => type switch
    {
        WavePlayerType.DirectSound => 1,
        WavePlayerType.WASAPI when exclusive => 3,
        _ => 0
    };

    private AudioDeviceOperationResult Success() => new(true, _engine.CurrentDeviceDescription);

    private async Task<AudioDeviceOperationResult> RunAsync(Func<Task<AudioDeviceOperationResult>> action,
        CancellationToken token, Guid? owner = null)
    {
        await _operationGate.WaitAsync(token);
        AudioDeviceOperationResult result;
        try
        {
            if (_preview != null && _preview.Owner != owner)
                throw new InvalidOperationException("Finish the current audio preview first.");
            result = await action();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Audio operation failed");
            result = new(false, _engine.CurrentDeviceDescription, error);
        }
        finally
        {
            _operationGate.Release();
        }

        try { Completed?.Invoke(result); }
        catch (Exception e) { _logger.LogWarning(e, "Audio observer failed"); }
        return result;
    }

    private async Task<AudioDeviceOperationResult> TransitionAsync(Output target, bool persist, CancellationToken token)
    {
        var original = Current;
        var saved = Configured;
        var writing = false;
        try
        {
            await SwitchAsync(target, token);
            token.ThrowIfCancellationRequested();
            if (persist)
            {
                writing = true;
                SetConfiguration(target);
                _persistence.Save();
            }
            InvalidateGameplayAudio();
            return Success();
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Audio transition failed for {Device}", target.Device?.FriendlyName);
            if (writing) SetConfiguration(saved);
            return await RestoreAsync(error, original, writing);
        }
    }

    private void SetConfiguration(Output output)
    {
        _settings.Audio.PlaybackDevice = output.Device;
        _settings.Audio.SampleRate = output.Rate;
    }

    private async Task<AudioDeviceOperationResult> RestoreAsync(Exception error, Output original, bool restoreFile)
    {
        Exception? rollbackError = null;
        try { await SwitchAsync(original, CancellationToken.None); }
        catch (Exception e) { rollbackError = e; }
        Exception? settingsError = null;
        if (restoreFile)
        {
            try { _persistence.Save(); }
            catch (Exception e)
            {
                settingsError = e;
                _logger.LogError(e, "Could not persist the original settings after rollback");
            }
        }

        if (rollbackError != null) _logger.LogCritical(rollbackError, "Audio rollback failed");
        InvalidateGameplayAudio();
        return new(false, _engine.CurrentDeviceDescription, error, rollbackError)
            { WasRolledBack = rollbackError == null, SettingsRestoreError = settingsError };
    }

    // AudioEngine creates and reuses its own STA when invoked off the UI context.
    private Task SwitchAsync(Output target, CancellationToken token) => Task.Run(async () =>
    {
        await StopCurrentDeviceAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        StartRequestedDevice(target.Device, target.Rate);
    }, token);

    public void Dispose() => _operationGate.Dispose();

    private void StartRequestedDevice(DeviceDescription? device, int sampleRate)
    {
        if (device is null)
        {
            return;
        }

        _engine.LimiterType = _settings.Sync.Playback.LimiterType;
        _engine.MainVolume = _settings.Audio.MasterVolume / 100f;
        _engine.MusicVolume = _settings.Audio.MusicVolume / 100f;
        _engine.EffectVolume = _settings.Audio.EffectVolume / 100f;
        _engine.StartDevice(device, new WaveFormat(sampleRate, 2));
    }

    private async Task StopCurrentDeviceAsync(CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_engine.CurrentDevice is null) return;

            try
            {
                _engine.StopDevice();
                return;
            }
            catch (Exception exception) when (attempt < maxAttempts)
            {
                _logger.LogWarning(exception,
                    "Failed to stop the audio device on attempt {Attempt}; retrying",
                    attempt);
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void InvalidateGameplayAudio()
    {
        try
        {
            _gameplayAudio.ClearCaches();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Failed to invalidate gameplay audio caches after a device transition");
        }
    }
}

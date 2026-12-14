using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Sync;
using KeyAsio.Sync.Sources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Cli;

public sealed class HeadlessEngineHostedService : IHostedService
{
    private readonly ILogger<HeadlessEngineHostedService> _logger;
    private readonly CliOptions _options;
    private readonly AppSettings _appSettings;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly IAudioDeviceOperationCoordinator _audioCoordinator;
    private readonly MemorySyncBridge _memorySyncBridge;
    private readonly RtssMonitorService _rtssMonitorService;
    private readonly KeyboardBindingInitializer _keyboardBindingInitializer;
    private readonly IPluginManager _pluginManager;
    private readonly SyncController _syncController;
    private readonly SkinManager _skinManager;
    private bool _started;

    public HeadlessEngineHostedService(
        ILogger<HeadlessEngineHostedService> logger,
        CliOptions options,
        AppSettings appSettings,
        IPlaybackEngine playbackEngine,
        IAudioDeviceOperationCoordinator audioCoordinator,
        MemorySyncBridge memorySyncBridge,
        RtssMonitorService rtssMonitorService,
        KeyboardBindingInitializer keyboardBindingInitializer,
        IPluginManager pluginManager,
        SyncController syncController,
        SkinManager skinManager)
    {
        _logger = logger;
        _options = options;
        _appSettings = appSettings;
        _playbackEngine = playbackEngine;
        _audioCoordinator = audioCoordinator;
        _memorySyncBridge = memorySyncBridge;
        _rtssMonitorService = rtssMonitorService;
        _keyboardBindingInitializer = keyboardBindingInitializer;
        _pluginManager = pluginManager;
        _syncController = syncController;
        _skinManager = skinManager;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting KeyASIO headless backend using config: {ConfigPath}",
            Path.GetFullPath(_options.ConfigPath));

        try
        {
            SimdAudioConverter.EnableAvx512 = _appSettings.Performance.EnableAvx512;
            ProfessionalBalanceProvider.EnableAvx512 = _appSettings.Performance.EnableAvx512;

            ApplyAudioSettings();

            _ = _rtssMonitorService;

            _memorySyncBridge.Start();
            _keyboardBindingInitializer.Setup();
            _keyboardBindingInitializer.RegisterAllKeys();

            if (!_options.DisablePlugins)
            {
                _pluginManager.LoadPlugins(AppDomain.CurrentDomain.BaseDirectory, "KeyAsio.Plugins.*.dll",
                    SearchOption.TopDirectoryOnly);
                _pluginManager.InitializePlugins();
                _pluginManager.StartupPlugins();
            }
            else
            {
                _logger.LogInformation("Plugin loading skipped (--no-plugins).");
            }

            _syncController.Start();
            _skinManager.Start();

            if (_appSettings.Audio.PlaybackDevice is null)
            {
                _logger.LogWarning("No playbackDevice is configured in JSON; audio output will remain inactive.");
            }
            else
            {
                var result = await _audioCoordinator.InitializeConfiguredAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    var message = result.Error?.Message ?? "Failed to initialize configured audio device.";
                    _logger.LogError(result.Error, "Audio device initialization failed: {Message}", message);
                    throw result.Error ?? new InvalidOperationException(message);
                }

                if (result.ActiveDevice is { } active)
                {
                    _logger.LogInformation(
                        "Audio device started: {Driver} ({DeviceId}) @ {SampleRate} Hz (Latency={Latency}ms, ASIOFrames={AsioFrames})",
                        active.WavePlayerType,
                        active.DeviceId ?? active.FriendlyName ?? "Default",
                        _appSettings.Audio.SampleRate,
                        active.Latency,
                        active.AsioBufferFrames);
                }
            }

            _started = true;
            _logger.LogInformation(
                "KeyASIO CLI backend is running (EnableSync={EnableSync}, Stable={Stable}, Lazer={Lazer}, RawInput={RawInput}). Press Ctrl+C to stop.",
                _appSettings.Sync.EnableSync,
                _appSettings.Sync.Stable.Enabled,
                _appSettings.Sync.Lazer.Enabled,
                _appSettings.Input.UseRawInput);
        }
        catch
        {
            await StopInternalAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_started) return;
        _started = false;

        _logger.LogInformation("Stopping KeyASIO headless backend...");
        await StopInternalAsync().ConfigureAwait(false);
        _logger.LogInformation("KeyASIO headless backend stopped.");
    }

    private void ApplyAudioSettings()
    {
        var audio = _appSettings.Audio;
        int maxVolume = audio.EnableExtendedVolume ? 150 : 100;
        _playbackEngine.MainVolume = Math.Clamp(audio.MasterVolume, 0, maxVolume) / 100f;
        _playbackEngine.MusicVolume = Math.Clamp(audio.MusicVolume, 0, maxVolume) / 100f;
        _playbackEngine.EffectVolume = Math.Clamp(audio.EffectVolume, 0, maxVolume) / 100f;
        _playbackEngine.LimiterType = _appSettings.Sync.Playback.LimiterType;
    }

    private async Task StopInternalAsync()
    {
        try { _keyboardBindingInitializer.Dispose(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error disposing keyboard hook."); }

        try { _syncController.Stop(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error stopping sync controller."); }

        try { await _memorySyncBridge.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error stopping memory sync bridge."); }

        try { _playbackEngine.StopDevice(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Error stopping audio device."); }
    }
}

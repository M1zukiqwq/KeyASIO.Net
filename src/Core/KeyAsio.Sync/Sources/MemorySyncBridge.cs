using System.ComponentModel;
using System.Text;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Sync.Sources.Lazer;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Sources;

public class MemorySyncBridge
{
    private readonly GameSyncSourceCoordinator _sourceCoordinator;
    private readonly StableMemoryGameSyncSource _stableSource;
    private readonly LazerMemoryGameSyncSource _lazerSource;
    private readonly SyncSessionContext _syncSessionContext;
    private readonly AppSettings _appSettings;
    private readonly ILogger<MemorySyncBridge> _logger;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private bool _initialized;
    private bool _isRunning;
    private bool _stableEnabled = true;
    private bool _lazerEnabled = true;
    private volatile bool _isStopping;

    public MemorySyncBridge(
        GameSyncSourceCoordinator sourceCoordinator,
        StableMemoryGameSyncSource stableSource,
        LazerMemoryGameSyncSource lazerSource,
        SyncSessionContext syncSessionContext,
        AppSettings appSettings,
        ILogger<MemorySyncBridge> logger)
    {
        _sourceCoordinator = sourceCoordinator;
        _stableSource = stableSource;
        _lazerSource = lazerSource;
        _syncSessionContext = syncSessionContext;
        _appSettings = appSettings;
        _logger = logger;
    }

    public void Start()
    {
        if (_initialized) return;
        _initialized = true;

        _appSettings.Sync.PropertyChanged += OnSyncSettingsChanged;
        _appSettings.Sync.Stable.PropertyChanged += OnStableSettingsChanged;
        _appSettings.Sync.Lazer.PropertyChanged += OnLazerSettingsChanged;
        _lazerSource.AvailabilityChanged += OnLazerSourceAvailabilityChanged;

        ConfigureSourceIntervals();
        _sourceCoordinator.PreferredClient = _appSettings.Sync.PreferredClient;
        _stableEnabled = _appSettings.Sync.Stable.Enabled;
        _lazerEnabled = _appSettings.Sync.Lazer.Enabled;
        _sourceCoordinator.SetClientEnabledState(GameClientType.Stable, _stableEnabled);
        _sourceCoordinator.SetClientEnabledState(GameClientType.Lazer, _lazerEnabled);

        _logger.LogInformation("Initial EnableSync state: {State} (Stable={Stable}, Lazer={Lazer}, Preferred={Preferred})",
            _appSettings.Sync.EnableSync, _stableEnabled, _lazerEnabled, _appSettings.Sync.PreferredClient);
        _logger.LogInformation("Initial EnableMixSync state: {State}", _appSettings.Sync.EnableMixSync);

        PendingTransition = ReconcileAsync();
    }

    public async Task StopAsync()
    {
        if (!_initialized) return;
        _initialized = false;

        _appSettings.Sync.PropertyChanged -= OnSyncSettingsChanged;
        _appSettings.Sync.Stable.PropertyChanged -= OnStableSettingsChanged;
        _appSettings.Sync.Lazer.PropertyChanged -= OnLazerSettingsChanged;
        _lazerSource.AvailabilityChanged -= OnLazerSourceAvailabilityChanged;

        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopScanningAsync().ConfigureAwait(false);
        }
        finally
        {
            _transition.Release();
        }
    }

    private void OnStableSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsSyncStable.GeneralScanInterval)
            or nameof(AppSettingsSyncStable.TimingScanInterval))
        {
            ConfigureStableIntervals();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncStable.Enabled))
        {
            PendingTransition = ReconcileAsync();
        }
    }

    private void OnLazerSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsSyncLazer.GeneralScanInterval)
            or nameof(AppSettingsSyncLazer.TimingScanInterval))
        {
            ConfigureLazerIntervals();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncLazer.Enabled))
        {
            PendingTransition = ReconcileAsync();
        }
    }

    private void ConfigureSourceIntervals()
    {
        ConfigureStableIntervals();
        ConfigureLazerIntervals();
    }

    private void ConfigureStableIntervals()
    {
        var general = Math.Clamp(_appSettings.Sync.Stable.GeneralScanInterval, 1, 1000);
        var timing = Math.Clamp(_appSettings.Sync.Stable.TimingScanInterval, 1, 1000);
        _stableSource.ConfigureIntervals(general, timing);
    }

    private void ConfigureLazerIntervals()
    {
        var general = Math.Clamp(
            _appSettings.Sync.Lazer.GeneralScanInterval,
            AppSettingsSyncLazer.MinimumGeneralScanIntervalMs,
            1000);
        var timing = Math.Clamp(_appSettings.Sync.Lazer.TimingScanInterval, 1, 1000);
        _lazerSource.ConfigureIntervals(general, timing);
    }

    private void OnLazerSourceAvailabilityChanged(IGameSyncSource source, bool isAvailable)
    {
        if (_isStopping) return;

        UpdateStableSuppression();
    }

    private void UpdateStableSuppression()
    {
        var suppressStable = _lazerSource.IsAvailable &&
                             _appSettings.Sync.Lazer.Enabled &&
                             _appSettings.Sync.PreferredClient == GameClientType.Lazer;
        _stableSource.SetMemoryScanSuppressed(suppressStable);
    }

    private void OnSyncSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSync.EnableSync))
        {
            PendingTransition = ReconcileAsync();
        }
        else if (e.PropertyName == nameof(AppSettingsSync.PreferredClient))
        {
            _sourceCoordinator.PreferredClient = _appSettings.Sync.PreferredClient;
            UpdateStableSuppression();
        }
        else if (e.PropertyName == nameof(AppSettingsSync.EnableMixSync))
        {
            _logger.LogInformation("EnableMixSync changed to: {State}", _appSettings.Sync.EnableMixSync);
        }
    }

    public Task PendingTransition { get; private set; } = Task.CompletedTask;

    private async Task ReconcileAsync()
    {
        await _transition.WaitAsync();
        try
        {
            // A new request may arrive while a source is stopping. Only the latest choice matters.
            while (_isRunning != _appSettings.Sync.EnableSync ||
                   (_isRunning && (_stableEnabled != _appSettings.Sync.Stable.Enabled ||
                                   _lazerEnabled != _appSettings.Sync.Lazer.Enabled)))
            {
                if (_isRunning != _appSettings.Sync.EnableSync)
                {
                    if (_appSettings.Sync.EnableSync) StartScanning();
                    else await StopScanningAsync();
                }
                else if (_isRunning)
                {
                    var wantStable = _appSettings.Sync.Stable.Enabled;
                    if (_stableEnabled != wantStable)
                    {
                        _stableEnabled = wantStable;
                        await _sourceCoordinator.SetClientEnabledAsync(GameClientType.Stable, wantStable);
                    }

                    var wantLazer = _appSettings.Sync.Lazer.Enabled;
                    if (_lazerEnabled != wantLazer)
                    {
                        _lazerEnabled = wantLazer;
                        await _sourceCoordinator.SetClientEnabledAsync(GameClientType.Lazer, wantLazer);
                    }

                    UpdateStableSuppression();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to change sync state");
            _appSettings.Sync.EnableSync = _isRunning;
        }
        finally { _transition.Release(); }
    }

    private void StartScanning()
    {
        if (_isRunning) return;

        try
        {
            var player = EncodeUtils.FromBase64String(_appSettings.Logging.PlayerBase64 ?? "", Encoding.ASCII);
            _syncSessionContext.Username = player;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decode PlayerBase64 string.");
        }

        ConfigureSourceIntervals();
        _sourceCoordinator.PreferredClient = _appSettings.Sync.PreferredClient;
        _stableEnabled = _appSettings.Sync.Stable.Enabled;
        _lazerEnabled = _appSettings.Sync.Lazer.Enabled;
        _sourceCoordinator.SetClientEnabledState(GameClientType.Stable, _stableEnabled);
        _sourceCoordinator.SetClientEnabledState(GameClientType.Lazer, _lazerEnabled);
        _sourceCoordinator.Start();
        _isRunning = true;
        UpdateStableSuppression();
    }

    private async Task StopScanningAsync()
    {
        if (!_isRunning) return;

        _isStopping = true;
        try
        {
            await _sourceCoordinator.StopAsync();
        }
        finally
        {
            _stableSource.SetMemoryScanSuppressed(false);
            _isStopping = false;
            _isRunning = false;
        }
    }
}

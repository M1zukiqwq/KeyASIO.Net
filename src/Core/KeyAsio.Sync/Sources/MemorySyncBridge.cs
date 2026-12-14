using System.ComponentModel;
using System.Text;
using KeyAsio.Common;
using KeyAsio.Configuration;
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

        _appSettings.Sync.Scanning.PropertyChanged += OnScanningSettingsChanged;
        _appSettings.Sync.PropertyChanged += OnSyncSettingsChanged;
        _lazerSource.AvailabilityChanged += OnLazerSourceAvailabilityChanged;

        ConfigureSourceIntervals();

        _logger.LogInformation("Initial EnableSync state: {State}", _appSettings.Sync.EnableSync);
        _logger.LogInformation("Initial EnableMixSync state: {State}", _appSettings.Sync.EnableMixSync);

        PendingTransition = ReconcileAsync();
    }

    private void OnScanningSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsSyncScanning.GeneralScanInterval)
            or nameof(AppSettingsSyncScanning.TimingScanInterval))
        {
            ConfigureSourceIntervals();
        }
    }

    private void ConfigureSourceIntervals()
    {
        var general = _appSettings.Sync.Scanning.GeneralScanInterval;
        var timing = _appSettings.Sync.Scanning.TimingScanInterval;
        _stableSource.ConfigureIntervals(general, timing);
        _lazerSource.ConfigureIntervals(general, timing);
    }

    private void OnLazerSourceAvailabilityChanged(IGameSyncSource source, bool isAvailable)
    {
        if (_isStopping) return;

        _stableSource.SetMemoryScanSuppressed(isAvailable);
    }

    private void OnSyncSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSync.EnableSync))
        {
            PendingTransition = ReconcileAsync();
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
            while (_isRunning != _appSettings.Sync.EnableSync)
            {
                if (_appSettings.Sync.EnableSync) StartScanning();
                else await StopScanningAsync();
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
        _sourceCoordinator.Start();
        _isRunning = true;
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

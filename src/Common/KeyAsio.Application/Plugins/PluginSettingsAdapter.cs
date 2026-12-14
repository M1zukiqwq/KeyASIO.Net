using System.ComponentModel;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Sync;
using KeyAsio.Sync.Sources;

namespace KeyAsio.Application.Plugins;

public sealed class PluginSettingsAdapter : IPluginSettings, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IAppSettingsPersistence _persistence;
    private readonly SyncSessionContext? _syncSessionContext;
    private readonly GameSyncSourceCoordinator? _coordinator;
    private bool _lastEffectiveMixSync;

    public PluginSettingsAdapter(
        AppSettings settings,
        IAppSettingsPersistence persistence,
        SyncSessionContext? syncSessionContext = null,
        GameSyncSourceCoordinator? coordinator = null)
    {
        _settings = settings;
        _persistence = persistence;
        _syncSessionContext = syncSessionContext;
        _coordinator = coordinator;
        _lastEffectiveMixSync = MusicMixingEnabled;

        _settings.Sync.PropertyChanged += OnSyncSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged += OnLazerSettingsChanged;
        if (_coordinator != null)
        {
            _coordinator.ClientTypeChanged += OnClientTypeChanged;
        }
    }

    // Plugins see the active route during setup. The persisted settings remain unchanged.
    private bool? _previewMixing;

    private GameClientType ActiveClientType =>
        _syncSessionContext is { IsConnected: true }
            ? _syncSessionContext.ClientType
            : GameClientType.Stable;

    public void SetMixingPreview(bool? enabled)
    {
        _previewMixing = enabled;
        NotifyIfChanged();
    }

    public bool MusicMixingEnabled
    {
        get => _previewMixing ?? _settings.Sync.GetEffectiveMixSync(ActiveClientType);
        set
        {
            if (_previewMixing is null)
            {
                if (ActiveClientType == GameClientType.Lazer && _settings.Sync.Lazer.OverrideGameplaySettings)
                {
                    _settings.Sync.Lazer.EnableMixSync = value;
                }
                else
                {
                    _settings.Sync.EnableMixSync = value;
                }
            }
            else
            {
                SetMixingPreview(value);
            }
        }
    }

    public string? SkippedUpdateVersion { get; set; }

    public event EventHandler? MusicMixingEnabledChanged;

    public void Save() => _persistence.Save();

    public void Dispose()
    {
        _settings.Sync.PropertyChanged -= OnSyncSettingsChanged;
        _settings.Sync.Lazer.PropertyChanged -= OnLazerSettingsChanged;
        if (_coordinator != null)
        {
            _coordinator.ClientTypeChanged -= OnClientTypeChanged;
        }
    }

    private void OnSyncSettingsChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(AppSettingsSync.EnableMixSync))
        {
            NotifyIfChanged();
        }
    }

    private void OnLazerSettingsChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(AppSettingsSyncLazer.OverrideGameplaySettings)
            or nameof(AppSettingsSyncLazer.EnableMixSync))
        {
            NotifyIfChanged();
        }
    }

    private void OnClientTypeChanged(GameClientType _) => NotifyIfChanged();

    private void NotifyIfChanged()
    {
        var current = MusicMixingEnabled;
        if (current == _lastEffectiveMixSync) return;
        _lastEffectiveMixSync = current;
        MusicMixingEnabledChanged?.Invoke(this, EventArgs.Empty);
    }
}

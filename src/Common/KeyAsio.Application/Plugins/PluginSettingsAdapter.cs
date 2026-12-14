using System.ComponentModel;
using KeyAsio.Configuration;
using KeyAsio.Plugins.Contracts;

namespace KeyAsio.Application.Plugins;

public sealed class PluginSettingsAdapter : IPluginSettings, IDisposable
{
    private readonly AppSettings _settings;
    private readonly IAppSettingsPersistence _persistence;

    public PluginSettingsAdapter(AppSettings settings, IAppSettingsPersistence persistence)
    {
        _settings = settings;
        _persistence = persistence;
        _settings.Sync.PropertyChanged += OnSyncSettingsChanged;
    }

    // Plugins see the active route during setup. The persisted settings remain unchanged.
    private bool? _previewMixing;

    public void SetMixingPreview(bool? enabled)
    {
        var previous = MusicMixingEnabled;
        _previewMixing = enabled;
        if (previous != MusicMixingEnabled) MusicMixingEnabledChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool MusicMixingEnabled
    {
        get => _previewMixing ?? _settings.Sync.EnableMixSync;
        set
        {
            if (_previewMixing is null) _settings.Sync.EnableMixSync = value;
            else SetMixingPreview(value);
        }
    }

    public string? SkippedUpdateVersion { get; set; }

    public event EventHandler? MusicMixingEnabledChanged;

    public void Save() => _persistence.Save();

    public void Dispose() => _settings.Sync.PropertyChanged -= OnSyncSettingsChanged;

    private void OnSyncSettingsChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (_previewMixing is null && eventArgs.PropertyName == nameof(AppSettingsSync.EnableMixSync))
        {
            MusicMixingEnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

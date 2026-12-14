using System.ComponentModel;
using Avalonia;
using Avalonia.Controls.Notifications;
using Avalonia.Styling;
using Avalonia.Threading;
using KeyAsio.Core.Audio;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Application.Models;
using Microsoft.Extensions.Logging;
using KeyAsio.Application.Localization;
using SukiUI.Toasts;

namespace KeyAsio.Services;

public class SettingsManager : IDisposable
{
    private readonly ILogger<SettingsManager> _logger;
    private readonly AppSettings _appSettings;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly ISukiToastManager _toastManager;

    private readonly List<INotifyPropertyChanged> _observedSettings = new();
    private readonly IAppSettingsPersistence _persistence;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _dirty;
    private long _revision;
    private Task<bool>? _pending;
    private long _pendingRevision;
    private bool _normalizing;
    private int _batchDepth;
    private bool _disposed;

    public SettingsManager(
        ILogger<SettingsManager> logger,
        AppSettings appSettings,
        IPlaybackEngine playbackEngine,
        ISukiToastManager toastManager,
        IAppSettingsPersistence persistence)
    {
        _logger = logger;
        _appSettings = appSettings;
        _playbackEngine = playbackEngine;
        _toastManager = toastManager;

        _persistence = persistence;
        _saveTimer.Tick += OnSaveTimer;
        ApplyVolumes();
        ApplyTheme();
        SubscribeToSettingsChanges();
    }

    private void ApplyTheme()
    {
        if (Avalonia.Application.Current == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            var theme = _appSettings.General.Theme;
            Avalonia.Application.Current.RequestedThemeVariant = theme switch
            {
                AppTheme.Light => ThemeVariant.Light,
                AppTheme.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
        });
    }

    private void SubscribeToSettingsChanges()
    {
        void Subscribe(INotifyPropertyChanged? obj)
        {
            if (obj != null)
            {
                obj.PropertyChanged += OnSettingsChanged;
                _observedSettings.Add(obj);
            }
        }

        Subscribe(_appSettings.General);
        Subscribe(_appSettings.Input);
        Subscribe(_appSettings.Audio);
        Subscribe(_appSettings.Logging);
        Subscribe(_appSettings.Performance);
        Subscribe(_appSettings.Sync);
        Subscribe(_appSettings.Sync.Playback);
        Subscribe(_appSettings.Sync.Filters);
        Subscribe(_appSettings.Sync.Stable);
        Subscribe(_appSettings.Sync.Lazer);
        Subscribe(_appSettings.Sync.Lazer.Filters);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSettingsChanged(sender, e));
            return;
        }

        if (sender is AppSettingsAudio && e.PropertyName is nameof(AppSettingsAudio.PlaybackDevice)
            or nameof(AppSettingsAudio.SampleRate)) return; // device transaction owns these fields
        if (_normalizing) return;

        if (sender is AppSettingsAudio) ApplyVolumes();
        if (sender is AppSettingsSyncPlayback && e.PropertyName == nameof(AppSettingsSyncPlayback.LimiterType))
            _playbackEngine.LimiterType = _appSettings.Sync.Playback.LimiterType;
        if (sender is AppSettingsGeneral && e.PropertyName == nameof(AppSettingsGeneral.Theme)) ApplyTheme();

        if (_batchDepth != 0) return;
        _dirty = true;
        _revision++;
        if (sender is AppSettingsAudio or AppSettingsSyncPlayback &&
            e.PropertyName != nameof(AppSettingsAudio.EnableExtendedVolume))
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }
        else _ = FlushAsync();
    }

    private void ApplyVolumes()
    {
        _normalizing = true;
        try
        {
            var audio = _appSettings.Audio;
            int max = audio.EnableExtendedVolume ? 150 : 100;
            audio.MasterVolume = Math.Clamp(audio.MasterVolume, 0, max);
            audio.MusicVolume = Math.Clamp(audio.MusicVolume, 0, max);
            audio.EffectVolume = Math.Clamp(audio.EffectVolume, 0, max);
            _playbackEngine.MainVolume = audio.MasterVolume / 100f;
            _playbackEngine.MusicVolume = audio.MusicVolume / 100f;
            _playbackEngine.EffectVolume = audio.EffectVolume / 100f;
        }
        finally { _normalizing = false; }
    }

    /// <summary>Keep existing settings objects alive for runtime subscribers. Never save intermediate fields.</summary>
    public void Commit(Action apply, Action undo)
    {
        Dispatcher.UIThread.VerifyAccess();
        _batchDepth++;
        try
        {
            apply();
            _persistence.Save();
            _revision++;
            _dirty = false;
            _saveTimer.Stop();
        }
        catch
        {
            undo();
            throw;
        }
        finally { _batchDepth--; }
    }

    private void OnSaveTimer(object? sender, EventArgs e) => _ = FlushAsync();

    public async Task<bool> FlushBeforeExitAsync()
    {
        // Another control can lose focus and publish a final edit during the previous write.
        while (_dirty)
        {
            if (!await FlushAsync()) return false;
        }
        return true;
    }

    public Task<bool> FlushAsync()
    {
        _saveTimer.Stop();
        if (!_dirty) return Task.FromResult(true);
        if (_pendingRevision == _revision && _pending is { IsCompleted: false }) return _pending;
        _pendingRevision = _revision;
        return _pending = SaveAsync(_revision);
    }

    private async Task<bool> SaveAsync(long revision)
    {
        try
        {
            await _persistence.SaveAsync();
            if (_revision == revision) _dirty = false;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            if (!_disposed && _revision == revision)
                _toastManager.CreateToast().OfType(NotificationType.Error)
                    .WithTitle(UiText.Get("SaveFailed")).WithContent(ex.Message)
                    .WithActionButton(UiText.Get("Retry"), _ => FlushAsync(), true).Queue();
            return false;
        }
    }

    public void DiscardPendingSave()
    {
        _revision++;
        _saveTimer.Stop();
        _dirty = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var obj in _observedSettings) obj.PropertyChanged -= OnSettingsChanged;
        _observedSettings.Clear();
        _saveTimer.Tick -= OnSaveTimer;
        if (!_dirty) return;
        try { _persistence.Save(); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to flush settings at shutdown"); }
    }
}

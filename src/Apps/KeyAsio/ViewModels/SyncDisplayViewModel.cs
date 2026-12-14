using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using KeyAsio.Application.Localization;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Services;
using KeyAsio.Sync;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.Sources.Lazer;

namespace KeyAsio.ViewModels;

public partial class SyncDisplayViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings;
    private readonly SyncSessionContext _session;
    private readonly MemoryScan _stable;
    private readonly LazerMemoryScan _lazer;
    private readonly ISyncPermissionDiagnostics _permissionDiagnostics;
    private long _languageVersion = -1;
    private string _waiting = "";
    private string _permissionStatus = "";
    private SyncPermissionIssueKind _lastIssueKind = SyncPermissionIssueKind.None;
    private int _lastIssuePid = -1;
    private GameClientType? _lastIssueClient;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public SyncDisplayViewModel(
        AppSettings settings,
        SyncSessionContext session,
        MemoryScan stable,
        LazerMemoryScan lazer,
        ISyncPermissionDiagnostics permissionDiagnostics)
    {
        _settings = settings;
        _stable = stable;
        _lazer = lazer;
        _session = session;
        _permissionDiagnostics = permissionDiagnostics;
        RefreshState();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000 / 30), DispatcherPriority.Background, Tick);
        _timer.Start();
    }

    public SyncPermissionSnapshot CurrentPermissionSnapshot => _permissionDiagnostics.GetCurrentSnapshot();

    public void SetActive(bool active)
    {
        if (_disposed) return;

        if (active)
        {
            RefreshState();
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
        }
        else if (_timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    [ObservableProperty]
    public partial int PlayTime { get; set; }

    [ObservableProperty]
    public partial string SyncedStatusText { get; set; } = "OFFLINE";

    [ObservableProperty]
    public partial int ProcessId { get; set; } = -1;

    [ObservableProperty]
    public partial string SphereSubtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial GameClientType? ActiveClientType { get; set; }

    [ObservableProperty]
    public partial bool HasActiveClient { get; set; }

    [ObservableProperty]
    public partial bool IsStableActive { get; set; }

    [ObservableProperty]
    public partial bool IsLazerActive { get; set; }

    [ObservableProperty]
    public partial string ActiveClientDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ClientBadgeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double PlaybackRate { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool ShowPlaybackRate { get; set; }

    [ObservableProperty]
    public partial string PlaybackRateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsExplicitPaused { get; set; }

    [ObservableProperty]
    public partial OsuMemoryStatus OsuStatus { get; set; } = OsuMemoryStatus.Unknown;

    [ObservableProperty]
    public partial BeatmapIdentifier Beatmap { get; set; }

    [ObservableProperty]
    public partial SyncPermissionIssueKind PermissionIssueKind { get; set; } = SyncPermissionIssueKind.None;

    [ObservableProperty]
    public partial bool HasPermissionIssue { get; set; }

    [ObservableProperty]
    public partial int PermissionBlockedPid { get; set; }

    [ObservableProperty]
    public partial string PermissionIssueTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PermissionIssueSummary { get; set; } = string.Empty;

    internal void RefreshNow() => RefreshState();

    private void Tick(object? sender, EventArgs e) => RefreshState();

    private void RefreshState()
    {
        if (PlayTime != _session.PlayTime)
            PlayTime = _session.PlayTime;

        bool languageChanged = _languageVersion != LocalizationService.Instance.Version;
        if (languageChanged)
        {
            _languageVersion = LocalizationService.Instance.Version;
            _waiting = UiText.Get("WaitingForSync");
            _permissionStatus = UiText.Get("SyncPermissionStatus");
        }

        var snapshot = _permissionDiagnostics.GetCurrentSnapshot();
        var id = _session.ProcessId;
        var sessionConnected = id > 0 && _session.OsuStatus is not (OsuMemoryStatus.Unknown or OsuMemoryStatus.NotRunning);
        var effectiveIssueKind = snapshot.Kind == SyncPermissionIssueKind.AccessDenied && sessionConnected
            ? SyncPermissionIssueKind.None
            : snapshot.Kind;
        var effectiveBlockedPid = effectiveIssueKind == SyncPermissionIssueKind.None ? 0 : snapshot.BlockedPid;
        var effectiveBlockedClient = effectiveIssueKind == SyncPermissionIssueKind.None ? null : snapshot.BlockedClientType;

        if (languageChanged ||
            _lastIssueKind != effectiveIssueKind ||
            _lastIssuePid != effectiveBlockedPid ||
            _lastIssueClient != effectiveBlockedClient)
        {
            _lastIssueKind = effectiveIssueKind;
            _lastIssuePid = effectiveBlockedPid;
            _lastIssueClient = effectiveBlockedClient;
            UpdatePermissionProperties(effectiveIssueKind, effectiveBlockedPid, effectiveBlockedClient);
        }

        int candidatePid = 0;
        if (_settings.Sync.Lazer.Enabled && _lazer.CandidateId > 0)
            candidatePid = _lazer.CandidateId;
        else if (_settings.Sync.Stable.Enabled && _stable.CandidateId > 0)
            candidatePid = _stable.CandidateId;

        var detected = id > 0
            ? id
            : (candidatePid > 0 ? candidatePid : effectiveBlockedPid);
        if (ProcessId != detected) ProcessId = detected;

        GameClientType? activeClient = sessionConnected ? _session.ClientType : null;
        if (ActiveClientType != activeClient) ActiveClientType = activeClient;

        var hasActive = activeClient.HasValue;
        if (HasActiveClient != hasActive) HasActiveClient = hasActive;

        var stableActive = activeClient == GameClientType.Stable;
        if (IsStableActive != stableActive) IsStableActive = stableActive;

        var lazerActive = activeClient == GameClientType.Lazer;
        if (IsLazerActive != lazerActive) IsLazerActive = lazerActive;

        var clientDisplay = activeClient switch
        {
            GameClientType.Stable => "osu!stable",
            GameClientType.Lazer => "osu!lazer",
            _ => string.Empty
        };
        if (ActiveClientDisplayName != clientDisplay) ActiveClientDisplayName = clientDisplay;

        var badgeText = hasActive
            ? clientDisplay
            : BuildListeningSummary();
        if (ClientBadgeText != badgeText) ClientBadgeText = badgeText;

        var subtitle = hasActive
            ? $"{clientDisplay} · PID {detected}"
            : detected > 0
                ? $"PID: {detected}"
                : BuildListeningSummary();
        if (SphereSubtitle != subtitle) SphereSubtitle = subtitle;

        var rate = _session.PlaybackRate;
        if (Math.Abs(PlaybackRate - rate) > 0.0005) PlaybackRate = rate;

        var showRate = lazerActive && Math.Abs(rate - 1.0) > 0.005;
        if (ShowPlaybackRate != showRate) ShowPlaybackRate = showRate;

        var rateText = showRate ? $"{rate:0.00}×" : string.Empty;
        if (PlaybackRateText != rateText) PlaybackRateText = rateText;

        var explicitPaused = lazerActive && _session.ExplicitAudioPaused == true;
        if (IsExplicitPaused != explicitPaused) IsExplicitPaused = explicitPaused;

        var status = _session.SyncedStatusText;
        if (_session.OsuStatus is OsuMemoryStatus.Unknown or OsuMemoryStatus.NotRunning)
        {
            if (effectiveIssueKind != SyncPermissionIssueKind.None)
            {
                status = _permissionStatus;
            }
            else if (detected > 0)
            {
                status = _waiting;
            }
        }

        if (SyncedStatusText != status) SyncedStatusText = status;

        if (OsuStatus != _session.OsuStatus)
            OsuStatus = _session.OsuStatus;

        if (Beatmap != _session.Beatmap)
            Beatmap = _session.Beatmap;
    }

    private string BuildListeningSummary()
    {
        var stable = _settings.Sync.Stable.Enabled;
        var lazer = _settings.Sync.Lazer.Enabled;
        return (stable, lazer) switch
        {
            (true, true) => UiText.Get("Sync_ListeningBoth"),
            (true, false) => UiText.Get("Sync_ListeningStableOnly"),
            (false, true) => UiText.Get("Sync_ListeningLazerOnly"),
            _ => UiText.Get("Sync_ListeningNone")
        };
    }

    private void UpdatePermissionProperties(SyncPermissionIssueKind kind, int blockedPid, GameClientType? blockedClient)
    {
        PermissionIssueKind = kind;
        HasPermissionIssue = kind != SyncPermissionIssueKind.None;
        PermissionBlockedPid = blockedPid;

        switch (kind)
        {
            case SyncPermissionIssueKind.LowIntegrity:
                PermissionIssueTitle = UiText.Get("SyncPermissionLowIntegrityTitle");
                PermissionIssueSummary = UiText.Get("SyncPermissionLowIntegritySummary");
                break;
            case SyncPermissionIssueKind.AccessDenied:
                PermissionIssueTitle = UiText.Get("SyncPermissionAccessDeniedTitle");
                var summary = UiText.Get("SyncPermissionAccessDeniedSummary", blockedPid);
                if (blockedClient == GameClientType.Stable)
                    summary = $"[osu!stable] {summary}";
                else if (blockedClient == GameClientType.Lazer)
                    summary = $"[osu!lazer] {summary}";
                PermissionIssueSummary = summary;
                break;
            default:
                PermissionIssueTitle = string.Empty;
                PermissionIssueSummary = string.Empty;
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
    }
}

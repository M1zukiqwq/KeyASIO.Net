using Avalonia.Threading;
using KeyAsio.Application.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.Services;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync;

namespace KeyAsio.ViewModels;

public partial class SyncDisplayViewModel : ObservableObject, IDisposable
{
    private readonly SyncSessionContext _session;
    private readonly MemoryScan _stable;
    private readonly ISyncPermissionDiagnostics _permissionDiagnostics;
    private long _languageVersion = -1;
    private string _waiting = "";
    private string _permissionStatus = "";
    private SyncPermissionIssueKind _lastIssueKind = SyncPermissionIssueKind.None;
    private int _lastIssuePid = -1;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    public SyncDisplayViewModel(
        SyncSessionContext session,
        MemoryScan stable,
        ISyncPermissionDiagnostics permissionDiagnostics)
    {
        _stable = stable;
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
        // Poll values from the high-frequency session context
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

        if (languageChanged || _lastIssueKind != effectiveIssueKind || _lastIssuePid != effectiveBlockedPid)
        {
            _lastIssueKind = effectiveIssueKind;
            _lastIssuePid = effectiveBlockedPid;
            UpdatePermissionProperties(effectiveIssueKind, effectiveBlockedPid);
        }

        var detected = id > 0
            ? id
            : (_stable.CandidateId > 0 ? _stable.CandidateId : effectiveBlockedPid);
        if (ProcessId != detected) ProcessId = detected;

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

    private void UpdatePermissionProperties(SyncPermissionIssueKind kind, int blockedPid)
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
                PermissionIssueSummary = UiText.Get("SyncPermissionAccessDeniedSummary", blockedPid);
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

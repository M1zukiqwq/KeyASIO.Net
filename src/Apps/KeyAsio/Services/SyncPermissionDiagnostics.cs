using KeyAsio.Core.Memory;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.Sources.Lazer;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Services;

public enum SyncPermissionIssueKind
{
    None = 0,
    LowIntegrity = 1,
    AccessDenied = 2
}

public sealed record SyncPermissionSnapshot(
    SyncPermissionIssueKind Kind,
    ProcessIntegrityReport Integrity,
    int BlockedPid)
{
    public bool HasIssue => Kind != SyncPermissionIssueKind.None;
}

public interface ISyncPermissionDiagnostics
{
    ProcessIntegrityReport IntegrityReport { get; }
    SyncPermissionSnapshot GetCurrentSnapshot();
    void LogStartupStatus();
}

public sealed class SyncPermissionDiagnostics : ISyncPermissionDiagnostics
{
    private readonly ILogger<SyncPermissionDiagnostics> _logger;
    private readonly Func<int> _accessDeniedPidProvider;
    private bool _startupLogged;

    public SyncPermissionDiagnostics(
        MemoryScan stableScan,
        LazerMemoryScan lazerScan,
        ILogger<SyncPermissionDiagnostics> logger)
        : this(
            ProcessIntegrityDiagnostics.InspectCurrentProcess(),
            () => stableScan.AccessDeniedPid is > 0 and var pid ? pid : lazerScan.AccessDeniedPid,
            logger)
    {
    }

    internal SyncPermissionDiagnostics(
        ProcessIntegrityReport integrityReport,
        Func<int> accessDeniedPidProvider,
        ILogger<SyncPermissionDiagnostics> logger)
    {
        IntegrityReport = integrityReport;
        _accessDeniedPidProvider = accessDeniedPidProvider;
        _logger = logger;
    }

    public ProcessIntegrityReport IntegrityReport { get; }

    public SyncPermissionSnapshot GetCurrentSnapshot()
    {
        var blockedPid = _accessDeniedPidProvider();
        if (IntegrityReport.IsRestricted)
        {
            return new SyncPermissionSnapshot(SyncPermissionIssueKind.LowIntegrity, IntegrityReport, blockedPid);
        }

        if (blockedPid > 0)
        {
            return new SyncPermissionSnapshot(SyncPermissionIssueKind.AccessDenied, IntegrityReport, blockedPid);
        }

        return new SyncPermissionSnapshot(SyncPermissionIssueKind.None, IntegrityReport, 0);
    }

    public void LogStartupStatus()
    {
        if (_startupLogged) return;
        _startupLogged = true;

        var report = IntegrityReport;
        if (report.IsRestricted)
        {
            var targetDir = report.TargetDirectory;
            var fixCommand = !string.IsNullOrEmpty(targetDir)
                ? ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(targetDir)
                : string.Empty;

            _logger.LogWarning(
                "KeyASIO is running at restricted Windows integrity level {IntegrityLevel} (RID 0x{Rid:X}). " +
                "Syncing with osu! and saving settings to AppData/LocalAppData may fail. " +
                "Executable={ExecutablePath}, BaseDirectory={BaseDirectory}, LowIntegrityRoot={LowRoot}, SuggestedCommand={FixCommand}",
                report.ProcessLevel,
                report.RawRid,
                report.ExecutablePath,
                report.BaseDirectory,
                report.LowIntegrityRootDirectory,
                fixCommand);
        }
        else
        {
            _logger.LogInformation(
                "Process integrity level: {IntegrityLevel} (RID 0x{Rid:X})",
                report.ProcessLevel,
                report.RawRid);
        }
    }
}

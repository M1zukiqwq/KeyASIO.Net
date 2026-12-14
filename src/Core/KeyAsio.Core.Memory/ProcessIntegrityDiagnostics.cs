using System.ComponentModel;
using System.Runtime.InteropServices;

namespace KeyAsio.Core.Memory;

public enum ProcessIntegrityLevel
{
    Unknown = 0,
    Untrusted = 1,
    Low = 2,
    Medium = 3,
    High = 4,
    System = 5
}

public sealed record ProcessIntegrityReport(
    ProcessIntegrityLevel ProcessLevel,
    uint RawRid,
    bool ExecutableHasLowIntegrityLabel,
    string? ExecutablePath,
    string? BaseDirectory,
    string? LowIntegrityRootDirectory)
{
    public static ProcessIntegrityReport Unrestricted { get; } = new(
        ProcessIntegrityLevel.Medium,
        ProcessIntegrityDiagnostics.MediumIntegrityRid,
        false,
        null,
        null,
        null);

    /// <summary>
    /// True when the current process runs below Medium integrity (Untrusted or Low) on Windows,
    /// which blocks reading Medium-integrity osu! process memory and writing to AppData/LocalAppData.
    /// </summary>
    public bool IsRestricted =>
        ProcessLevel is ProcessIntegrityLevel.Untrusted or ProcessIntegrityLevel.Low;

    public bool IsElevated =>
        ProcessLevel is ProcessIntegrityLevel.High or ProcessIntegrityLevel.System;

    public bool HasLowIntegrityFilesystemLabel =>
        ExecutableHasLowIntegrityLabel || !string.IsNullOrEmpty(LowIntegrityRootDirectory);

    public string? TargetDirectory =>
        !string.IsNullOrEmpty(BaseDirectory)
            ? BaseDirectory
            : !string.IsNullOrEmpty(ExecutablePath)
                ? Path.GetDirectoryName(ExecutablePath)
                : null;
}

/// <summary>
/// Inspects Windows Mandatory Integrity Control (MIC) token level and file/folder mandatory labels.
/// Used to detect Low-integrity execution (e.g. folders inherited from a sandbox) that silently prevents
/// KeyASIO from reading osu! memory or persisting settings.
/// </summary>
public static class ProcessIntegrityDiagnostics
{
    public const uint UntrustedIntegrityRid = 0x0000;
    public const uint LowIntegrityRid = 0x1000;
    public const uint MediumIntegrityRid = 0x2000;
    public const uint HighIntegrityRid = 0x3000;
    public const uint SystemIntegrityRid = 0x4000;

    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;
    private const int ErrorInsufficientBuffer = 122;

    private const uint SeFileObject = 1;
    private const uint LabelSecurityInformation = 0x00000010;
    private const uint AclSizeInformationClass = 2;
    private const byte SystemMandatoryLabelAceType = 0x11;

    public static ProcessIntegrityLevel ClassifyRid(uint rid)
    {
        if (rid < LowIntegrityRid) return ProcessIntegrityLevel.Untrusted;
        if (rid < MediumIntegrityRid) return ProcessIntegrityLevel.Low;
        if (rid < HighIntegrityRid) return ProcessIntegrityLevel.Medium;
        if (rid < SystemIntegrityRid) return ProcessIntegrityLevel.High;
        return ProcessIntegrityLevel.System;
    }

    public static ProcessIntegrityReport InspectCurrentProcess()
    {
        var exePath = Environment.ProcessPath;
        var baseDir = NormalizeDirectoryPath(AppContext.BaseDirectory);

        if (!OperatingSystem.IsWindows())
        {
            return new ProcessIntegrityReport(
                ProcessIntegrityLevel.Unknown,
                0,
                false,
                exePath,
                baseDir,
                null);
        }

        var hasLevel = TryGetCurrentProcessIntegrityLevel(out var level, out var rawRid);
        var exeHasLowLabel = !string.IsNullOrEmpty(exePath) && HasLowIntegrityLabel(exePath);
        var searchStartDir = baseDir ?? (!string.IsNullOrEmpty(exePath) ? NormalizeDirectoryPath(Path.GetDirectoryName(exePath)) : null);
        var lowRoot = FindLowIntegrityRootDirectory(searchStartDir);

        return new ProcessIntegrityReport(
            hasLevel ? level : ProcessIntegrityLevel.Unknown,
            hasLevel ? rawRid : 0,
            exeHasLowLabel,
            exePath,
            baseDir,
            lowRoot);
    }

    public static bool HasLowIntegrityLabel(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return false;

        return TryGetPathIntegrityLevel(path, out var level, out _)
               && level is ProcessIntegrityLevel.Untrusted or ProcessIntegrityLevel.Low;
    }

    public static string? FindLowIntegrityRootDirectory(string? startDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(startDirectory))
            return null;

        string? current = NormalizeDirectoryPath(startDirectory);
        string? lowestRoot = null;

        // Guard against unusual symlink/reparse loops.
        for (int depth = 0; depth < 64 && !string.IsNullOrEmpty(current); depth++)
        {
            if (!HasLowIntegrityLabel(current))
                break;

            lowestRoot = current;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;

            current = NormalizeDirectoryPath(parent);
        }

        return lowestRoot;
    }

    /// <summary>
    /// Builds an <c>icacls</c> command safe to paste into both Command Prompt and PowerShell.
    /// </summary>
    public static string BuildIcaclsFixCommand(string directoryPath, bool recursive = true)
    {
        var normalized = FormatPathForIcacls(directoryPath);
        return recursive
            ? $"icacls \"{normalized}\" /setintegritylevel \"(OI)(CI)M\" /T"
            : $"icacls \"{normalized}\" /setintegritylevel \"(OI)(CI)M\"";
    }

    public static bool IsAccessDeniedException(Exception? exception)
    {
        if (exception == null) return false;

        const int errorAccessDenied = 5;
        const int hResultAccessDenied = unchecked((int)0x80070005);

        var stack = new Stack<Exception>();
        stack.Push(exception);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Win32Exception { NativeErrorCode: errorAccessDenied } or UnauthorizedAccessException)
                return true;

            if (current.HResult == hResultAccessDenied)
                return true;

            if (!string.IsNullOrEmpty(current.Message) &&
                (current.Message.Contains("Win32 error 5", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("ERROR_ACCESS_DENIED", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    stack.Push(inner);
            }
            else if (current.InnerException != null)
            {
                stack.Push(current.InnerException);
            }
        }

        return false;
    }

    internal static string? NormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var trimmed = path.Trim();
        var root = Path.GetPathRoot(trimmed);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        return trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string FormatPathForIcacls(string path)
    {
        var normalized = NormalizeDirectoryPath(path) ?? path.Trim();
        // Avoid trailing backslash before closing quote (e.g. "C:\") which escapes the quote in Windows argv parsing.
        if (normalized.EndsWith('\\'))
        {
            return normalized + ".";
        }

        return normalized;
    }

    public static unsafe bool TryGetCurrentProcessIntegrityLevel(out ProcessIntegrityLevel level, out uint rid)
    {
        level = ProcessIntegrityLevel.Unknown;
        rid = 0;

        if (!OperatingSystem.IsWindows())
            return false;

        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var tokenHandle) || tokenHandle == 0)
            return false;

        nint buffer = 0;
        try
        {
            uint requiredLength = 0;
            if (!GetTokenInformation(tokenHandle, TokenIntegrityLevelClass, 0, 0, out requiredLength))
            {
                if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || requiredLength == 0)
                    return false;
            }

            if (requiredLength == 0)
                return false;

            buffer = Marshal.AllocHGlobal((int)requiredLength);
            if (!GetTokenInformation(tokenHandle, TokenIntegrityLevelClass, buffer, requiredLength, out _))
                return false;

            var label = *(TokenMandatoryLabel*)buffer;
            if (!TryReadSidLastSubAuthority(label.Label.Sid, out rid))
                return false;

            level = ClassifyRid(rid);
            return true;
        }
        finally
        {
            if (buffer != 0)
                Marshal.FreeHGlobal(buffer);
            CloseHandle(tokenHandle);
        }
    }

    public static unsafe bool TryGetPathIntegrityLevel(string path, out ProcessIntegrityLevel level, out uint rid)
    {
        level = ProcessIntegrityLevel.Unknown;
        rid = 0;

        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return false;

        nint securityDescriptor = 0;
        try
        {
            var status = GetNamedSecurityInfoW(
                path,
                SeFileObject,
                LabelSecurityInformation,
                out _,
                out _,
                out _,
                out var sacl,
                out securityDescriptor);

            if (status != 0 || sacl == 0)
                return false;

            if (!GetAclInformation(sacl, out AclSizeInformation sizeInfo, (uint)sizeof(AclSizeInformation), AclSizeInformationClass))
                return false;

            for (uint i = 0; i < sizeInfo.AceCount; i++)
            {
                if (!GetAce(sacl, i, out var acePtr) || acePtr == 0)
                    continue;

                byte aceType = *(byte*)acePtr;
                if (aceType != SystemMandatoryLabelAceType)
                    continue;

                // SYSTEM_MANDATORY_LABEL_ACE: ACE_HEADER (4 bytes) + ACCESS_MASK (4 bytes) + SID at offset 8.
                nint sidPtr = acePtr + 8;
                if (TryReadSidLastSubAuthority(sidPtr, out rid))
                {
                    level = ClassifyRid(rid);
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (securityDescriptor != 0)
                LocalFree(securityDescriptor);
        }
    }

    private static unsafe bool TryReadSidLastSubAuthority(nint sidPtr, out uint rid)
    {
        rid = 0;
        if (sidPtr == 0 || !IsValidSid(sidPtr))
            return false;

        byte* countPtr = GetSidSubAuthorityCount(sidPtr);
        if (countPtr == null || *countPtr == 0)
            return false;

        uint* ridPtr = GetSidSubAuthority(sidPtr, (uint)(*countPtr - 1));
        if (ridPtr == null)
            return false;

        rid = *ridPtr;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenMandatoryLabel
    {
        public SidAndAttributes Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint AceBytesInUse;
        public uint AceBytesFree;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        nint tokenHandle,
        int tokenInformationClass,
        nint tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetNamedSecurityInfoW(
        string objectName,
        uint objectType,
        uint securityInfo,
        out nint sidOwner,
        out nint sidGroup,
        out nint dacl,
        out nint sacl,
        out nint securityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAclInformation(
        nint acl,
        out AclSizeInformation aclInformation,
        uint aclInformationLength,
        uint aclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAce(nint acl, uint aceIndex, out nint ace);

    [DllImport("advapi32.dll")]
    private static extern bool IsValidSid(nint sid);

    [DllImport("advapi32.dll")]
    private static extern unsafe byte* GetSidSubAuthorityCount(nint sid);

    [DllImport("advapi32.dll")]
    private static extern unsafe uint* GetSidSubAuthority(nint sid, uint subAuthorityIndex);
}

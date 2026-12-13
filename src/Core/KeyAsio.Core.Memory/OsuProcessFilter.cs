using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KeyAsio.Core.Memory;

/// <summary>
/// Distinguishes 32-bit osu!stable (<c>CompanyName == "ppy"</c>, WoW64) from
/// 64-bit osu!lazer (<c>CompanyName == "ppy Pty Ltd"</c>, native x64), both of which share the <c>osu!.exe</c> process name.
/// </summary>
public static class OsuProcessFilter
{
    public const string OsuProcessName = "osu!";
    public const string StableCompanyName = "ppy";
    public const string LazerCompanyName = "ppy Pty Ltd";

    private const uint ProcessQueryLimitedInformation = 0x1000;

    public static bool TryGetProcessImagePath(Process process, out string? imagePath)
    {
        imagePath = null;
        try
        {
            if (process.HasExited) return false;

            if (TryQueryFullProcessImageName(process.Id, out imagePath) && !string.IsNullOrEmpty(imagePath))
                return true;

            var mainModule = process.MainModule;
            if (!string.IsNullOrEmpty(mainModule?.FileName))
            {
                imagePath = mainModule.FileName;
                return true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Access denied or process exited during inspection.
        }

        return false;
    }

    public static bool IsStableProcess(Process process, out string? imagePath)
    {
        imagePath = null;
        if (!TryGetProcessImagePath(process, out var path) || string.IsNullOrEmpty(path))
            return false;

        if (!IsWow64(process.Id, out var isWow64) || !isWow64)
            return false;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!string.Equals(info.CompanyName, StableCompanyName, StringComparison.Ordinal))
                return false;

            imagePath = path;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsLazerProcess(Process process, out string? imagePath)
    {
        imagePath = null;
        if (!TryGetProcessImagePath(process, out var path) || string.IsNullOrEmpty(path))
            return false;

        if (IsWow64(process.Id, out var isWow64) && isWow64)
            return false;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!string.Equals(info.CompanyName, LazerCompanyName, StringComparison.Ordinal))
                return false;

            imagePath = path;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the first running osu!stable process and disposes all non-matching handles.
    /// Caller owns the returned <see cref="Process"/>.
    /// </summary>
    public static Process? FindRunningStableProcess(out string? executableDirectory)
    {
        executableDirectory = null;
        var processes = Process.GetProcessesByName(OsuProcessName);
        Process? matched = null;

        foreach (var proc in processes)
        {
            if (matched == null && IsStableProcess(proc, out var imagePath) && !string.IsNullOrEmpty(imagePath))
            {
                matched = proc;
                executableDirectory = Path.GetDirectoryName(Path.GetFullPath(imagePath));
            }
            else
            {
                proc.Dispose();
            }
        }

        return matched;
    }

    /// <summary>
    /// Finds the first running osu!lazer process and disposes all non-matching handles.
    /// Caller owns the returned <see cref="Process"/>.
    /// </summary>
    public static Process? FindRunningLazerProcess(out string? executableDirectory)
    {
        executableDirectory = null;
        var processes = Process.GetProcessesByName(OsuProcessName);
        Process? matched = null;

        foreach (var proc in processes)
        {
            if (matched == null && IsLazerProcess(proc, out var imagePath) && !string.IsNullOrEmpty(imagePath))
            {
                matched = proc;
                executableDirectory = Path.GetDirectoryName(Path.GetFullPath(imagePath));
            }
            else
            {
                proc.Dispose();
            }
        }

        return matched;
    }

    private static bool IsWow64(int processId, out bool isWow64)
    {
        isWow64 = false;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == 0)
            return false;

        try
        {
            return IsWow64Process(handle, out isWow64);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryQueryFullProcessImageName(int processId, out string? path)
    {
        path = null;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == 0)
            return false;

        try
        {
            Span<char> buffer = stackalloc char[1024];
            uint size = (uint)buffer.Length;
            if (!QueryFullProcessImageNameW(handle, 0, ref MemoryMarshal.GetReference(buffer), ref size) || size == 0)
                return false;

            path = new string(buffer[..(int)size]);
            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(nint hProcess, out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(
        nint hProcess, uint dwFlags, ref char lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}

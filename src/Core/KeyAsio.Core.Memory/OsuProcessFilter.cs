using System.Collections.Concurrent;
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

    private static readonly ConcurrentDictionary<string, (long LastWriteTicks, string? CompanyName)> s_companyNameCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetProcessImagePath(Process process, out string? imagePath)
    {
        imagePath = null;
        try
        {
            if (process.HasExited) return false;

            if (TryQueryProcessImageAndArch(process.Id, out imagePath, out _) && !string.IsNullOrEmpty(imagePath))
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
        if (!TryGetProcessIdentity(process, out var path, out var isWow64) || string.IsNullOrEmpty(path) || !isWow64)
            return false;

        if (!string.Equals(GetCachedCompanyName(path), StableCompanyName, StringComparison.Ordinal))
            return false;

        imagePath = path;
        return true;
    }

    public static bool IsLazerProcess(Process process, out string? imagePath)
    {
        imagePath = null;
        if (!TryGetProcessIdentity(process, out var path, out var isWow64) || string.IsNullOrEmpty(path) || isWow64)
            return false;

        if (!string.Equals(GetCachedCompanyName(path), LazerCompanyName, StringComparison.Ordinal))
            return false;

        imagePath = path;
        return true;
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

    private static bool TryGetProcessIdentity(Process process, out string? imagePath, out bool isWow64)
    {
        imagePath = null;
        isWow64 = false;

        try
        {
            if (process.HasExited) return false;

            if (TryQueryProcessImageAndArch(process.Id, out imagePath, out isWow64) && !string.IsNullOrEmpty(imagePath))
                return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }

        return false;
    }

    private static string? GetCachedCompanyName(string path)
    {
        try
        {
            var lastWriteTicks = File.GetLastWriteTimeUtc(path).Ticks;
            if (s_companyNameCache.TryGetValue(path, out var cached) && cached.LastWriteTicks == lastWriteTicks)
            {
                return cached.CompanyName;
            }

            var companyName = FileVersionInfo.GetVersionInfo(path).CompanyName;
            if (s_companyNameCache.Count > 64)
            {
                s_companyNameCache.Clear();
            }

            s_companyNameCache[path] = (lastWriteTicks, companyName);
            return companyName;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryQueryProcessImageAndArch(int processId, out string? path, out bool isWow64)
    {
        path = null;
        isWow64 = false;
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == 0)
            return false;

        try
        {
            if (!IsWow64Process(handle, out isWow64))
                return false;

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

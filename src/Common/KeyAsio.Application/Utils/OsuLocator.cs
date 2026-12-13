using System.Diagnostics;
using System.Runtime.Versioning;
using KeyAsio.Core.Memory;
using Microsoft.Win32;

namespace KeyAsio.Application.Utils;

public static class OsuLocator
{
    public const string LazerExeName = OsuProcessFilter.OsuProcessName;
    public const string LazerProcessName = OsuProcessFilter.OsuProcessName;

    [SupportedOSPlatform("windows")]
    public static string? FindFromRegistry()
    {
        using var reg = Registry.ClassesRoot.OpenSubKey(@"osu!\shell\open\command");
        var parameters = reg?.GetValue(null)?.ToString();
        if (string.IsNullOrWhiteSpace(parameters)) return null;

        var path = parameters.Replace(" \"%1\"", "").Trim(' ', '"');
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// Finds the executable directory of a running 32-bit osu!stable process.
    /// </summary>
    public static string? FindFromRunningProcess(Process[]? processes = null)
    {
        processes ??= Process.GetProcessesByName(OsuProcessFilter.OsuProcessName);
        string? result = null;

        foreach (var proc in processes)
        {
            try
            {
                if (result != null) continue;
                if (!OsuProcessFilter.IsStableProcess(proc, out var fileName) || string.IsNullOrEmpty(fileName))
                    continue;

                var detectedPath = Path.GetDirectoryName(Path.GetFullPath(fileName));
                if (Directory.Exists(detectedPath))
                {
                    result = detectedPath;
                }
            }
            finally
            {
                proc.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    /// Finds the executable directory of a running 64-bit osu!lazer process.
    /// </summary>
    public static string? FindLazerExeDirectoryFromRunningProcess(Process[]? processes = null)
    {
        processes ??= Process.GetProcessesByName(LazerProcessName);
        string? result = null;

        foreach (var proc in processes)
        {
            try
            {
                if (result != null) continue;
                if (!OsuProcessFilter.IsLazerProcess(proc, out var fileName) || string.IsNullOrEmpty(fileName))
                    continue;

                var detectedPath = Path.GetDirectoryName(Path.GetFullPath(fileName));
                if (Directory.Exists(detectedPath))
                {
                    result = detectedPath;
                }
            }
            finally
            {
                proc.Dispose();
            }
        }

        return result;
    }
}

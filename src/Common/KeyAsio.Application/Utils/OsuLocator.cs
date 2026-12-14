using System.Diagnostics;
using System.Runtime.Versioning;
using KeyAsio.Application.Services;
using KeyAsio.Core.Memory;
using Microsoft.Win32;

namespace KeyAsio.Application.Utils;

public static class OsuLocator
{
    public const string LazerExeName = OsuProcessFilter.OsuProcessName;
    public const string LazerProcessName = OsuProcessFilter.OsuProcessName;

    public static bool IsValidStableDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, "osu!.exe")) &&
        !File.Exists(Path.Combine(directory, "osu.Game.Resources.dll"));

    public static bool HasStableGameplayResources(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, "osu!gameplay.dll"));

    public static bool HasStableSkinsDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        Directory.Exists(Path.Combine(directory, "Skins"));

    public static bool IsValidLazerExecutableDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, "osu.Game.Resources.dll"));

    public static bool IsValidLazerDataDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) &&
        File.Exists(Path.Combine(directory, "client.realm"));

    public static string? ResolveDefaultLazerDataDirectory() =>
        LazerRealmSkinReader.ResolveDefaultLazerDataDirectory();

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

    [SupportedOSPlatform("windows")]
    public static string? FindStableFromRegistry()
    {
        var dir = FindFromRegistry();
        return IsValidStableDirectory(dir) ? dir : null;
    }

    /// <summary>
    /// Finds the default installed osu!lazer executable directory (Velopack current/ or legacy Squirrel app-* folders).
    /// </summary>
    public static string? FindDefaultLazerExecutableDirectory()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                var lazerRoot = Path.Combine(localAppData, "osulazer");
                var currentDir = Path.Combine(lazerRoot, "current");
                if (IsValidLazerExecutableDirectory(currentDir))
                {
                    return currentDir;
                }

                if (Directory.Exists(lazerRoot))
                {
                    var latestAppDir = Directory.EnumerateDirectories(lazerRoot, "app-*")
                        .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault(IsValidLazerExecutableDirectory);
                    if (latestAppDir != null)
                    {
                        return latestAppDir;
                    }
                }
            }

            if (OperatingSystem.IsWindows())
            {
                var regDir = FindFromRegistry();
                if (IsValidLazerExecutableDirectory(regDir))
                {
                    return regDir;
                }
            }
        }
        catch
        {
            // Best-effort auto-detection only.
        }

        return null;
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

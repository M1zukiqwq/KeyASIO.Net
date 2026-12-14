using System.Reflection;

namespace KeyAsio.Utils;

public static class AppVersionInfo
{
    public static string Current { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersionInfo).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            return "4.0.0";
        }

        return FormatVersion(version);
    }

    private static string FormatVersion(string version)
    {
        var plusIndex = version.LastIndexOf('+');
        if (plusIndex < 0)
        {
            return version;
        }

#if DEBUG
        return version.Length > plusIndex + 8
            ? version[..(plusIndex + 8)]
            : version;
#else
        return version[..plusIndex];
#endif
    }
}

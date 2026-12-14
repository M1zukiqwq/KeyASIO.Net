using Microsoft.Extensions.Logging;

namespace KeyAsio.Cli;

public sealed record CliOptions
{
    public const string DefaultConfigPath = "appsettings.json";

    public string ConfigPath { get; init; } = DefaultConfigPath;
    public bool ValidateOnly { get; init; }
    public bool DisablePlugins { get; init; }
    public bool AllowMultipleInstances { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }
    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    public static bool TryParse(string[] args, out CliOptions options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? configPath = null;
        bool validateOnly = false;
        bool disablePlugins = false;
        bool allowMultiple = false;
        bool showHelp = false;
        bool showVersion = false;
        var logLevel = LogLevel.Information;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                case "-?":
                    showHelp = true;
                    break;

                case "--version":
                    showVersion = true;
                    break;

                case "--validate":
                    validateOnly = true;
                    break;

                case "--no-plugins":
                    disablePlugins = true;
                    break;

                case "--allow-multiple":
                    allowMultiple = true;
                    break;

                case "-v":
                case "--verbose":
                    logLevel = LogLevel.Debug;
                    break;

                case "-c":
                case "--config":
                    if (i + 1 >= args.Length)
                    {
                        options = default!;
                        error = $"Missing value for option '{arg}'.";
                        return false;
                    }

                    if (!TryAssignConfigPath(args[++i], ref configPath, out error))
                    {
                        options = default!;
                        return false;
                    }
                    break;

                case "--log-level":
                    if (i + 1 >= args.Length)
                    {
                        options = default!;
                        error = "Missing value for option '--log-level'.";
                        return false;
                    }

                    if (!Enum.TryParse<LogLevel>(args[++i], ignoreCase: true, out logLevel))
                    {
                        options = default!;
                        error = $"Invalid log level '{args[i]}'. Allowed: Trace, Debug, Information, Warning, Error, Critical, None.";
                        return false;
                    }
                    break;

                default:
                    if (arg.StartsWith("--config=", StringComparison.Ordinal))
                    {
                        var value = arg["--config=".Length..];
                        if (!TryAssignConfigPath(value, ref configPath, out error))
                        {
                            options = default!;
                            return false;
                        }
                    }
                    else if (arg.StartsWith("--log-level=", StringComparison.Ordinal))
                    {
                        var value = arg["--log-level=".Length..];
                        if (!Enum.TryParse<LogLevel>(value, ignoreCase: true, out logLevel))
                        {
                            options = default!;
                            error = $"Invalid log level '{value}'. Allowed: Trace, Debug, Information, Warning, Error, Critical, None.";
                            return false;
                        }
                    }
                    else if (arg.StartsWith('-'))
                    {
                        options = default!;
                        error = $"Unknown option '{arg}'. Use --help for usage.";
                        return false;
                    }
                    else
                    {
                        if (!TryAssignConfigPath(arg, ref configPath, out error))
                        {
                            options = default!;
                            return false;
                        }
                    }
                    break;
            }
        }

        options = new CliOptions
        {
            ConfigPath = string.IsNullOrWhiteSpace(configPath) ? DefaultConfigPath : configPath,
            ValidateOnly = validateOnly,
            DisablePlugins = disablePlugins,
            AllowMultipleInstances = allowMultiple,
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            LogLevel = logLevel
        };
        error = null;
        return true;
    }

    private static bool TryAssignConfigPath(string value, ref string? target, out string? error)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "Configuration file path cannot be empty.";
            return false;
        }

        if (target != null)
        {
            error = $"Multiple configuration file paths specified: '{target}' and '{value}'.";
            return false;
        }

        target = value;
        error = null;
        return true;
    }

    public static string GetUsageText() =>
        """
        KeyASIO.Cli - Pure command-line backend runner for KeyASIO

        Usage:
          KeyASIO.Cli [options] [config.json]
          KeyASIO.Cli -c <path-to-config.json> [options]

        Options:
          -c, --config <path>     Path to JSON configuration file (default: ./appsettings.json)
              --validate          Validate and print configuration summary, then exit
              --no-plugins        Do not load plugin assemblies
              --allow-multiple    Allow running alongside another KeyASIO instance
          -v, --verbose           Enable debug console logging
              --log-level <level> Set minimum log level (Trace|Debug|Information|Warning|Error|Critical|None)
              --version           Print version information and exit
          -h, --help              Show this help message and exit
        """;
}

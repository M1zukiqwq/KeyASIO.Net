using System.Reflection;
using KeyAsio.Application;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Serialization;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Memory.Utils;
using KeyAsio.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Cli;

internal sealed class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!CliOptions.TryParse(args, out var options, out var parseError))
        {
            Console.Error.WriteLine($"Error: {parseError}");
            Console.Error.WriteLine();
            Console.Error.WriteLine(CliOptions.GetUsageText());
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.WriteLine(CliOptions.GetUsageText());
            return 0;
        }

        if (options.ShowVersion)
        {
            Console.WriteLine($"KeyASIO.Cli {GetVersionString()}");
            return 0;
        }

        AppSettings appSettings;
        var configFullPath = Path.GetFullPath(options.ConfigPath);
        try
        {
            appSettings = AppSettingsJsonLoader.LoadFromFile(configFullPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load JSON configuration '{configFullPath}': {ex.Message}");
            return 1;
        }

        if (options.ValidateOnly)
        {
            PrintConfigSummary(configFullPath, appSettings);
            return 0;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(6))
        {
            Console.Error.WriteLine($"Unsupported OS version: {Environment.OSVersion.Version}. Windows Vista or later is required.");
            return 1;
        }

        Mutex? mutex = null;
        if (!appSettings.General.AllowMultipleInstance && !options.AllowMultipleInstances)
        {
            mutex = new Mutex(true, "KeyAsio.Net", out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                Console.Error.WriteLine(
                    "Another KeyASIO instance is already running. Set general.allowMultipleInstance=true or pass --allow-multiple to override.");
                return 1;
            }
        }

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddSimpleConsole(console =>
                {
                    console.SingleLine = true;
                    console.TimestampFormat = "[HH:mm:ss.fff] ";
                });
                logging.SetMinimumLevel(options.LogLevel);
            })
            .ConfigureServices(services => services
                .AddAudioModule()
                .AddSyncModule()
                .AddApplicationModule()
                .AddCliModule(options)
                .AddSingleton(appSettings))
            .Build();

        try
        {
            RuntimeInfo.CheckCoreClr(host.Services.GetRequiredService<ILogger<RuntimeInfo>>());

            if (OperatingSystem.IsWindowsVersionAtLeast(8))
            {
                PowerThrottling.DisableThrottling();
            }

            await host.RunAsync();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            var logger = host.Services.GetService<ILogger<Program>>();
            logger?.LogCritical(ex, "KeyASIO CLI terminated with an error.");
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    private static string GetVersionString() =>
        typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Program).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    private static void PrintConfigSummary(string configFullPath, AppSettings settings)
    {
        var device = settings.Audio.PlaybackDevice;
        var deviceText = device is null
            ? "None"
            : $"{device.WavePlayerType} ({device.DeviceId ?? device.FriendlyName ?? "Default"}, Latency={device.Latency}ms, ForceASIOBuffer={device.ForceASIOBufferSize}, Exclusive={device.IsExclusive})";

        Console.WriteLine($"Configuration valid: {configFullPath}");
        Console.WriteLine($"  Audio: {deviceText}, SampleRate={settings.Audio.SampleRate} Hz, Volumes=Master {settings.Audio.MasterVolume}% / Music {settings.Audio.MusicVolume}% / Effect {settings.Audio.EffectVolume}%");
        Console.WriteLine($"  Input: UseRawInput={settings.Input.UseRawInput}, OsuKeys=[{string.Join(", ", settings.Input.OsuKeys)}]");
        Console.WriteLine($"  Sync:  EnableSync={settings.Sync.EnableSync}, MixSync={settings.Sync.EnableMixSync}, Preferred={settings.Sync.PreferredClient}, Stable={settings.Sync.Stable.Enabled}, Lazer={settings.Sync.Lazer.Enabled}");
        Console.WriteLine($"  Perf:  Avx512={settings.Performance.EnableAvx512}, Mmcss={settings.Performance.EnableMmcss}, RTSS={settings.Sync.EnableRtssMonitoring}");
    }
}

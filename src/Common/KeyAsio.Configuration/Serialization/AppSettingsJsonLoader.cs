using System.Text;
using System.Text.Json;

namespace KeyAsio.Configuration.Serialization;

public static class AppSettingsJsonLoader
{
    private static readonly AppSettingsJsonContext s_readContext = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new HookKeysJsonConverter() }
    });

    public static AppSettings Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("Configuration JSON content is empty.");
        }

        var trimmed = json.TrimStart('\uFEFF');
        var settings = JsonSerializer.Deserialize(trimmed, s_readContext.AppSettings)
                       ?? throw new InvalidDataException("Configuration JSON deserialized to null.");

        Normalize(settings);
        return settings;
    }

    public static AppSettings LoadFromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return Deserialize(reader.ReadToEnd());
    }

    public static AppSettings LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Configuration file not found: {fullPath}", fullPath);
        }

        var json = File.ReadAllText(fullPath, Encoding.UTF8);
        return Deserialize(json);
    }

    private static void Normalize(AppSettings settings)
    {
        settings.Sync.Stable.GeneralScanInterval = Math.Clamp(settings.Sync.Stable.GeneralScanInterval, 1, 1000);
        settings.Sync.Stable.TimingScanInterval = Math.Clamp(settings.Sync.Stable.TimingScanInterval, 1, 1000);
        settings.Sync.Lazer.GeneralScanInterval = Math.Clamp(
            settings.Sync.Lazer.GeneralScanInterval,
            AppSettingsSyncLazer.MinimumGeneralScanIntervalMs,
            1000);
        settings.Sync.Lazer.TimingScanInterval = Math.Clamp(settings.Sync.Lazer.TimingScanInterval, 1, 1000);

        int maxVolume = settings.Audio.EnableExtendedVolume ? 150 : 100;
        settings.Audio.MasterVolume = Math.Clamp(settings.Audio.MasterVolume, 0, maxVolume);
        settings.Audio.MusicVolume = Math.Clamp(settings.Audio.MusicVolume, 0, maxVolume);
        settings.Audio.EffectVolume = Math.Clamp(settings.Audio.EffectVolume, 0, maxVolume);
    }
}

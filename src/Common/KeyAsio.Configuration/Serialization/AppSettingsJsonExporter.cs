using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Milki.Extensions.MouseKeyHook;

namespace KeyAsio.Configuration.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    Converters = [typeof(HookKeysJsonConverter)])]
[JsonSerializable(typeof(AppSettings))]
internal partial class AppSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// Preserves <see cref="Enum.ToString()"/> naming (e.g. "OemSemicolon" rather than alias "Oem1")
/// so exported JSON matches <see cref="MyYamlConfigurationConverter"/>.
/// </summary>
internal sealed class HookKeysJsonConverter : JsonConverter<HookKeys>
{
    public override HookKeys Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String &&
            Enum.TryParse<HookKeys>(reader.GetString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var numeric))
        {
            return (HookKeys)numeric;
        }

        throw new JsonException($"Invalid {nameof(HookKeys)} value.");
    }

    public override void Write(Utf8JsonWriter writer, HookKeys value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

public static class AppSettingsJsonExporter
{
    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly AppSettingsJsonContext s_context = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new HookKeysJsonConverter() }
    });

    public static string Serialize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return JsonSerializer.Serialize(settings, s_context.AppSettings);
    }

    public static async Task ExportToStreamAsync(
        AppSettings settings,
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(stream);

        var json = Serialize(settings);
        if (stream.CanSeek)
        {
            stream.SetLength(0);
            stream.Position = 0;
        }

        await using var writer = new StreamWriter(stream, s_utf8NoBom, bufferSize: 4096, leaveOpen: true);
        await writer.WriteAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task ExportToFileAsync(
        AppSettings settings,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = Serialize(settings);
        await File.WriteAllTextAsync(fullPath, json, s_utf8NoBom, cancellationToken).ConfigureAwait(false);
    }
}

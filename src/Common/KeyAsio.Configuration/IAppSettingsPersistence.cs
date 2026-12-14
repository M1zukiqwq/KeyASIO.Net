using System.Security.Cryptography;
using System.Text;
using KeyAsio.Configuration.Serialization;

namespace KeyAsio.Configuration;

public interface IAppSettingsPersistence
{
    void Save();
    Task SaveAsync();
}

/// <summary>All host and plugin writes share one file and serialization order.</summary>
public sealed class AppSettingsPersistence : IAppSettingsPersistence
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private Task _lastWrite = Task.CompletedTask;
    private byte[]? _expected;
    public AppSettings Settings { get; }

    public AppSettingsPersistence(AppSettings settings, string path) : this(settings, path, Fingerprint(path)) { }

    private AppSettingsPersistence(AppSettings settings, string path, byte[]? expected)
    {
        Settings = settings;
        _path = Path.GetFullPath(path);
        _expected = expected;
    }

    public static AppSettingsPersistence Load(string path)
    {
        // Use the same bytes for deserialization and conflict detection. A second launch
        // must not rewrite the first instance's file just to read the single-instance flag.
        var bytes = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var yaml = bytes == null ? "" : Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var settings = (AppSettings)MyYamlConfigurationConverter.Instance.DeserializeSettings(
            string.IsNullOrWhiteSpace(yaml) ? "default:\r\n" : yaml, typeof(AppSettings));
        var persistence = new AppSettingsPersistence(settings, path, bytes == null ? null : SHA256.HashData(bytes));
        if (bytes == null) persistence.Save();
        return persistence;
    }

    private static byte[]? Fingerprint(string file) =>
        File.Exists(file) ? SHA256.HashData(File.ReadAllBytes(file)) : null;

    public void Save() => SaveAsync().GetAwaiter().GetResult();

    public Task SaveAsync()
    {
        lock (_gate)
        {
            // Capture the mutable settings now. A queued worker must never read a later draft.
            var yaml = MyYamlConfigurationConverter.Instance.SerializeSettings(Settings);
            var previous = _lastWrite;
            return _lastWrite = Task.Run(async () =>
            {
                // A failed save is reported to its caller and must not prevent a retry.
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Write(Encoding.UTF8.GetBytes(yaml));
            });
        }
    }

    private void Write(byte[] bytes)
    {
        var next = SHA256.HashData(bytes);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        using var fileLock = new Mutex(false, "KeyASIO.Settings." + key);
        try
        {
            if (!fileLock.WaitOne(0))
                throw new IOException("The settings file is busy.");
        }
        catch (AbandonedMutexException) { /* The previous writer exited. Recheck the file below. */ }

        try
        {
            var current = Fingerprint(_path);
            if (next.AsSpan().SequenceEqual(current))
            {
                _expected = next;
                return;
            }

            if (!current.AsSpan().SequenceEqual(_expected))
                throw new IOException("Settings changed outside this instance. Reload before saving.");

            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, _path, overwrite: true);
                _expected = next;
            }
            finally { File.Delete(temporary); }
        }
        finally { fileLock.ReleaseMutex(); }
    }
}

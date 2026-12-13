using System.Diagnostics;
using KeyAsio.Application.Models;
using Microsoft.Extensions.Logging;
using Realms;

namespace KeyAsio.Application.Services;

/// <summary>
/// Concurrent-safe, read-only dynamic Realm reader for osu!lazer's <c>client.realm</c>.
/// Copies <c>client.realm</c> to an isolated temporary snapshot (<c>FileShare.ReadWrite | FileShare.Delete</c>)
/// before opening with <c>IsReadOnly = true</c> and <c>IsDynamic = true</c>, so it never locks or mutates
/// the user's live database and remains immune to Realm SchemaVersion bumps.
/// </summary>
internal sealed class LazerRealmSkinReader
{
    private static readonly Guid s_randomSkinId = new("D39DFEFB-477C-4372-B1EA-2BCEA5FB8908");
    private readonly ILogger _logger;

    public LazerRealmSkinReader(ILogger logger)
    {
        _logger = logger;
    }

    public static string? ResolveDefaultLazerDataDirectory()
    {
        var appDataOsu = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "osu");

        var storageIni = Path.Combine(appDataOsu, "storage.ini");
        if (File.Exists(storageIni))
        {
            try
            {
                foreach (var rawLine in File.ReadLines(storageIni))
                {
                    var line = rawLine.Trim();
                    if (!line.StartsWith("FullPath", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    var customPath = line[(eq + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(customPath) && Directory.Exists(customPath))
                        return customPath;
                }
            }
            catch
            {
                // Fall back to default osu!lazer data folder.
            }
        }

        return Directory.Exists(appDataOsu) ? appDataOsu : null;
    }

    public LazerSkinInfo[]? TryReadUserSkins(string? preferredDataDir, CancellationToken cancellationToken)
    {
        var dataDir = !string.IsNullOrWhiteSpace(preferredDataDir) && Directory.Exists(preferredDataDir)
            ? preferredDataDir
            : ResolveDefaultLazerDataDirectory();

        if (string.IsNullOrWhiteSpace(dataDir))
        {
            _logger.LogDebug("osu!lazer data directory not found; skipping Realm user skin enumeration.");
            return null;
        }

        var realmPath = Path.Combine(dataDir, "client.realm");
        var filesRoot = Path.Combine(dataDir, "files");
        if (!File.Exists(realmPath))
        {
            _logger.LogDebug("osu!lazer client.realm not found at {Path}.", realmPath);
            return null;
        }

        var sw = Stopwatch.StartNew();
        var tempDir = Path.Combine(Path.GetTempPath(), "KeyASIO", "LazerRealmSnapshot", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempRealmPath = Path.Combine(tempDir, "client.realm");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Copy via FileShare.ReadWrite | FileShare.Delete so it works concurrently while osu!lazer is open.
            using (var src = new FileStream(realmPath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, bufferSize: 1024 * 1024))
            using (var dst = new FileStream(tempRealmPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, bufferSize: 1024 * 1024))
            {
                src.CopyTo(dst);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var config = new RealmConfiguration(tempRealmPath)
            {
                IsReadOnly = true,
                IsDynamic = true
            };

            var skins = new List<LazerSkinInfo>();
            using (var realm = Realm.GetInstance(config))
            {
                var skinTableName = realm.Schema.TryFindObjectSchema("Skin", out _) ? "Skin" : "SkinInfo";
                if (!realm.Schema.TryFindObjectSchema(skinTableName, out _))
                {
                    _logger.LogWarning("osu!lazer client.realm schema does not contain a Skin/SkinInfo table.");
                    return null;
                }

                foreach (var obj in realm.DynamicApi.All(skinTableName))
                {
                    if (cancellationToken.IsCancellationRequested)
                        return null;

                    var dyn = obj.DynamicApi;
                    var id = dyn.Get<Guid>("ID");
                    if (id == Guid.Empty || id == s_randomSkinId)
                        continue;

                    var isProtected = dyn.Get<bool>("Protected");
                    var deletePending = dyn.Get<bool>("DeletePending");
                    if (isProtected || deletePending)
                        continue;

                    var name = dyn.Get<string?>("Name") ?? string.Empty;
                    var creator = dyn.Get<string?>("Creator");

                    var audioFiles = new List<LazerSkinFile>();
                    var fileList = dyn.GetList<IRealmObjectBase>("Files");
                    foreach (var usage in fileList)
                    {
                        var uDyn = usage.DynamicApi;
                        var filename = uDyn.Get<string?>("Filename");
                        if (string.IsNullOrWhiteSpace(filename) || !IsRequiredSkinAudioResource(filename))
                            continue;

                        var realmFile = uDyn.Get<IRealmObjectBase?>("File");
                        var hash = realmFile?.DynamicApi.Get<string?>("Hash");
                        if (string.IsNullOrWhiteSpace(hash) || hash.Length < 2)
                            continue;

                        var fullPath = Path.Combine(filesRoot, hash[..1], hash[..2], hash);
                        if (File.Exists(fullPath))
                        {
                            audioFiles.Add(new LazerSkinFile(filename, fullPath));
                        }
                    }

                    skins.Add(new LazerSkinInfo(
                        id.ToString("D"),
                        name,
                        string.IsNullOrWhiteSpace(creator) ? null : creator,
                        audioFiles.ToArray()));
                }
            }

            sw.Stop();
            _logger.LogInformation(
                "Loaded {Count} osu!lazer user skins from read-only client.realm snapshot in {ElapsedMs:F1} ms.",
                skins.Count, sw.Elapsed.TotalMilliseconds);
            return skins.ToArray();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read osu!lazer user skins from client.realm at {Path}.", realmPath);
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Ignore transient cleanup failures.
            }
        }
    }

    private static bool IsRequiredSkinAudioResource(string filename)
    {
        var ext = Path.GetExtension(filename);
        if (!ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(filename);
        return name.Equals("combobreak", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("normal-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("soft-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("drum-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("taiko-", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("nightcore-", StringComparison.OrdinalIgnoreCase);
    }
}

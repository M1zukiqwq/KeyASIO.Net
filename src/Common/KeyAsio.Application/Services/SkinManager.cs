using System.ComponentModel;
using System.Diagnostics;
using Coosu.Shared.IO;
using dnlib.DotNet;
using KeyAsio.Application.Abstractions;
using KeyAsio.Application.Models;
using KeyAsio.Application.Utils;
using KeyAsio.Common;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Sync;
using KeyAsio.Sync.Abstractions;
using KeyAsio.Sync.Sources;
using KeyAsio.Sync.Sources.Lazer;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Application.Services;

public sealed class SkinManager : ISkinResourceProvider, IDisposable
{
    private static readonly HashSet<string> s_resourcesKeys =
    [
        "taiko-normal-hitclap", "taiko-normal-hitfinish", "taiko-normal-hitnormal", "taiko-normal-hitwhistle",
        "taiko-soft-hitclap", "taiko-soft-hitfinish", "taiko-soft-hitnormal", "taiko-soft-hitwhistle",

        "drum-hitclap", "drum-hitfinish", "drum-hitnormal", "drum-hitwhistle",
        "drum-sliderslide", "drum-slidertick", "drum-sliderwhistle",

        "normal-hitclap", "normal-hitfinish", "normal-hitnormal", "normal-hitwhistle",
        "normal-sliderslide", "normal-slidertick", "normal-sliderwhistle",

        "soft-sliderslide", "soft-slidertick", "soft-sliderwhistle",
        "soft-hitclap", "soft-hitfinish", "soft-hitnormal", "soft-hitwhistle",

        "combobreak",
        "nightcore-clap", "nightcore-finish", "nightcore-hat", "nightcore-kick"
    ];

    // Lazer built-in skin folders (mirroring osu.Game SkinInfo well-known GUIDs).
    // Folder uses a synthetic identifier; actual audio files are resolved through extracted resources.
    private static readonly (string Guid, SkinDescription Description)[] s_lazerBuiltinSkins =
    [
        ("CFFA69DE-B3E3-4DEE-8563-3C4F425C05D0",
            new SkinDescription("argon", "{lazer-argon}", "osu! \"argon\" (2022)", "team osu!")),
        ("9FC9CF5D-0F16-4C71-8256-98868321AC43",
            new SkinDescription("argon_pro", "{lazer-argon_pro}", "osu! \"argon\" pro (2022)", "team osu!")),
        ("2991CFD8-2140-469A-BCB9-2EC23FBCE4AD",
            new SkinDescription("triangles", "{lazer-triangles}", "osu! \"triangles\" (2017)", "team osu!")),
        ("81F02CD3-EEC6-4865-AC23-FAE26A386187",
            new SkinDescription("classic", "{lazer-classic}", "osu! \"classic\" (2013)", "team osu!")),
        ("0555C76A-CC6B-4BB4-9548-DF76BA72EF25",
            new SkinDescription("retro", "{lazer-retro}", "osu! \"retro\" (2008)", "team osu!")),
    ];

    private static readonly HashSet<Guid> s_lazerBuiltinSkinIds =
    [
        new("CFFA69DE-B3E3-4DEE-8563-3C4F425C05D0"),
        new("9FC9CF5D-0F16-4C71-8256-98868321AC43"),
        new("2991CFD8-2140-469A-BCB9-2EC23FBCE4AD"),
        new("81F02CD3-EEC6-4865-AC23-FAE26A386187"),
        new("0555C76A-CC6B-4BB4-9548-DF76BA72EF25"),
        new("D39DFEFB-477C-4372-B1EA-2BCEA5FB8908"), // RandomSkin
    ];

    private static readonly string[] s_audioExtensions = [".wav", ".mp3", ".ogg"];

    // Maps lazer built-in skin Folder → resource path prefix in osu.Game.Resources.dll.
    // Retro has no gameplay audio samples; it shares Legacy (classic) sounds.
    private static readonly Dictionary<string, string> s_lazerBuiltinResourcePrefixes = new()
    {
        ["{lazer-argon}"] = "Samples.Gameplay.Argon",
        ["{lazer-argon_pro}"] = "Samples.Gameplay.ArgonPro",
        ["{lazer-triangles}"] = "Samples.Gameplay",
        ["{lazer-classic}"] = "Skins.Legacy",
        ["{lazer-retro}"] = "Skins.Legacy",
    };

    private readonly ILogger<SkinManager> _logger;
    private readonly AppSettings _appSettings;
    private readonly AudioCacheManager _audioCacheManager;
    private readonly IApplicationDispatcher _dispatcher;
    private readonly ApplicationState _sharedViewModel;
    private readonly LazerMemoryGameSyncSource? _lazerSyncSource;
    private readonly SyncSessionContext _syncSessionContext;
    private readonly GameSyncSourceCoordinator _syncSourceCoordinator;
    private readonly SkinSelectionPreferences _skinSelectionPreferences;
    private readonly SkinListCache _skinListCache;
    private readonly LazerRealmSkinReader _lazerRealmSkinReader;

    private readonly AsyncLock _stableLock = new();
    private readonly AsyncLock _lazerLock = new();

    private CancellationTokenSource? _processPollingCts;
    private Task? _processPollingTask;
    private CancellationTokenSource? _stableLoadCts;
    private CancellationTokenSource? _lazerLoadCts;

    private readonly AsyncSequentialWorker _stableSkinWorker;
    private readonly AsyncSequentialWorker _lazerSkinWorker;
    private bool _disposed;

    private readonly Dictionary<string, byte[]> _stableDefaultResources = new();
    private readonly Dictionary<string, IBeatmapResourceCatalog> _lazerSkinCatalogs = new();
    private readonly Dictionary<string, byte[]> _lazerDefaultResources = new();

    private LazerSkinInfo[]? _lazerSkinInfos;
    private string? _detectedLazerExeDirectory;
    private string? _detectedLazerDataDirectory;
    private string? _extractedStablePath;
    private string? _extractedLazerExePath;

    public SkinManager(IApplicationDispatcher dispatcher,
        ILogger<SkinManager> logger,
        AppSettings appSettings,
        AudioCacheManager audioCacheManager,
        ApplicationState sharedViewModel,
        GameSyncSourceCoordinator syncSourceCoordinator,
        LazerMemoryGameSyncSource? lazerSyncSource,
        SyncSessionContext syncSessionContext)
    {
        _logger = logger;
        _appSettings = appSettings;
        _audioCacheManager = audioCacheManager;
        _dispatcher = dispatcher;
        _sharedViewModel = sharedViewModel;
        _lazerSyncSource = lazerSyncSource;
        _syncSessionContext = syncSessionContext;
        _syncSourceCoordinator = syncSourceCoordinator;
        _skinSelectionPreferences = new SkinSelectionPreferences(appSettings.Sync);
        _skinListCache = new SkinListCache(logger);
        _lazerRealmSkinReader = new LazerRealmSkinReader(logger);

        _sharedViewModel.PropertyChanged += ApplicationState_PropertyChanged;
        _appSettings.Sync.Stable.PropertyChanged += StableSettings_PropertyChanged;
        _appSettings.Sync.Lazer.PropertyChanged += LazerSettings_PropertyChanged;

        _stableSkinWorker = new AsyncSequentialWorker(_logger, "StableSkinManagerWorker");
        _lazerSkinWorker = new AsyncSequentialWorker(_logger, "LazerSkinManagerWorker");

        if (_lazerSyncSource != null)
        {
            _lazerSyncSource.LazerEnvironmentChanged += OnLazerEnvironmentChanged;
            _lazerSyncSource.CurrentSkinIdChanged += OnLazerCurrentSkinIdChanged;
        }

        _syncSourceCoordinator.ClientTypeChanged += OnClientTypeChanged;
    }

    public bool IsStarted => _processPollingCts != null;

    public event Action? ResourcesChanged;
    public event Action? EnvironmentChanged;

    public string? EffectiveStableDirectory =>
        string.IsNullOrWhiteSpace(_appSettings.Sync.Stable.InstallDirectory)
            ? null
            : _appSettings.Sync.Stable.InstallDirectory;

    public string? EffectiveLazerDataDirectory =>
        !string.IsNullOrWhiteSpace(_appSettings.Sync.Lazer.DataDirectory)
            ? _appSettings.Sync.Lazer.DataDirectory
            : !string.IsNullOrWhiteSpace(_detectedLazerDataDirectory)
                ? _detectedLazerDataDirectory
                : _lazerSyncSource?.LazerDataDirectory ?? OsuLocator.ResolveDefaultLazerDataDirectory();

    public string? EffectiveLazerExecutableDirectory =>
        !string.IsNullOrWhiteSpace(_appSettings.Sync.Lazer.ExecutableDirectory)
            ? _appSettings.Sync.Lazer.ExecutableDirectory
            : !string.IsNullOrWhiteSpace(_detectedLazerExeDirectory)
                ? _detectedLazerExeDirectory
                : _lazerSyncSource?.LazerExecutableDirectory ?? OsuLocator.FindDefaultLazerExecutableDirectory();

    public bool TryGetStableResource(string key, out byte[] data)
    {
        return _stableDefaultResources.TryGetValue(key, out data);
    }

    public bool TryGetSkinCatalog(string folder, out IBeatmapResourceCatalog catalog)
    {
        return _lazerSkinCatalogs.TryGetValue(folder, out catalog);
    }

    public bool TryGetLazerResource(string skinFolder, string key, out byte[] data)
    {
        if (_lazerDefaultResources.TryGetValue($"{skinFolder}:{key}", out data))
            return true;

        if (_lazerDefaultResources.TryGetValue($"{{lazer-classic}}:{key}", out data))
            return true;

        if (_lazerDefaultResources.TryGetValue($"{{lazer-triangles}}:{key}", out data))
            return true;

        return false;
    }

    public Task ReloadSkinsAsync(GameClientType? clientType = null)
    {
        if (clientType == GameClientType.Stable)
        {
            _extractedStablePath = null;
            _stableDefaultResources.Clear();
            return RefreshStableSkinsAsync();
        }

        if (clientType == GameClientType.Lazer)
        {
            _lazerSkinInfos = null;
            _extractedLazerExePath = null;
            _lazerDefaultResources.Clear();
            return RefreshLazerSkinsAsync();
        }

        _extractedStablePath = null;
        _stableDefaultResources.Clear();
        _lazerSkinInfos = null;
        _extractedLazerExePath = null;
        _lazerDefaultResources.Clear();
        return Task.WhenAll(RefreshStableSkinsAsync(), RefreshLazerSkinsAsync());
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsStarted)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_appSettings.Sync.Stable.InstallDirectory))
        {
            CheckStableRegistry();
        }

        _detectedLazerExeDirectory ??= _lazerSyncSource?.LazerExecutableDirectory
                                       ?? FindLazerExeDirectory()
                                       ?? OsuLocator.FindDefaultLazerExecutableDirectory();
        _detectedLazerDataDirectory ??= _lazerSyncSource?.LazerDataDirectory
                                        ?? OsuLocator.ResolveDefaultLazerDataDirectory();

        _sharedViewModel.ActiveClientType = _syncSessionContext.ClientType;

        _ = RefreshStableSkinsAsync();
        _ = RefreshLazerSkinsAsync();

        StartProcessListener();
        EnvironmentChanged?.Invoke();
    }

    public void Stop()
    {
        StopProcessListener();
        StopStableRefreshTask();
        StopLazerRefreshTask();
    }

    private void StableSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSyncStable.InstallDirectory))
        {
            _extractedStablePath = null;
            _stableDefaultResources.Clear();
            EnvironmentChanged?.Invoke();
            _ = RefreshStableSkinsAsync();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncStable.AllowAutoLoadSkins))
        {
            _ = RefreshStableSkinsAsync();
        }
    }

    private void LazerSettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsSyncLazer.DataDirectory))
        {
            _lazerSkinInfos = null;
            EnvironmentChanged?.Invoke();
            _ = RefreshLazerSkinsAsync();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncLazer.ExecutableDirectory))
        {
            _extractedLazerExePath = null;
            _lazerDefaultResources.Clear();
            EnvironmentChanged?.Invoke();
            _ = RefreshLazerSkinsAsync();
        }
        else if (e.PropertyName == nameof(AppSettingsSyncLazer.AllowAutoLoadSkins))
        {
            _ = RefreshLazerSkinsAsync();
        }
    }

    private void ApplicationState_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ApplicationState.SelectedStableSkin))
        {
            _skinSelectionPreferences.OnSelectionChanged(
                GameClientType.Stable,
                _sharedViewModel.SelectedStableSkin);
            if (_sharedViewModel.ActiveClientType == GameClientType.Stable)
            {
                _audioCacheManager.ClearAll();
            }
        }
        else if (e.PropertyName == nameof(ApplicationState.SelectedLazerSkin))
        {
            _skinSelectionPreferences.OnSelectionChanged(
                GameClientType.Lazer,
                _sharedViewModel.SelectedLazerSkin);
            if (_sharedViewModel.ActiveClientType == GameClientType.Lazer)
            {
                _audioCacheManager.ClearAll();
            }
        }
    }

    private void OnLazerEnvironmentChanged(string? exeDirectory, string? dataDirectory)
    {
        bool exeChanged = false;
        bool dataChanged = false;

        var resolvedExeDir = !string.IsNullOrWhiteSpace(exeDirectory) ? exeDirectory : FindLazerExeDirectory();
        if (!string.IsNullOrWhiteSpace(resolvedExeDir) &&
            !string.Equals(_detectedLazerExeDirectory, resolvedExeDir, StringComparison.OrdinalIgnoreCase))
        {
            _detectedLazerExeDirectory = resolvedExeDir;
            if (string.IsNullOrWhiteSpace(_appSettings.Sync.Lazer.ExecutableDirectory))
            {
                _extractedLazerExePath = null;
                _lazerDefaultResources.Clear();
            }
            exeChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory) &&
            !string.Equals(_detectedLazerDataDirectory, dataDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _detectedLazerDataDirectory = dataDirectory;
            if (string.IsNullOrWhiteSpace(_appSettings.Sync.Lazer.DataDirectory))
            {
                _lazerSkinInfos = null;
            }
            dataChanged = true;
        }

        if (!exeChanged && !dataChanged && _lazerSkinInfos != null)
            return;

        _logger.LogInformation(
            "Lazer environment updated: exe={ExeDir}, data={DataDir}",
            _detectedLazerExeDirectory, _detectedLazerDataDirectory);

        EnvironmentChanged?.Invoke();
        _ = RefreshLazerSkinsAsync();
    }

    private void OnLazerCurrentSkinIdChanged(Guid skinId)
    {
        if (skinId == Guid.Empty || s_lazerBuiltinSkinIds.Contains(skinId))
            return;

        if (!_appSettings.Sync.Lazer.AllowAutoLoadSkins)
            return;

        var existing = _lazerSkinInfos;
        if (existing != null)
        {
            var idString = skinId.ToString("D");
            foreach (var info in existing)
            {
                if (string.Equals(info.Id, idString, StringComparison.OrdinalIgnoreCase))
                    return;
            }
        }

        _logger.LogInformation("Detected newly active osu!lazer user skin {SkinId}; refreshing Realm skin list.", skinId);
        _lazerSkinInfos = null;
        _ = RefreshLazerSkinsAsync();
    }

    private string? FindLazerExeDirectory()
    {
        var processId = _syncSessionContext.ProcessId;
        if (processId > 0 && _syncSessionContext.ClientType == GameClientType.Lazer)
        {
            try
            {
                var exactMatch =
                    OsuLocator.FindLazerExeDirectoryFromRunningProcess([Process.GetProcessById(processId)]);
                if (exactMatch != null)
                    return exactMatch;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
            }
        }

        return OsuLocator.FindLazerExeDirectoryFromRunningProcess();
    }

    private void OnClientTypeChanged(GameClientType newClientType)
    {
        if (_sharedViewModel.ActiveClientType == newClientType)
            return;

        _logger.LogInformation("Active sync client type changed to {ClientType}", newClientType);
        _sharedViewModel.ActiveClientType = newClientType;

        if (newClientType == GameClientType.Lazer)
        {
            var detectedExe = _lazerSyncSource?.LazerExecutableDirectory ?? FindLazerExeDirectory();
            var detectedData = _lazerSyncSource?.LazerDataDirectory;
            if (!string.IsNullOrWhiteSpace(detectedExe) || !string.IsNullOrWhiteSpace(detectedData))
            {
                OnLazerEnvironmentChanged(detectedExe, detectedData);
            }
        }
        else
        {
            InspectRunningProcesses(Process.GetProcessesByName("osu!"));
        }
    }

    private void StartProcessListener()
    {
        InspectRunningProcesses(Process.GetProcessesByName("osu!"));

        try
        {
            _processPollingCts = new CancellationTokenSource();
            var token = _processPollingCts.Token;
            _processPollingTask = Task.Run(() => ProcessPollingLoop(token), token);
            _logger.LogInformation("Osu process listener started.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start process polling.");
        }
    }

    private void StopProcessListener()
    {
        try
        {
            _processPollingCts?.Cancel();
            try
            {
                _processPollingTask?.Wait(1000);
            }
            catch (AggregateException)
            {
            }

            _processPollingCts?.Dispose();
            _processPollingCts = null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping process polling.");
        }
    }

    private async Task ProcessPollingLoop(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        bool wasRunning = IsOsuRunning();

        while (await timer.WaitForNextTickAsync(token))
        {
            var processes = Process.GetProcessesByName("osu!");
            bool isRunning = processes.Length > 0;

            if (isRunning && !wasRunning)
            {
                _logger.LogInformation("Detected osu! process start via polling.");
                InspectRunningProcesses(processes);
            }
            else
            {
                foreach (var p in processes)
                {
                    p.Dispose();
                }
            }

            wasRunning = isRunning;
        }
    }

    private static bool IsOsuRunning()
    {
        var processes = Process.GetProcessesByName("osu!");
        bool any = processes.Length > 0;
        foreach (var p in processes) p.Dispose();
        return any;
    }

    private void InspectRunningProcesses(Process[] processes)
    {
        try
        {
            string? stablePath = null;
            string? lazerExePath = null;

            foreach (var proc in processes)
            {
                try
                {
                    if (stablePath == null &&
                        KeyAsio.Core.Memory.OsuProcessFilter.IsStableProcess(proc, out var stableImage) &&
                        !string.IsNullOrEmpty(stableImage))
                    {
                        var dir = Path.GetDirectoryName(Path.GetFullPath(stableImage));
                        if (Directory.Exists(dir)) stablePath = dir;
                    }
                    else if (lazerExePath == null &&
                             KeyAsio.Core.Memory.OsuProcessFilter.IsLazerProcess(proc, out var lazerImage) &&
                             !string.IsNullOrEmpty(lazerImage))
                    {
                        var dir = Path.GetDirectoryName(Path.GetFullPath(lazerImage));
                        if (Directory.Exists(dir)) lazerExePath = dir;
                    }
                }
                finally
                {
                    proc.Dispose();
                }
            }

            if (stablePath != null &&
                !string.Equals(_appSettings.Sync.Stable.InstallDirectory, stablePath, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Auto-detected osu!stable path: {Path}", stablePath);
                _appSettings.Sync.Stable.InstallDirectory = stablePath;
            }

            if (lazerExePath != null &&
                !string.Equals(_detectedLazerExeDirectory, lazerExePath, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Auto-detected osu!lazer executable directory: {Path}", lazerExePath);
                _detectedLazerExeDirectory = lazerExePath;
                if (string.IsNullOrWhiteSpace(_appSettings.Sync.Lazer.ExecutableDirectory))
                {
                    _extractedLazerExePath = null;
                    _lazerDefaultResources.Clear();
                }
                EnvironmentChanged?.Invoke();
                _ = RefreshLazerSkinsAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error inspecting osu! process module.");
        }
    }

    private async Task RefreshStableSkinsAsync()
    {
        using var @lock = await _stableLock.LockAsync();

        StopStableRefreshTask();

        if (!_appSettings.Sync.Stable.AllowAutoLoadSkins)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                ReplaceSkins(GameClientType.Stable, [SkinDescription.Internal], SkinDescription.Internal);
                _stableDefaultResources.Clear();
                _extractedStablePath = null;
            });
            return;
        }

        _stableLoadCts = new CancellationTokenSource();
        var token = _stableLoadCts.Token;

        _stableSkinWorker.Enqueue(async () => await LoadStableSkinsInternalAsync(token));
    }

    private async Task RefreshLazerSkinsAsync()
    {
        using var @lock = await _lazerLock.LockAsync();

        StopLazerRefreshTask();

        _lazerLoadCts = new CancellationTokenSource();
        var token = _lazerLoadCts.Token;

        _lazerSkinWorker.Enqueue(async () => await LoadLazerSkinsInternalAsync(token));
    }

    private void CheckStableRegistry()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (OsuLocator.FindStableFromRegistry() is { } path)
            {
                _appSettings.Sync.Stable.InstallDirectory = path;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurs while finding osu!stable in registry");
        }
    }

    private async Task LoadStableSkinsInternalAsync(CancellationToken token)
    {
        var cachedSkins = _skinListCache.Get(GameClientType.Stable);
        if (cachedSkins.Count > 0)
        {
            await PublishSkinListAsync(cachedSkins.ToList(), GameClientType.Stable, token);
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        var stableFolder = EffectiveStableDirectory;
        if (string.IsNullOrWhiteSpace(stableFolder) || !Directory.Exists(stableFolder))
        {
            if (cachedSkins.Count == 0)
            {
                await PublishSkinListAsync([SkinDescription.Internal], GameClientType.Stable, token);
            }

            return;
        }

        ExtractDefaultResources(stableFolder, token);

        var skinsDir = Path.Combine(stableFolder, "Skins");
        if (!Directory.Exists(skinsDir))
        {
            if (cachedSkins.Count == 0)
            {
                await PublishSkinListAsync(
                    [SkinDescription.Internal, SkinDescription.Classic],
                    GameClientType.Stable,
                    token);
            }

            ResourcesChanged?.Invoke();
            return;
        }

        var directories = Directory.EnumerateDirectories(skinsDir);
        var loadedSkins = new List<SkinDescription>();

        foreach (var dir in directories)
        {
            if (token.IsCancellationRequested) return;
            var iniPath = Path.Combine(dir, "skin.ini");
            string? name = null;
            string? author = null;
            if (File.Exists(iniPath))
            {
                (name, author) = ReadIniFile(iniPath);
            }

            var skinDescription = new SkinDescription(Path.GetFileName(dir), dir, name, author);
            _logger.LogDebug("Find stable skin: {SkinDescription}", skinDescription);
            loadedSkins.Add(skinDescription);
        }

        var newSkinList = new List<SkinDescription> { SkinDescription.Internal, SkinDescription.Classic };
        newSkinList.AddRange(OrderUserSkins(loadedSkins));

        _skinListCache.Save(GameClientType.Stable, newSkinList);
        await PublishSkinListAsync(newSkinList, GameClientType.Stable, token);
        ResourcesChanged?.Invoke();
    }

    private async Task LoadLazerSkinsInternalAsync(CancellationToken token)
    {
        var allowUserSkins = _appSettings.Sync.Lazer.AllowAutoLoadSkins;
        var cachedSkins = allowUserSkins ? _skinListCache.Get(GameClientType.Lazer) : [];

        if (cachedSkins.Count > 0)
        {
            await PublishSkinListAsync(cachedSkins.ToList(), GameClientType.Lazer, token);
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        _lazerSkinCatalogs.Clear();

        var newSkinList = new List<SkinDescription> { SkinDescription.Internal };
        foreach (var (_, description) in s_lazerBuiltinSkins)
        {
            newSkinList.Add(description);
        }

        // Always extract Lazer built-in gameplay audio (argon/triangles/classic/retro) when resources dll is available.
        ExtractLazerDefaultResources(EffectiveLazerExecutableDirectory, token);

        if (allowUserSkins)
        {
            var dataDir = EffectiveLazerDataDirectory;
            _lazerSkinInfos ??= _lazerRealmSkinReader.TryReadUserSkins(dataDir, token);

            var lazerUserSkins = new List<SkinDescription>();
            if (_lazerSkinInfos != null)
            {
                foreach (var info in _lazerSkinInfos)
                {
                    if (token.IsCancellationRequested) return;

                    var folder = $"{{lazer-skin:{info.Id}}}";
                    var folderName = string.IsNullOrWhiteSpace(info.Name) ? info.Id : info.Name;

                    if (info.Files.Length > 0)
                    {
                        var catalog = BeatmapResourceCatalog.FromMappings(
                            info.Files.Select(f => new BeatmapResource(f.Name, f.Path)),
                            rootPath: null,
                            cacheKey: $"lazer-skin:{info.Id}");
                        _lazerSkinCatalogs[folder] = catalog;
                    }

                    lazerUserSkins.Add(new SkinDescription(
                        folderName,
                        folder,
                        string.IsNullOrWhiteSpace(info.Name) ? null : info.Name,
                        info.Creator));
                }
            }
            else
            {
                var knownFolders = newSkinList
                    .Select(static skin => skin.FolderName)
                    .ToHashSet(StringComparer.Ordinal);
                lazerUserSkins.AddRange(cachedSkins.Where(skin => knownFolders.Add(skin.FolderName)));
            }

            newSkinList.AddRange(OrderUserSkins(lazerUserSkins));

            if (_lazerSkinInfos != null)
            {
                _skinListCache.Save(GameClientType.Lazer, newSkinList);
            }
        }

        await PublishSkinListAsync(newSkinList, GameClientType.Lazer, token);
        ResourcesChanged?.Invoke();
    }

    private static IEnumerable<SkinDescription> OrderUserSkins(IEnumerable<SkinDescription> userSkins)
        => userSkins.OrderBy(static s => s.Description, StringComparer.OrdinalIgnoreCase);

    internal async Task PublishSkinListAsync(
        List<SkinDescription> newSkinList,
        GameClientType clientType,
        CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        await _dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var selectedName = _skinSelectionPreferences.Get(clientType);
            var targetSkin = clientType == GameClientType.Lazer
                ? newSkinList.FirstOrDefault(k => k.Folder == selectedName)
                  ?? newSkinList.FirstOrDefault(k => k.FolderName == selectedName)
                : newSkinList.FirstOrDefault(k => k.FolderName == selectedName);
            targetSkin ??= SkinDescription.Internal;
            ReplaceSkins(clientType, newSkinList, targetSkin);
        });
    }

    private void ReplaceSkins(GameClientType clientType, List<SkinDescription> skins, SkinDescription selection)
    {
        // Clearing ItemsSource synchronously writes null back through ComboBox.SelectedItem.
        _skinSelectionPreferences.ApplyProgrammaticSelection(() =>
        {
            if (clientType == GameClientType.Lazer)
            {
                _sharedViewModel.LazerSkins.Clear();
                _sharedViewModel.LazerSkins.AddRange(skins);
                _sharedViewModel.SelectedLazerSkin = selection;
            }
            else
            {
                _sharedViewModel.StableSkins.Clear();
                _sharedViewModel.StableSkins.AddRange(skins);
                _sharedViewModel.SelectedStableSkin = selection;
            }
        });
    }

    private void ExtractDefaultResources(string osuPath, CancellationToken token)
    {
        if (_stableDefaultResources.Count > 0 &&
            string.Equals(_extractedStablePath, osuPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _stableDefaultResources.Clear();
        var dllPath = Path.Combine(osuPath, "osu!gameplay.dll");
        if (!File.Exists(dllPath))
        {
            return;
        }

        try
        {
            if (token.IsCancellationRequested) return;

            using var module = ModuleDefMD.Load(dllPath);
            var resource = module.Resources.FindEmbeddedResource("osu_gameplay.ResourcesStore.resources");
            if (resource == null)
            {
                return;
            }

            using var stream = resource.CreateReader().AsStream();
            using var reader = new System.Resources.ResourceReader(stream);

            foreach (var resourcesKey in s_resourcesKeys)
            {
                try
                {
                    reader.GetResourceData(resourcesKey, out var resourceType, out var resourceData);

                    if (!resourceType.Contains("ResourceTypeCode.ByteArray")) return;
                    if (resourceData.Length <= 4) return;

                    var bytes = resourceData.AsSpan(4).ToArray();
                    _stableDefaultResources[resourcesKey] = bytes;
                    _logger.LogDebug("Extracted '{ResourcesKey}' ({Bytes} bytes)", resourcesKey, bytes.Length);
                }
                catch (ArgumentException)
                {
                    _logger.LogWarning("Resource '{ResourcesKey}' not found in osu!gameplay.dll", resourcesKey);
                }
            }

            _extractedStablePath = osuPath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract default resources from osu!gameplay.dll");
        }
    }

    private void ExtractLazerDefaultResources(string? exeDir, CancellationToken token)
    {
        if (string.IsNullOrEmpty(exeDir))
        {
            _logger.LogDebug("Lazer exe directory not available; skipping default resource extraction.");
            return;
        }

        if (_lazerDefaultResources.Count > 0 &&
            string.Equals(_extractedLazerExePath, exeDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _lazerDefaultResources.Clear();
        var dllPath = Path.Combine(exeDir, "osu.Game.Resources.dll");
        if (!File.Exists(dllPath))
        {
            _logger.LogDebug("osu.Game.Resources.dll not found at {Path}", dllPath);
            return;
        }

        try
        {
            if (token.IsCancellationRequested) return;

            using var module = ModuleDefMD.Load(dllPath);
            var assemblyName = module.Assembly?.Name ?? "osu.Game.Resources";

            var embeddedResources = new Dictionary<string, EmbeddedResource>(StringComparer.OrdinalIgnoreCase);
            foreach (var res in module.Resources)
            {
                if (res is EmbeddedResource emb)
                    embeddedResources[emb.Name] = emb;
            }

            var extractedByPrefix = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.OrdinalIgnoreCase);

            foreach (var (skinFolder, pathPrefix) in s_lazerBuiltinResourcePrefixes)
            {
                var dotPrefix = pathPrefix.Replace('/', '.');
                if (!extractedByPrefix.TryGetValue(dotPrefix, out var prefixResources))
                {
                    prefixResources = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                    foreach (var key in s_resourcesKeys)
                    {
                        if (token.IsCancellationRequested) return;

                        foreach (var ext in s_audioExtensions)
                        {
                            var manifestName = $"{assemblyName}.{dotPrefix}.{key}{ext}";
                            if (!embeddedResources.TryGetValue(manifestName, out var emb))
                                continue;

                            try
                            {
                                var bytes = emb.CreateReader().ReadRemainingBytes();
                                prefixResources[key] = bytes;
                                _logger.LogDebug("Extracted '{Key}' for {Skin} from osu.Game.Resources.dll ({Bytes} bytes)",
                                    key, skinFolder, bytes.Length);
                                break;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to extract '{Key}' for {Skin} from osu.Game.Resources.dll",
                                    key, skinFolder);
                                break;
                            }
                        }
                    }

                    extractedByPrefix[dotPrefix] = prefixResources;
                }

                foreach (var (key, bytes) in prefixResources)
                {
                    _lazerDefaultResources[$"{skinFolder}:{key}"] = bytes;
                }
            }

            _extractedLazerExePath = exeDir;
            _logger.LogInformation("Extracted {Count} lazer default audio resources from osu.Game.Resources.dll",
                _lazerDefaultResources.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to extract default resources from osu.Game.Resources.dll");
        }
    }

    private static (string?, string?) ReadIniFile(string iniFile)
    {
        string? name = null;
        string? author = null;

        using var fs = File.Open(iniFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sr = new StreamReader(fs);

        using var lineReader = new EphemeralLineReader(sr);
        ReadOnlyMemory<char>? currentLineMemory;

        while ((currentLineMemory = lineReader.ReadLine()) != null)
        {
            var lineSpan = currentLineMemory.Value.Span;

            var commentIndex = lineSpan.IndexOf("//");
            if (commentIndex >= 0)
            {
                lineSpan = lineSpan.Slice(0, commentIndex);
            }

            var trimmedLineSpan = lineSpan.Trim();

            if (trimmedLineSpan.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
            {
                name = trimmedLineSpan.Slice(5).TrimStart().ToString();
            }
            else if (trimmedLineSpan.StartsWith("Author:", StringComparison.OrdinalIgnoreCase))
            {
                author = trimmedLineSpan.Slice(7).TrimStart().ToString();
            }

            if (name is not null && author is not null)
            {
                break;
            }
        }

        return (name, author);
    }

    private void StopStableRefreshTask()
    {
        if (_stableLoadCts != null)
        {
            _stableLoadCts.Cancel();
            _stableLoadCts.Dispose();
        }

        _stableLoadCts = null;
    }

    private void StopLazerRefreshTask()
    {
        if (_lazerLoadCts != null)
        {
            _lazerLoadCts.Cancel();
            _lazerLoadCts.Dispose();
        }

        _lazerLoadCts = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        _sharedViewModel.PropertyChanged -= ApplicationState_PropertyChanged;
        _appSettings.Sync.Stable.PropertyChanged -= StableSettings_PropertyChanged;
        _appSettings.Sync.Lazer.PropertyChanged -= LazerSettings_PropertyChanged;
        if (_lazerSyncSource is not null)
        {
            _lazerSyncSource.LazerEnvironmentChanged -= OnLazerEnvironmentChanged;
            _lazerSyncSource.CurrentSkinIdChanged -= OnLazerCurrentSkinIdChanged;
        }

        _syncSourceCoordinator.ClientTypeChanged -= OnClientTypeChanged;
        _stableSkinWorker.Dispose();
        _lazerSkinWorker.Dispose();
    }
}

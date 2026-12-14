using System.ComponentModel;
using System.Diagnostics;
using Coosu.Beatmap.Sections.GamePlay;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Hitsounds.Playback;
using KeyAsio.Core.OsuAudio.Utils;
using KeyAsio.Configuration;
using KeyAsio.Configuration.Models;
using KeyAsio.Application.Models;
using KeyAsio.Sync.Models;
using KeyAsio.Sync.AudioProviders;
using KeyAsio.Sync.Services;
using KeyAsio.Common;
using Microsoft.Extensions.Logging;
using Milki.Extensions.MouseKeyHook;
using NAudio.Wave;

namespace KeyAsio.Application.Services;

public class KeyboardBindingInitializer : IDisposable
{
    private static readonly HookModifierKeys[] s_modifiers =
    [
        HookModifierKeys.None,
        HookModifierKeys.Control,
        HookModifierKeys.Shift,
        HookModifierKeys.Alt,
        HookModifierKeys.Control | HookModifierKeys.Alt,
        HookModifierKeys.Control | HookModifierKeys.Shift,
        HookModifierKeys.Shift | HookModifierKeys.Alt,
        HookModifierKeys.Control | HookModifierKeys.Shift | HookModifierKeys.Alt
    ];

    private readonly ILogger<KeyboardBindingInitializer> _logger;
    private readonly AppSettings _appSettings;
    private readonly AudioCacheManager _audioCacheManager;
    private readonly IPlaybackEngine _playbackEngine;
    private readonly GameplaySessionManager _gameplaySessionManager;
    private readonly SfxPlaybackService _sfxPlaybackService;
    private readonly SkinManager _skinManager;
    private readonly ApplicationState _sharedViewModel;

    private IKeyboardHook _keyboardHook = null!;
    public IKeyboardHook KeyboardHook => _keyboardHook;
    private readonly List<Guid> _registerList = new();
    private readonly List<PlaybackInfo> _playbackBuffer = new(64);
    private readonly OsuAudioFileCache _osuAudioFileCache = new();
    private bool _isSetup;
    private bool _disposed;

    private CachedAudio? _cachedKeyOnlyAudio;
    private KeyOnlySkinSource _cachedKeyOnlySource;
    private string? _cachedKeyOnlySkinFolder;
    private string? _cachedKeyOnlySkinFolderName;
    private string? _cachedKeyOnlyStableSkinName;
    private string? _cachedKeyOnlyOsuFolder;
    private int _cachedKeyOnlySampleRate;
    private int _cachedKeyOnlyChannels;

    public KeyboardBindingInitializer(
        ILogger<KeyboardBindingInitializer> logger,
        AppSettings appSettings,
        AudioCacheManager audioCacheManager,
        IPlaybackEngine playbackEngine,
        GameplaySessionManager gameplaySessionManager,
        SfxPlaybackService sfxPlaybackService,
        SkinManager skinManager,
        ApplicationState sharedViewModel)
    {
        _logger = logger;
        _appSettings = appSettings;
        _audioCacheManager = audioCacheManager;
        _playbackEngine = playbackEngine;
        _gameplaySessionManager = gameplaySessionManager;
        _sfxPlaybackService = sfxPlaybackService;
        _skinManager = skinManager;
        _sharedViewModel = sharedViewModel;
    }

    public void Setup()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isSetup) return;
        _isSetup = true;
        _appSettings.Input.PropertyChanged += Input_PropertyChanged;
        _skinManager.ResourcesChanged += InvalidateKeyOnlyAudioCache;
        RecreateKeyboardHook();
    }

    private void InvalidateKeyOnlyAudioCache()
    {
        _cachedKeyOnlyAudio = null;
        _cachedKeyOnlySkinFolder = null;
        _cachedKeyOnlySkinFolderName = null;
        _cachedKeyOnlyStableSkinName = null;
        _cachedKeyOnlyOsuFolder = null;
        _cachedKeyOnlySampleRate = 0;
        _cachedKeyOnlyChannels = 0;
    }

    private void RegisterKeys(IEnumerable<HookKeys> keys, bool strict)
    {
        foreach (var key in keys.Distinct())
        {
            try
            {
                RegisterKey(key);
            }
            catch (Exception ex) when (!strict)
            {
                _logger.LogWarning(ex, "Failed to register key {Key}", key);
            }
        }
    }

    public void UnregisterAll()
    {
        if (_keyboardHook == null)
        {
            _registerList.Clear();
            return;
        }

        foreach (var guid in _registerList.ToList())
        {
            _keyboardHook.TryUnregister(guid);
        }

        _registerList.Clear();
    }

    public void RegisterAllKeys(bool strict = false)
    {
        var keys = new HashSet<HookKeys>();
        if (_appSettings.Input.OsuKeys != null) keys.UnionWith(_appSettings.Input.OsuKeys);
        if (_appSettings.Input.TaikoKeys != null) keys.UnionWith(_appSettings.Input.TaikoKeys);
        if (_appSettings.Input.CatchKeys != null) keys.UnionWith(_appSettings.Input.CatchKeys);
        if (_appSettings.Input.ManiaKeys != null)
        {
            foreach (var maniaKeys in _appSettings.Input.ManiaKeys.Values)
            {
                if (maniaKeys != null) keys.UnionWith(maniaKeys);
            }
        }

        RegisterKeys(keys, strict);
    }

    private void Input_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettingsInput.UseRawInput))
        {
            _logger.LogInformation("UseRawInput setting changed, recreating keyboard hook...");
            UnregisterAll();
            _keyboardHook?.Dispose();
            RecreateKeyboardHook();
            RegisterAllKeys();
        }
    }

    private void RecreateKeyboardHook()
    {
        var useRawInput = _appSettings.Input.UseRawInput;
        _logger.LogInformation("Initializing keyboard hook. Mode: {Mode}", useRawInput ? "RawInput" : "Global Hook");

        _keyboardHook = CreateKeyboardHook(useRawInput);
    }

    protected virtual IKeyboardHook CreateKeyboardHook(bool useRawInput) =>
        useRawInput
            ? KeyboardHookFactory.CreateRawInput()
            : KeyboardHookFactory.CreateGlobal();

    private void RegisterKey(HookKeys key)
    {
        KeyboardCallback callback = (_, hookKey, action) =>
        {
            if (action != KeyAction.KeyDown) return;
            long keyDown = Stopwatch.GetTimestamp();
            _logger.LogTrace("{HookKeys} {KeyAction}", hookKey, action);

            if (_appSettings.Sync.EnableSync)
            {
                _playbackBuffer.Clear();

                var sequencer = _gameplaySessionManager.CurrentHitsoundSequencer;
                int keyIndex = -1;
                int keyTotal = 0;

                var beatmap = _gameplaySessionManager.OsuFile;
                if (sequencer is ManiaHitsoundSequencer)
                {
                    if (beatmap?.Difficulty is { } difficulty)
                    {
                        int keyCount = (int)difficulty.CircleSize;
                        if (_appSettings.Input.ManiaKeys.TryGetValue(keyCount, out var maniaKeys))
                        {
                            keyIndex = maniaKeys.IndexOf(hookKey);
                            keyTotal = maniaKeys.Count;
                        }
                    }
                }
                else
                {
                    var mode = beatmap?.General?.Mode ?? GameMode.Circle;
                    List<HookKeys>? activeKeys = mode switch
                    {
                        GameMode.Taiko => _appSettings.Input.TaikoKeys,
                        GameMode.Catch => _appSettings.Input.CatchKeys,
                        _ => _appSettings.Input.OsuKeys
                    };

                    keyIndex = activeKeys?.IndexOf(hookKey) ?? -1;
                    keyTotal = activeKeys?.Count ?? 0;
                }

                if (keyIndex != -1)
                {
                    // IsAudioPaused reflects interpolation freeze protection as well as an actual pause.
                    // Stable memory timing can enter that state briefly during normal gameplay, so it must
                    // not be used to discard a physical key press.
                    sequencer.ProcessInteraction(_playbackBuffer, keyIndex, keyTotal);
                    foreach (var playbackInfo in _playbackBuffer)
                    {
                        _sfxPlaybackService.DispatchPlayback(playbackInfo, keyDown: keyDown);
                    }
                }
            }
            else
            {
                if (_playbackEngine.CurrentDevice is null)
                {
                    _logger.LogWarning("Engine not ready.");
                    return;
                }

                var cachedAudio = ResolveKeyOnlyAudio();
                _sfxPlaybackService.PlayEffectsAudio(cachedAudio, 1, 0, keyDown);
            }
        };

        foreach (var modifier in s_modifiers)
        {
            _registerList.Add(modifier == HookModifierKeys.None
                ? _keyboardHook.RegisterKey(key, callback)
                : _keyboardHook.RegisterHotkey(modifier, key, callback));
        }
    }

    private CachedAudio ResolveKeyOnlyAudio()
    {
        var waveFormat = _playbackEngine.EngineWaveFormat;
        const string sampleName = "soft-hitnormal";

        var source = _appSettings.Sync.KeyOnlySkinSource;
        var selectedSkin = source switch
        {
            KeyOnlySkinSource.Stable => _sharedViewModel.SelectedStableSkin,
            KeyOnlySkinSource.Lazer => _sharedViewModel.SelectedLazerSkin,
            _ => SkinDescription.Internal
        };
        var selectedSkinName = source == KeyOnlySkinSource.Stable
            ? _appSettings.Sync.Stable.SelectedSkinName
            : _appSettings.Sync.Lazer.SelectedSkinId;
        var stableFolder = _skinManager.EffectiveStableDirectory;
        var skinFolder = selectedSkin?.Folder ?? "";
        var skinFolderName = selectedSkin?.FolderName;

        if (_cachedKeyOnlyAudio != null &&
            _cachedKeyOnlySource == source &&
            _cachedKeyOnlySampleRate == waveFormat.SampleRate &&
            _cachedKeyOnlyChannels == waveFormat.Channels &&
            string.Equals(_cachedKeyOnlySkinFolder, skinFolder, StringComparison.Ordinal) &&
            string.Equals(_cachedKeyOnlySkinFolderName, skinFolderName, StringComparison.Ordinal) &&
            string.Equals(_cachedKeyOnlyStableSkinName, selectedSkinName, StringComparison.Ordinal) &&
            string.Equals(_cachedKeyOnlyOsuFolder, stableFolder, StringComparison.Ordinal))
        {
            return _cachedKeyOnlyAudio;
        }

        string? cacheKey = null;
        CachedAudio? cachedAudio = null;

        if (source != KeyOnlySkinSource.Internal &&
            selectedSkin != null &&
            !string.Equals(selectedSkin.FolderName, SkinDescription.Internal.FolderName, StringComparison.OrdinalIgnoreCase))
        {
            if (source == KeyOnlySkinSource.Lazer)
            {
                if (skinFolder.StartsWith("{lazer-", StringComparison.OrdinalIgnoreCase) &&
                    !skinFolder.StartsWith("{lazer-skin:", StringComparison.OrdinalIgnoreCase))
                {
                    cachedAudio = TryLoadLazerBuiltinAudio(skinFolder, sampleName, waveFormat, out cacheKey)
                                  ?? TryLoadLazerBuiltinAudio(skinFolder, "normal-hitnormal", waveFormat, out cacheKey);
                }

                if (cachedAudio == null && _skinManager.TryGetSkinCatalog(skinFolder, out var catalog))
                {
                    cachedAudio = TryLoadSkinCatalogAudio(catalog, sampleName, waveFormat, out cacheKey)
                                  ?? TryLoadSkinCatalogAudio(catalog, "normal-hitnormal", waveFormat, out cacheKey);
                }

                cachedAudio ??= TryLoadLazerBuiltinAudio("{lazer-classic}", sampleName, waveFormat, out cacheKey)
                                ?? TryLoadLazerBuiltinAudio("{lazer-classic}", "normal-hitnormal", waveFormat, out cacheKey);
            }
            else if (source == KeyOnlySkinSource.Stable)
            {
                if (string.Equals(selectedSkin.FolderName, SkinDescription.Classic.FolderName, StringComparison.OrdinalIgnoreCase))
                {
                    cachedAudio = TryLoadClassicAudio(waveFormat, out cacheKey);
                }
                else if (!string.IsNullOrWhiteSpace(stableFolder) && !string.IsNullOrWhiteSpace(selectedSkinName))
                {
                    var stableSkinFolder = Path.Combine(stableFolder, "Skins", selectedSkinName);
                    if (Directory.Exists(stableSkinFolder))
                    {
                        cachedAudio = TryLoadSkinAudio(stableSkinFolder, sampleName, waveFormat, out cacheKey)
                                      ?? TryLoadSkinAudio(stableSkinFolder, "normal-hitnormal", waveFormat, out cacheKey);
                    }
                }

                cachedAudio ??= TryLoadClassicAudio(waveFormat, out cacheKey);
            }
        }

        if (cachedAudio == null)
        {
            cacheKey = $"internal://dynamic/{sampleName}";
            cachedAudio = _audioCacheManager.CreateDynamic(cacheKey, waveFormat);
        }

        _cachedKeyOnlyAudio = cachedAudio;
        _cachedKeyOnlySource = source;
        _cachedKeyOnlySkinFolder = skinFolder;
        _cachedKeyOnlySkinFolderName = skinFolderName;
        _cachedKeyOnlyStableSkinName = selectedSkinName;
        _cachedKeyOnlyOsuFolder = stableFolder;
        _cachedKeyOnlySampleRate = waveFormat.SampleRate;
        _cachedKeyOnlyChannels = waveFormat.Channels;
        return cachedAudio;
    }

    private CachedAudio? TryLoadClassicAudio(WaveFormat waveFormat, out string? cacheKey)
    {
        cacheKey = null;
        string resourceName = "soft-hitnormal";

        if (!_skinManager.TryGetStableResource(resourceName, out var data))
        {
            resourceName = "normal-hitnormal";
            if (!_skinManager.TryGetStableResource(resourceName, out data))
            {
                return null;
            }
        }

        cacheKey = $"classic://{resourceName}";
        using var stream = new MemoryStream(data);
        var result = _audioCacheManager.GetOrCreateOrEmptyAsync(cacheKey, stream, waveFormat).GetAwaiter().GetResult();
        return result.CachedAudio;
    }

    private CachedAudio? TryLoadSkinAudio(string skinFolder, string filenameWithoutExt, WaveFormat waveFormat,
        out string? cacheKey)
    {
        cacheKey = null;
        var filename = _osuAudioFileCache.GetFileUntilFind(skinFolder, filenameWithoutExt, out var resourceOwner);
        if (resourceOwner != ResourceOwner.Beatmap)
        {
            return null;
        }

        var path = Path.Combine(skinFolder, filename);
        var result = _audioCacheManager.GetOrCreateOrEmptyFromFileAsync(path, waveFormat).GetAwaiter().GetResult();
        cacheKey = path;
        return result.CachedAudio;
    }

    private CachedAudio? TryLoadSkinCatalogAudio(IBeatmapResourceCatalog catalog, string filenameWithoutExt,
        WaveFormat waveFormat, out string? cacheKey)
    {
        cacheKey = null;
        if (!catalog.TryResolveAudio(filenameWithoutExt, out var resource))
        {
            return null;
        }

        var result = _audioCacheManager.GetOrCreateOrEmptyFromFileAsync(resource.Path, waveFormat).GetAwaiter().GetResult();
        cacheKey = resource.Path;
        return result.CachedAudio;
    }

    private CachedAudio? TryLoadLazerBuiltinAudio(string skinFolder, string filenameWithoutExt,
        WaveFormat waveFormat, out string? cacheKey)
    {
        cacheKey = null;
        if (!_skinManager.TryGetLazerResource(skinFolder, filenameWithoutExt, out var data))
        {
            return null;
        }

        cacheKey = $"lazer://{skinFolder}/{filenameWithoutExt}";
        using var stream = new MemoryStream(data);
        var result = _audioCacheManager.GetOrCreateOrEmptyAsync(cacheKey, stream, waveFormat).GetAwaiter().GetResult();
        return result.CachedAudio;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_isSetup)
        {
            _appSettings.Input.PropertyChanged -= Input_PropertyChanged;
            _skinManager.ResourcesChanged -= InvalidateKeyOnlyAudioCache;
            UnregisterAll();
            _keyboardHook?.Dispose();
            _keyboardHook = null!;
            _isSetup = false;
        }
    }
}

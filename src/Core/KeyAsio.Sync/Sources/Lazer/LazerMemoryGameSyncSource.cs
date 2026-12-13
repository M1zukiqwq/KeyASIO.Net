using KeyAsio.Configuration.Models;
using KeyAsio.Plugins.Contracts.Sync;

namespace KeyAsio.Sync.Sources.Lazer;

/// <summary>
/// Non-invasive osu!lazer sync source powered by <see cref="LazerMemoryScan"/>.
/// Directly replaces the legacy OverlayAPI IPC bridge while adding exact custom DT/HT/NC playback rate support.
/// </summary>
public sealed class LazerMemoryGameSyncSource : IGameSyncSource
{
    private readonly LazerMemoryScan _memoryScan;
    private readonly GameSyncSnapshot _snapshot;
    private readonly Lock _snapshotLock = new();
    private bool _eventsBound;
    private bool _isAvailable;

    public event Action<string?, string?>? LazerEnvironmentChanged;
    public event Action<Guid>? CurrentSkinIdChanged;

    public LazerMemoryGameSyncSource(LazerMemoryScan memoryScan)
    {
        _memoryScan = memoryScan;
        _snapshot = GameSyncSnapshot.NotRunning(ClientType);
        CurrentSnapshot = _snapshot;
    }

    public string Name => "osu!lazer Memory";
    public GameClientType ClientType => GameClientType.Lazer;
    public int Priority => 100;
    public bool IsAvailable => _isAvailable;
    public GameSyncSnapshot CurrentSnapshot { get; private set; }

    public string? LazerExecutableDirectory => _memoryScan.ExecutableDirectory;
    public string? LazerDataDirectory => _memoryScan.DataDirectory;

    public event Action<IGameSyncSource, bool>? AvailabilityChanged;
    public event Action<IGameSyncSource, GameSyncSnapshot>? SnapshotReceived;

    public void ConfigureIntervals(int generalIntervalMs, int timingIntervalMs)
    {
        _memoryScan.ConfigureIntervals(generalIntervalMs, timingIntervalMs);
    }

    public void Start()
    {
        BindEvents();
        _memoryScan.Start();
    }

    public async Task StopAsync()
    {
        await _memoryScan.StopAsync().ConfigureAwait(false);

        bool availabilityChanged;
        lock (_snapshotLock)
        {
            _snapshot.ResetToNotRunning(ClientType);
            CurrentSnapshot = _snapshot;
            availabilityChanged = SetAvailabilityLocked(false);
        }

        if (availabilityChanged)
            AvailabilityChanged?.Invoke(this, false);
    }

    private void BindEvents()
    {
        if (_eventsBound) return;

        _memoryScan.ConnectionChanged += OnConnectionChanged;
        _memoryScan.StateUpdated += OnStateUpdated;
        _memoryScan.EnvironmentChanged += OnEnvironmentChanged;
        _memoryScan.CurrentSkinIdChanged += OnCurrentSkinIdChanged;
        _eventsBound = true;
    }

    private void OnConnectionChanged(bool connected)
    {
        bool availabilityChanged;
        lock (_snapshotLock)
        {
            if (!connected)
            {
                _snapshot.ResetToNotRunning(ClientType);
                CurrentSnapshot = _snapshot;
            }

            availabilityChanged = SetAvailabilityLocked(connected);
        }

        if (availabilityChanged)
            AvailabilityChanged?.Invoke(this, connected);
    }

    private void OnStateUpdated(int processId, LazerLiveState state)
    {
        bool isAvailable;
        lock (_snapshotLock)
        {
            var catalog = state.BeatmapResourceCatalog;
            var hasMappedBeatmap = !string.IsNullOrWhiteSpace(state.BeatmapOsuFilename) &&
                                   catalog?.TryResolve(state.BeatmapOsuFilename, out _) == true;

            var snapshot = _snapshot;
            snapshot.ClientType = ClientType;
            snapshot.ProcessId = processId;
            snapshot.PlayMods = state.LegacyMods;
            snapshot.PlaybackRate = state.EffectivePlaybackRate;
            snapshot.AdjustPitch = state.AdjustPitch;
            snapshot.ExplicitAudioPaused = state.IsExplicitAudioPaused;
            snapshot.IsReplay = state.IsReplay;
            snapshot.Score = state.Score;
            snapshot.Combo = state.Combo;
            snapshot.Beatmap = hasMappedBeatmap
                ? new BeatmapIdentifier("{lazer}", state.BeatmapOsuFilename!)
                : default;
            snapshot.BeatmapResourceCatalog = catalog;
            snapshot.PlayTime = (int)Math.Round(state.PlayTimeMs);
            snapshot.BeatmapOffset = state.BeatmapOffset;
            snapshot.Status = state.Status;

            isAvailable = _isAvailable;
        }

        if (isAvailable)
            SnapshotReceived?.Invoke(this, _snapshot);
    }

    private void OnEnvironmentChanged(string? exeDir, string? dataDir)
    {
        LazerEnvironmentChanged?.Invoke(exeDir, dataDir);
    }

    private void OnCurrentSkinIdChanged(Guid skinId)
    {
        CurrentSkinIdChanged?.Invoke(skinId);
    }

    private bool SetAvailabilityLocked(bool available)
    {
        if (_isAvailable == available) return false;
        _isAvailable = available;
        return true;
    }
}

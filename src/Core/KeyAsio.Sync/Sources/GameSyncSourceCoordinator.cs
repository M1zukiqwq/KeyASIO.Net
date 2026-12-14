using KeyAsio.Configuration.Models;
using KeyAsio.Plugins.Contracts.Sync;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Sources;

public sealed class GameSyncSourceCoordinator
{
    private readonly SyncSessionContext _syncSessionContext;
    private readonly IGameSyncSource[] _sources;
    private readonly ILogger<GameSyncSourceCoordinator> _logger;
    private readonly HashSet<GameClientType> _disabledClients = [];
    private IGameSyncSource? _activeSource;
    private bool _started;
    private GameSyncSnapshot? _disconnectedSnapshot;
    private GameClientType _lastClientType = GameClientType.Stable;
    private GameClientType _preferredClient = GameClientType.Lazer;

    public event Action<GameClientType>? ClientTypeChanged;

    public GameClientType PreferredClient
    {
        get => _preferredClient;
        set
        {
            if (_preferredClient == value) return;
            _preferredClient = value;
            if (_started)
            {
                SelectActiveSource(applyCurrentSnapshot: true);
            }
        }
    }

    public GameClientType? ActiveClientType =>
        _activeSource != null && IsSnapshotConnected(_activeSource.CurrentSnapshot)
            ? _activeSource.ClientType
            : null;

    public bool IsClientEnabled(GameClientType clientType) => !_disabledClients.Contains(clientType);

    public GameSyncSourceCoordinator(
        SyncSessionContext syncSessionContext,
        IEnumerable<IGameSyncSource> sources,
        ILogger<GameSyncSourceCoordinator> logger)
    {
        _syncSessionContext = syncSessionContext;
        _sources = sources.OrderByDescending(source => source.Priority).ToArray();
        _logger = logger;

        foreach (var source in _sources)
        {
            source.AvailabilityChanged += OnSourceAvailabilityChanged;
            source.SnapshotReceived += OnSourceSnapshotReceived;
        }
    }

    public void SetClientEnabledState(GameClientType clientType, bool enabled)
    {
        if (enabled) _disabledClients.Remove(clientType);
        else _disabledClients.Add(clientType);
    }

    public async Task SetClientEnabledAsync(GameClientType clientType, bool enabled)
    {
        var wasEnabled = IsClientEnabled(clientType);
        SetClientEnabledState(clientType, enabled);

        if (!_started || wasEnabled == enabled)
        {
            return;
        }

        foreach (var source in _sources)
        {
            if (source.ClientType != clientType) continue;
            if (enabled)
            {
                source.Start();
            }
            else
            {
                await source.StopAsync();
            }
        }

        SelectActiveSource(applyCurrentSnapshot: true);
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        foreach (var source in _sources)
        {
            if (IsClientEnabled(source.ClientType))
            {
                source.Start();
            }
        }

        SelectActiveSource(applyCurrentSnapshot: true);
    }

    public async Task StopAsync()
    {
        if (!_started) return;
        _started = false;

        foreach (var source in _sources)
        {
            await source.StopAsync();
        }

        _activeSource = null;
        ApplyDisconnectedSnapshot(GameClientType.Stable);
    }

    private void OnSourceAvailabilityChanged(IGameSyncSource source, bool isAvailable)
    {
        if (!_started) return;

        if (!isAvailable && ReferenceEquals(_activeSource, source))
        {
            _logger.LogInformation("Game sync source unavailable: {Source}", source.Name);
        }
        else if (isAvailable)
        {
            _logger.LogInformation("Game sync source available: {Source}", source.Name);
        }

        SelectActiveSource(applyCurrentSnapshot: true);
    }

    private void OnSourceSnapshotReceived(IGameSyncSource source, GameSyncSnapshot snapshot)
    {
        if (!_started) return;
        if (!IsClientEnabled(source.ClientType)) return;

        SelectActiveSource(applyCurrentSnapshot: false, triggerSource: source);
        if (!ReferenceEquals(_activeSource, source))
        {
            return;
        }

        ApplySnapshot(snapshot);
    }

    private void SelectActiveSource(bool applyCurrentSnapshot, IGameSyncSource? triggerSource = null)
    {
        IGameSyncSource? nextSource = null;
        var sources = _sources;
        for (int i = 0; i < sources.Length; i++)
        {
            var candidate = sources[i];
            if (!IsClientEnabled(candidate.ClientType) || !candidate.IsAvailable)
            {
                continue;
            }

            if (nextSource == null || IsBetterCandidate(candidate, nextSource))
            {
                nextSource = candidate;
            }
        }

        if (ReferenceEquals(_activeSource, nextSource))
        {
            return;
        }

        var oldSource = _activeSource;
        _activeSource = nextSource;

        _logger.LogInformation("Game sync source switched: {OldSource} -> {NewSource}",
            oldSource?.Name ?? "none", nextSource?.Name ?? "none");

        if (nextSource != null)
        {
            if (applyCurrentSnapshot || !ReferenceEquals(nextSource, triggerSource))
            {
                ApplySnapshot(nextSource.CurrentSnapshot);
            }
        }
        else
        {
            ApplyDisconnectedSnapshot(oldSource?.ClientType ?? GameClientType.Stable);
        }
    }

    private bool IsBetterCandidate(IGameSyncSource candidate, IGameSyncSource current)
    {
        var candidateConnected = IsSnapshotConnected(candidate.CurrentSnapshot);
        var currentConnected = IsSnapshotConnected(current.CurrentSnapshot);
        if (candidateConnected != currentConnected)
        {
            return candidateConnected;
        }

        var candidatePreferred = candidate.ClientType == _preferredClient;
        var currentPreferred = current.ClientType == _preferredClient;
        if (candidatePreferred != currentPreferred)
        {
            return candidatePreferred;
        }

        return candidate.Priority > current.Priority;
    }

    private static bool IsSnapshotConnected(GameSyncSnapshot? snapshot) =>
        snapshot is { Status: not (OsuMemoryStatus.NotRunning or OsuMemoryStatus.Unknown) };

    private void ApplySnapshot(GameSyncSnapshot snapshot)
    {
        try
        {
            _syncSessionContext.ClientType = snapshot.ClientType;
            if (snapshot.ClientType != _lastClientType)
            {
                _lastClientType = snapshot.ClientType;
                ClientTypeChanged?.Invoke(snapshot.ClientType);
            }

            _syncSessionContext.ProcessId = snapshot.ProcessId;
            _syncSessionContext.Username = snapshot.Username;
            _syncSessionContext.PlayMods = snapshot.PlayMods;
            _syncSessionContext.SetPlaybackRate(snapshot.PlaybackRate, snapshot.AdjustPitch);
            _syncSessionContext.IsReplay = snapshot.IsReplay;
            _syncSessionContext.Score = snapshot.Score;
            _syncSessionContext.Statistics = snapshot.Statistics;
            _syncSessionContext.HitErrors = snapshot.HitErrors;
            _syncSessionContext.BeatmapResourceCatalog = snapshot.BeatmapResourceCatalog;
            _syncSessionContext.Beatmap = snapshot.Beatmap;
            _syncSessionContext.BeatmapOffset = snapshot.BeatmapOffset;
            _syncSessionContext.BaseMemoryTime = snapshot.PlayTime;
            _syncSessionContext.OsuStatus = snapshot.Status;
            _syncSessionContext.ExplicitAudioPaused = snapshot.ExplicitAudioPaused;
            _syncSessionContext.Combo = snapshot.Combo;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply game sync snapshot from {ClientType}.", snapshot.ClientType);
        }
    }

    private void ApplyDisconnectedSnapshot(GameClientType disconnectedClientType)
    {
        var fallbackClientType = disconnectedClientType == GameClientType.Lazer
            ? GameClientType.Stable
            : disconnectedClientType;

        // Reuse a single disconnected snapshot to avoid allocating on the
        // low-frequency disconnect path. ApplySnapshot only reads the fields
        // synchronously, so mutating a shared instance is safe.
        _disconnectedSnapshot ??= GameSyncSnapshot.NotRunning(fallbackClientType);
        _disconnectedSnapshot.ResetToNotRunning(fallbackClientType);
        ApplySnapshot(_disconnectedSnapshot);
    }
}

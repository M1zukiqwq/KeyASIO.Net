using KeyAsio.Core.Memory;
using KeyAsio.Core.OsuAudio.Hitsounds;
using KeyAsio.Core.OsuAudio.Utils;
using KeyAsio.Plugins.Contracts.Sync;

namespace KeyAsio.Sync.Sources.Lazer;

internal sealed class LazerLiveState
{
    public LazerScreenKind ScreenKind { get; set; }
    public OsuMemoryStatus Status => LazerSchema.ToOsuMemoryStatus(ScreenKind);
    public string ScreenTypeName { get; set; } = string.Empty;
    public bool IsReplay { get; set; }

    public double PlayTimeMs { get; set; }
    public bool IsClockRunning { get; set; }
    public bool IsGameplayPaused { get; set; }

    public Mods LegacyMods { get; set; }
    public double ModSpeedChange { get; set; } = 1.0;
    public double LiveClockRate { get; set; } = 1.0;
    public bool AdjustPitch { get; set; }

    public int Combo { get; set; }
    public int Score { get; set; }
    public double BeatmapOffset { get; set; }

    public string? LazerDataDir { get; set; }
    public string? BeatmapHash { get; set; }
    public string? BeatmapOsuFilename { get; set; }
    public IBeatmapResourceCatalog? BeatmapResourceCatalog { get; set; }

    public Guid CurrentSkinId { get; set; }
    public string? CurrentSkinName { get; set; }

    /// <summary>
    /// Computes the authoritative effective playback rate.
    /// Eliminates the transient 1.00x first-frame glitch when entering SoloPlayer before GameplayClock starts running.
    /// </summary>
    public double EffectivePlaybackRate
    {
        get
        {
            if (Status != OsuMemoryStatus.Playing)
                return ClampRate(ModSpeedChange);

            // On the very first ~15ms frame entering Player, GameplayClockContainer may still report 1.00x while !IsClockRunning.
            if (!IsClockRunning &&
                Math.Abs(LiveClockRate - 1.0) < 0.001 &&
                Math.Abs(ModSpeedChange - 1.0) > 0.001)
            {
                return ClampRate(ModSpeedChange);
            }

            return ClampRate(LiveClockRate > 0.05 ? LiveClockRate : ModSpeedChange);
        }
    }

    public bool IsExplicitAudioPaused
        => Status == OsuMemoryStatus.Playing && (IsGameplayPaused || !IsClockRunning);

    private static double ClampRate(double rate)
        => double.IsFinite(rate) && rate > 0.05 ? Math.Clamp(rate, 0.25, 4.0) : 1.0;
}

/// <summary>
/// Pure 64-bit ReadProcessMemory hot reader with GC relocation self-healing and on-demand MethodTable resolution.
/// </summary>
internal sealed class LazerMemoryReader : IDisposable
{
    private readonly int _processId;
    private readonly ProcessMemoryReader64 _rpm;
    private readonly LazerSchema _schema;
    private readonly LazerRootAnchor _anchor;
    private readonly List<ulong> _scratchList = new(64);
    private readonly List<BeatmapResource> _scratchResources = new(64);

    private ulong _cachedPlayerAddr;
    private ScreenTypeLayout? _cachedPlayerLayout;
    private ulong _cachedWorkingBeatmapAddr;
    private ulong _lastBeatmapInfoAddr;
    private ulong _lastBeatmapHashStrPtr;
    private string? _lastBeatmapHash;

    public LazerLiveState State { get; } = new();
    public long GcRelocationCount { get; private set; }
    public long LazyTypeResolutionCount { get; private set; }

    public LazerMemoryReader(int processId, LazerSchema schema, LazerRootAnchor anchor)
    {
        _processId = processId;
        _schema = schema;
        _anchor = anchor;
        _rpm = new ProcessMemoryReader64(processId);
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
                // Fall back to default directory.
            }
        }

        return Directory.Exists(appDataOsu) ? appDataOsu : null;
    }

    public bool ReadTimingTick(CancellationToken cancellationToken = default)
    {
        if (!EnsureOsuGameValid(cancellationToken))
            return false;

        // Gameplay fast path: Player -> GameplayClockContainer + ScoreProcessor
        if (_cachedPlayerAddr != 0 && _cachedPlayerLayout != null &&
            _rpm.ReadMethodTable(_cachedPlayerAddr, out var playerMt) &&
            playerMt == _cachedPlayerLayout.MethodTable)
        {
            if (TryGetScoreProcessor(_cachedPlayerAddr, _cachedPlayerLayout, out var spAddr))
            {
                if (_schema.ScoreProcessorComboOffset < 0) EnsureObjectTypeResolved(spAddr);

                if (_schema.ScoreProcessorComboOffset >= 0 &&
                    _rpm.ReadFieldPointer(spAddr, _schema.ScoreProcessorComboOffset, out var comboBindable) &&
                    TryReadBindableValue<int>(comboBindable, out var combo))
                {
                    State.Combo = combo;
                }

                if (_schema.ScoreProcessorTotalScoreOffset >= 0 &&
                    _rpm.ReadFieldPointer(spAddr, _schema.ScoreProcessorTotalScoreOffset, out var scoreBindable) &&
                    TryReadBindableValue<long>(scoreBindable, out var totalScore))
                {
                    State.Score = (int)Math.Clamp(totalScore, 0, int.MaxValue);
                }
            }

            if (_cachedPlayerLayout.GameplayClockContainerOffset >= 0 &&
                _rpm.ReadFieldPointer(_cachedPlayerAddr, _cachedPlayerLayout.GameplayClockContainerOffset, out var gccAddr) &&
                gccAddr >= 0x10000)
            {
                if (_schema.GccGameplayClockOffset < 0) EnsureObjectTypeResolved(gccAddr);

                if (_schema.GccIsPausedOffset >= 0 &&
                    _rpm.ReadFieldPointer(gccAddr, _schema.GccIsPausedOffset, out var pausedBindable) &&
                    TryReadBindableValue<bool>(pausedBindable, out var isPaused))
                {
                    State.IsGameplayPaused = isPaused;
                }

                if (_schema.GccGameplayClockOffset >= 0 &&
                    _rpm.ReadFieldPointer(gccAddr, _schema.GccGameplayClockOffset, out var fbcAddr) &&
                    fbcAddr >= 0x10000)
                {
                    if (_schema.FbcFinalClockSourceOffset < 0) EnsureObjectTypeResolved(fbcAddr);
                    ReadFramedBeatmapClock(fbcAddr);
                }

                double rate = 1.0;
                bool gotRate = false;
                if (_schema.GccAdjustmentsFromModsOffset >= 0 &&
                    _rpm.ReadFieldPointer(gccAddr, _schema.GccAdjustmentsFromModsOffset, out var adjAddr) &&
                    TryReadAudioAdjustmentsRate(adjAddr, out var modTrackRate))
                {
                    rate = modTrackRate;
                    gotRate = true;
                }

                if (_rpm.ReadMethodTable(gccAddr, out var gccMt))
                {
                    EnsureTypeResolved(gccMt);
                    if (_schema.MasterGccMethodTables.Contains(gccMt))
                    {
                        if (!gotRate && _schema.MasterGccTrackOffset >= 0 &&
                            _rpm.ReadFieldPointer(gccAddr, _schema.MasterGccTrackOffset, out var trackAddr) &&
                            TryReadTrackRate(trackAddr, out var trackRate))
                        {
                            rate = trackRate;
                            gotRate = true;
                        }

                        if (_schema.MasterGccUserPlaybackRateOffset >= 0 &&
                            _rpm.ReadFieldPointer(gccAddr, _schema.MasterGccUserPlaybackRateOffset, out var userRateBindable) &&
                            TryReadBindableValue<double>(userRateBindable, out var userRate) &&
                            double.IsFinite(userRate) && userRate > 0.01)
                        {
                            rate *= userRate;
                        }
                    }
                }

                if (gotRate && double.IsFinite(rate) && rate > 0.01)
                {
                    State.LiveClockRate = rate;
                }

                return true;
            }
        }

        // Browsing / SongSelect / Menu path
        State.IsGameplayPaused = false;
        State.Combo = 0;
        State.Score = 0;

        if (_cachedWorkingBeatmapAddr >= 0x10000 &&
            _schema.WorkingBeatmapTrackOffset >= 0 &&
            _rpm.ReadFieldPointer(_cachedWorkingBeatmapAddr, _schema.WorkingBeatmapTrackOffset, out var wbTrackAddr) &&
            wbTrackAddr >= 0x10000)
        {
            if (TryReadClockTimeAndRunning(wbTrackAddr, out var timeMs, out var running))
            {
                State.PlayTimeMs = timeMs;
                State.IsClockRunning = running;
            }

            if (TryReadTrackRate(wbTrackAddr, out var trRate) && double.IsFinite(trRate) && trRate > 0.01)
            {
                State.LiveClockRate = trRate;
            }
        }

        return true;
    }

    public bool ReadGeneralTick(CancellationToken cancellationToken = default)
    {
        if (!EnsureOsuGameValid(cancellationToken))
            return false;

        var gameAddr = _anchor.OsuGameAddress;

        if (string.IsNullOrEmpty(State.LazerDataDir))
        {
            State.LazerDataDir = TryResolveStorageBasePath(gameAddr)
                                 ?? ResolveDefaultLazerDataDirectory();
        }

        UpdateScreenAndPlayer(gameAddr);
        UpdateModsAndSpeed(gameAddr);
        UpdateWorkingBeatmap(gameAddr);
        UpdateCurrentSkin(gameAddr);

        return true;
    }

    private void ReadFramedBeatmapClock(ulong fbcAddr)
    {
        if (_schema.FbcFinalClockSourceOffset >= 0 &&
            _rpm.ReadFieldPointer(fbcAddr, _schema.FbcFinalClockSourceOffset, out var finalClockAddr) &&
            finalClockAddr >= 0x10000 &&
            TryReadClockTimeAndRunning(finalClockAddr, out var timeMs, out var running))
        {
            State.PlayTimeMs = timeMs;
            State.IsClockRunning = running;
        }

        if (_schema.FbcDecoupledTrackOffset >= 0 &&
            _rpm.ReadFieldPointer(fbcAddr, _schema.FbcDecoupledTrackOffset, out var decoupledAddr) &&
            decoupledAddr >= 0x10000 &&
            TryReadClockTimeAndRunning(decoupledAddr, out var decTimeMs, out var decRunning))
        {
            State.IsClockRunning = decRunning;
            if (!double.IsFinite(State.PlayTimeMs))
                State.PlayTimeMs = decTimeMs;
        }

        if (_schema.FbcUserBeatmapOffsetClockOffset >= 0 &&
            _rpm.ReadFieldPointer(fbcAddr, _schema.FbcUserBeatmapOffsetClockOffset, out var offsetClockAddr) &&
            offsetClockAddr >= 0x10000 &&
            _rpm.ReadMethodTable(offsetClockAddr, out var offsetClockMt))
        {
            var layout = GetOrResolveClockLayout(offsetClockMt);
            if (layout != null && layout.OffsetFieldOffset >= 0 &&
                _rpm.ReadField<double>(offsetClockAddr, layout.OffsetFieldOffset, out var offset) &&
                double.IsFinite(offset))
            {
                State.BeatmapOffset = offset;
            }
        }
    }

    private void UpdateScreenAndPlayer(ulong gameAddr)
    {
        if (_schema.ScreenStackOffset < 0 || _schema.ScreenStackStackOffset < 0)
            return;

        if (!_rpm.ReadFieldPointer(gameAddr, _schema.ScreenStackOffset, out var screenStackAddr) || screenStackAddr < 0x10000)
            return;

        if (!TryReadScreenStackTop(screenStackAddr, out var currentScreenAddr) || currentScreenAddr < 0x10000)
        {
            ClearPlayerState(LazerScreenKind.Unknown, string.Empty);
            return;
        }

        ScreenTypeLayout? layout = null;
        for (int depth = 0; depth < 4; depth++)
        {
            if (!_rpm.ReadMethodTable(currentScreenAddr, out var screenMt))
                break;

            layout = GetOrResolveScreenLayout(screenMt);
            if (layout == null || layout.SubScreenStackOffset < 0)
                break;

            if (!_rpm.ReadFieldPointer(currentScreenAddr, layout.SubScreenStackOffset, out var subStackAddr) ||
                subStackAddr < 0x10000 ||
                !TryReadScreenStackTop(subStackAddr, out var nestedScreenAddr) ||
                nestedScreenAddr < 0x10000 ||
                nestedScreenAddr == currentScreenAddr)
            {
                break;
            }

            currentScreenAddr = nestedScreenAddr;
        }

        if (layout == null)
        {
            ClearPlayerState(LazerScreenKind.Unknown, string.Empty);
            return;
        }

        State.ScreenKind = layout.Kind;
        State.ScreenTypeName = layout.TypeName;

        if (layout.IsPlayer)
        {
            _cachedPlayerAddr = currentScreenAddr;
            _cachedPlayerLayout = layout;
            State.IsReplay = layout.Kind == LazerScreenKind.ReplayPlaying;
        }
        else
        {
            // Clear stale gameplay state in the exact same tick we leave Player to avoid 1-frame stale flashes.
            _cachedPlayerAddr = 0;
            _cachedPlayerLayout = null;
            State.IsReplay = false;
            State.IsGameplayPaused = false;
            State.Combo = 0;
            State.Score = 0;
        }
    }

    private void ClearPlayerState(LazerScreenKind kind, string typeName)
    {
        State.ScreenKind = kind;
        State.ScreenTypeName = typeName;
        _cachedPlayerAddr = 0;
        _cachedPlayerLayout = null;
        State.IsReplay = false;
        State.IsGameplayPaused = false;
        State.Combo = 0;
        State.Score = 0;
    }

    private bool TryReadScreenStackTop(ulong screenStackAddr, out ulong topScreenAddr)
    {
        topScreenAddr = 0;
        if (!_rpm.ReadFieldPointer(screenStackAddr, _schema.ScreenStackStackOffset, out var stackAddr) || stackAddr < 0x10000)
            return false;

        if (!_rpm.ReadMethodTable(stackAddr, out var stackMt))
            return false;

        var colLayout = GetOrResolveCollectionLayout(stackMt);
        if (colLayout == null || colLayout.ItemsArrayOffset < 0 || colLayout.SizeOffset < 0)
            return false;

        return _rpm.ReadStackTop(stackAddr, colLayout.ItemsArrayOffset, colLayout.SizeOffset, out topScreenAddr);
    }

    private void UpdateModsAndSpeed(ulong gameAddr)
    {
        ulong modsCollectionAddr = 0;

        if (_cachedPlayerAddr != 0 && _cachedPlayerLayout is { GameplayStateOffset: >= 0 } &&
            _rpm.ReadFieldPointer(_cachedPlayerAddr, _cachedPlayerLayout.GameplayStateOffset, out var gsAddr) &&
            gsAddr >= 0x10000)
        {
            if (_schema.GameplayStateModsOffset < 0) EnsureObjectTypeResolved(gsAddr);
            if (_schema.GameplayStateModsOffset >= 0)
                _rpm.ReadFieldPointer(gsAddr, _schema.GameplayStateModsOffset, out modsCollectionAddr);
        }

        if (modsCollectionAddr < 0x10000 && _schema.SelectedModsBindableOffset >= 0 &&
            _rpm.ReadFieldPointer(gameAddr, _schema.SelectedModsBindableOffset, out var selectedModsBindable) &&
            selectedModsBindable >= 0x10000)
        {
            TryReadBindablePointer(selectedModsBindable, out modsCollectionAddr);
        }

        if (modsCollectionAddr < 0x10000 || !TryReadCollectionElements(modsCollectionAddr, _scratchList))
        {
            State.LegacyMods = Mods.None;
            State.ModSpeedChange = 1.0;
            State.AdjustPitch = false;
            return;
        }

        Mods legacy = Mods.None;
        double speedChange = 1.0;
        bool adjustPitch = false;
        bool hasAutoplay = false;

        foreach (var modAddr in _scratchList)
        {
            if (modAddr < 0x10000 || !_rpm.ReadMethodTable(modAddr, out var modMt))
                continue;

            var modLayout = GetOrResolveModLayout(modMt);
            if (modLayout == null)
                continue;

            legacy |= modLayout.LegacyFlag;
            if (modLayout.IsAutoplay) hasAutoplay = true;

            if (modLayout.SpeedChangeBindableOffset >= 0 &&
                _rpm.ReadFieldPointer(modAddr, modLayout.SpeedChangeBindableOffset, out var speedBindable) &&
                TryReadBindableValue<double>(speedBindable, out var modSpeed) &&
                double.IsFinite(modSpeed) && modSpeed > 0.01)
            {
                speedChange *= modSpeed;
            }

            if (modLayout.IsNightcoreOrDaycore)
            {
                adjustPitch = true;
            }
            else if (modLayout.AdjustPitchBindableOffset >= 0 &&
                     _rpm.ReadFieldPointer(modAddr, modLayout.AdjustPitchBindableOffset, out var pitchBindable) &&
                     TryReadBindableValue<bool>(pitchBindable, out var pitchVal) &&
                     pitchVal)
            {
                adjustPitch = true;
            }
        }

        State.LegacyMods = legacy;
        State.ModSpeedChange = speedChange;
        State.AdjustPitch = adjustPitch;
        if (hasAutoplay) State.IsReplay = true;
    }

    private void UpdateWorkingBeatmap(ulong gameAddr)
    {
        if (_schema.BeatmapBindableOffset < 0) return;

        if (!_rpm.ReadFieldPointer(gameAddr, _schema.BeatmapBindableOffset, out var bmBindable) || bmBindable < 0x10000)
            return;

        if (!TryReadBindablePointer(bmBindable, out var wbAddr) || wbAddr < 0x10000)
            return;

        _cachedWorkingBeatmapAddr = wbAddr;
        if (_schema.WorkingBeatmapInfoOffset < 0) EnsureObjectTypeResolved(wbAddr);

        if (_schema.WorkingBeatmapInfoOffset < 0 ||
            !_rpm.ReadFieldPointer(wbAddr, _schema.WorkingBeatmapInfoOffset, out var bmInfoAddr) ||
            bmInfoAddr < 0x10000)
        {
            return;
        }

        if (_schema.BeatmapInfoHashOffset < 0) EnsureObjectTypeResolved(bmInfoAddr);

        if (_schema.BeatmapInfoHashOffset < 0 ||
            !_rpm.ReadFieldPointer(bmInfoAddr, _schema.BeatmapInfoHashOffset, out var hashStrPtr) ||
            hashStrPtr < 0x10000)
        {
            return;
        }

        if (bmInfoAddr == _lastBeatmapInfoAddr &&
            hashStrPtr == _lastBeatmapHashStrPtr &&
            !string.IsNullOrEmpty(_lastBeatmapHash))
        {
            return;
        }

        if (!_rpm.ReadManagedString(hashStrPtr, out var bmHash) || string.IsNullOrEmpty(bmHash))
            return;

        _lastBeatmapInfoAddr = bmInfoAddr;
        _lastBeatmapHashStrPtr = hashStrPtr;

        if (bmHash == _lastBeatmapHash)
            return;

        _lastBeatmapHash = bmHash;
        State.BeatmapHash = bmHash;

        if (_cachedPlayerAddr == 0 &&
            _schema.BeatmapInfoUserSettingsOffset >= 0 && _schema.BeatmapUserSettingsOffsetField >= 0 &&
            _rpm.ReadFieldPointer(bmInfoAddr, _schema.BeatmapInfoUserSettingsOffset, out var settingsAddr) &&
            settingsAddr >= 0x10000 &&
            _rpm.ReadField<double>(settingsAddr, _schema.BeatmapUserSettingsOffsetField, out var localOffset) &&
            double.IsFinite(localOffset))
        {
            State.BeatmapOffset = localOffset;
        }

        ResolveBeatmapFiles(wbAddr, bmHash);
    }

    private void ResolveBeatmapFiles(ulong wbAddr, string beatmapHash)
    {
        State.BeatmapOsuFilename = null;
        State.BeatmapResourceCatalog = null;

        var dataDir = State.LazerDataDir;
        if (string.IsNullOrEmpty(dataDir) || _schema.WorkingBeatmapSetInfoOffset < 0)
            return;

        if (!_rpm.ReadFieldPointer(wbAddr, _schema.WorkingBeatmapSetInfoOffset, out var setInfoAddr) || setInfoAddr < 0x10000)
            return;

        if (_schema.BeatmapSetInfoFilesOffset < 0) EnsureObjectTypeResolved(setInfoAddr);

        var filesRoot = Path.Combine(dataDir, "files");
        _scratchResources.Clear();

        if (_schema.BeatmapSetInfoFilesOffset >= 0 &&
            _rpm.ReadFieldPointer(setInfoAddr, _schema.BeatmapSetInfoFilesOffset, out var filesListAddr) &&
            filesListAddr >= 0x10000 &&
            TryReadCollectionElements(filesListAddr, _scratchList) &&
            _scratchList.Count > 0)
        {
            if (_schema.RealmNamedFileUsageFilenameOffset < 0) EnsureObjectTypeResolved(_scratchList[0]);

            foreach (var usageAddr in _scratchList)
            {
                if (usageAddr < 0x10000) continue;
                if (_schema.RealmNamedFileUsageFilenameOffset < 0 ||
                    !_rpm.ReadManagedStringField(usageAddr, _schema.RealmNamedFileUsageFilenameOffset, out var filename) ||
                    string.IsNullOrWhiteSpace(filename))
                {
                    continue;
                }

                if (_schema.RealmNamedFileUsageFileOffset < 0 ||
                    !_rpm.ReadFieldPointer(usageAddr, _schema.RealmNamedFileUsageFileOffset, out var fileAddr) ||
                    fileAddr < 0x10000)
                {
                    continue;
                }

                if (_schema.RealmFileHashOffset < 0) EnsureObjectTypeResolved(fileAddr);
                if (_schema.RealmFileHashOffset < 0 ||
                    !_rpm.ReadManagedStringField(fileAddr, _schema.RealmFileHashOffset, out var hash) ||
                    hash.Length < 2)
                {
                    continue;
                }

                var fullPath = Path.Combine(filesRoot, hash[..1], hash[..2], hash);
                bool isCurrentOsu = hash.Equals(beatmapHash, StringComparison.OrdinalIgnoreCase);
                if (isCurrentOsu)
                {
                    State.BeatmapOsuFilename = filename;
                    _scratchResources.Add(new BeatmapResource(filename, fullPath));
                }
                else if (IsBeatmapCatalogResource(filename))
                {
                    _scratchResources.Add(new BeatmapResource(filename, fullPath));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(State.BeatmapOsuFilename) && _scratchResources.Count > 0)
        {
            State.BeatmapResourceCatalog = BeatmapResourceCatalog.FromMappings(
                _scratchResources,
                rootPath: null,
                cacheKey: $"lazer:{beatmapHash}:{State.BeatmapOsuFilename}:{_scratchResources.Count}");
        }
    }

    private void UpdateCurrentSkin(ulong gameAddr)
    {
        if (_schema.SkinManagerOffset < 0) return;
        if (!_rpm.ReadFieldPointer(gameAddr, _schema.SkinManagerOffset, out var smAddr) || smAddr < 0x10000)
            return;

        if (_schema.SkinManagerCurrentSkinInfoOffset >= 0 && _schema.LiveIdOffset >= 0 &&
            _rpm.ReadFieldPointer(smAddr, _schema.SkinManagerCurrentSkinInfoOffset, out var liveBindable) &&
            TryReadBindablePointer(liveBindable, out var liveSkinInfoAddr) &&
            liveSkinInfoAddr >= 0x10000 &&
            _rpm.ReadField<Guid>(liveSkinInfoAddr, _schema.LiveIdOffset, out var skinId))
        {
            State.CurrentSkinId = skinId;
        }
    }

    private string? TryResolveStorageBasePath(ulong gameAddr)
    {
        if (_schema.StorageOffset < 0) return null;
        if (!_rpm.ReadFieldPointer(gameAddr, _schema.StorageOffset, out var storageAddr) || storageAddr < 0x10000)
            return null;

        var subPaths = new List<string>();
        string? rootBasePath = null;

        for (int depth = 0; depth < 6 && storageAddr >= 0x10000; depth++)
        {
            if (!_rpm.ReadMethodTable(storageAddr, out var mt))
                break;

            var layout = GetOrResolveStorageLayout(mt);
            if (layout == null) break;

            if (layout.UnderlyingStorageOffset >= 0 &&
                _rpm.ReadFieldPointer(storageAddr, layout.UnderlyingStorageOffset, out var innerAddr) &&
                innerAddr >= 0x10000)
            {
                if (layout.SubPathOffset >= 0 &&
                    _rpm.ReadManagedStringField(storageAddr, layout.SubPathOffset, out var sp) &&
                    !string.IsNullOrWhiteSpace(sp))
                {
                    subPaths.Add(sp);
                }

                storageAddr = innerAddr;
                continue;
            }

            if (layout.BasePathOffset >= 0 &&
                _rpm.ReadManagedStringField(storageAddr, layout.BasePathOffset, out var bp) &&
                !string.IsNullOrWhiteSpace(bp))
            {
                rootBasePath = bp;
            }

            break;
        }

        if (string.IsNullOrWhiteSpace(rootBasePath)) return null;
        subPaths.Reverse();
        var full = rootBasePath;
        foreach (var sp in subPaths)
            full = Path.Combine(full, sp);

        return Directory.Exists(full) ? full : rootBasePath;
    }

    private bool TryGetScoreProcessor(ulong playerAddr, ScreenTypeLayout playerLayout, out ulong spAddr)
    {
        spAddr = 0;
        if (playerLayout.ScoreProcessorOffset >= 0 &&
            _rpm.ReadFieldPointer(playerAddr, playerLayout.ScoreProcessorOffset, out spAddr) &&
            spAddr >= 0x10000)
        {
            return true;
        }

        if (playerLayout.GameplayStateOffset >= 0 && _schema.GameplayStateScoreProcessorOffset >= 0 &&
            _rpm.ReadFieldPointer(playerAddr, playerLayout.GameplayStateOffset, out var gsAddr) &&
            gsAddr >= 0x10000 &&
            _rpm.ReadFieldPointer(gsAddr, _schema.GameplayStateScoreProcessorOffset, out spAddr) &&
            spAddr >= 0x10000)
        {
            return true;
        }

        return false;
    }

    private bool TryReadClockTimeAndRunning(ulong clockAddr, out double timeMs, out bool isRunning)
    {
        timeMs = 0;
        isRunning = false;
        if (clockAddr < 0x10000 || !_rpm.ReadMethodTable(clockAddr, out var mt))
            return false;

        var layout = GetOrResolveClockLayout(mt);
        if (layout == null || layout.CurrentTimeOffset < 0)
            return false;

        if (!_rpm.ReadField<double>(clockAddr, layout.CurrentTimeOffset, out timeMs) || !double.IsFinite(timeMs))
            return false;

        if (layout.IsRunningOffset >= 0)
            _rpm.ReadField<bool>(clockAddr, layout.IsRunningOffset, out isRunning);

        return true;
    }

    private bool TryReadTrackRate(ulong trackAddr, out double rate)
    {
        rate = 1.0;
        if (trackAddr < 0x10000 || _schema.AdjustableAudioAdjustmentsOffset < 0)
            return false;

        if (!_rpm.ReadFieldPointer(trackAddr, _schema.AdjustableAudioAdjustmentsOffset, out var adjAddr) || adjAddr < 0x10000)
            return false;

        return TryReadAudioAdjustmentsRate(adjAddr, out rate);
    }

    private bool TryReadAudioAdjustmentsRate(ulong adjAddr, out double rate)
    {
        rate = 1.0;
        if (adjAddr < 0x10000) return false;
        if (_schema.AudioAdjFreqAggOffset < 0) EnsureObjectTypeResolved(adjAddr);
        if (_schema.AudioAdjFreqAggOffset < 0 || _schema.AudioAdjTempoAggOffset < 0)
            return false;

        double freq = 1.0;
        double tempo = 1.0;
        bool any = false;

        if (_rpm.ReadFieldPointer(adjAddr, _schema.AudioAdjFreqAggOffset, out var freqAgg) && freqAgg >= 0x10000)
        {
            if (_schema.AggBindableResultOffset < 0) EnsureObjectTypeResolved(freqAgg);
            if (_schema.AggBindableResultOffset >= 0 &&
                _rpm.ReadFieldPointer(freqAgg, _schema.AggBindableResultOffset, out var freqBindable) &&
                TryReadBindableValue<double>(freqBindable, out var fVal) &&
                double.IsFinite(fVal) && fVal > 0.01)
            {
                freq = fVal;
                any = true;
            }
        }

        if (_rpm.ReadFieldPointer(adjAddr, _schema.AudioAdjTempoAggOffset, out var tempoAgg) && tempoAgg >= 0x10000)
        {
            if (_schema.AggBindableResultOffset < 0) EnsureObjectTypeResolved(tempoAgg);
            if (_schema.AggBindableResultOffset >= 0 &&
                _rpm.ReadFieldPointer(tempoAgg, _schema.AggBindableResultOffset, out var tempoBindable) &&
                TryReadBindableValue<double>(tempoBindable, out var tVal) &&
                double.IsFinite(tVal) && tVal > 0.01)
            {
                tempo = tVal;
                any = true;
            }
        }

        rate = freq * tempo;
        return any;
    }

    private bool TryReadBindableValue<T>(ulong bindableAddr, out T value) where T : unmanaged
    {
        value = default;
        if (bindableAddr < 0x10000 || !_rpm.ReadMethodTable(bindableAddr, out var mt))
            return false;

        var layout = GetOrResolveBindableLayout(mt);
        if (layout == null || layout.ValueOffset < 0)
            return false;

        return _rpm.ReadField(bindableAddr, layout.ValueOffset, out value);
    }

    private bool TryReadBindablePointer(ulong bindableAddr, out ulong targetPtr)
    {
        targetPtr = 0;
        if (bindableAddr < 0x10000 || !_rpm.ReadMethodTable(bindableAddr, out var mt))
            return false;

        var layout = GetOrResolveBindableLayout(mt);
        if (layout == null || layout.ValueOffset < 0)
            return false;

        return _rpm.ReadFieldPointer(bindableAddr, layout.ValueOffset, out targetPtr);
    }

    private bool TryReadCollectionElements(ulong colAddr, List<ulong> output)
    {
        output.Clear();
        for (int unwrap = 0; unwrap < 3 && colAddr >= 0x10000; unwrap++)
        {
            if (!_rpm.ReadMethodTable(colAddr, out var mt))
                return false;

            var layout = GetOrResolveCollectionLayout(mt);
            if (layout == null)
                return false;

            if (layout.IsArray)
                return _rpm.ReadReferenceArray(colAddr, output);

            if (layout.WrappedListOffset >= 0)
            {
                if (!_rpm.ReadFieldPointer(colAddr, layout.WrappedListOffset, out colAddr))
                    return false;
                continue;
            }

            if (layout.ItemsArrayOffset >= 0 && layout.SizeOffset >= 0)
            {
                if (!_rpm.ReadField<int>(colAddr, layout.SizeOffset, out var size) || size < 0 || size > 100_000)
                    return false;
                if (size == 0)
                    return true;
                if (!_rpm.ReadFieldPointer(colAddr, layout.ItemsArrayOffset, out var itemsArr) || itemsArr < 0x10000)
                    return false;
                return _rpm.ReadReferenceArray(itemsArr, output, explicitCount: size);
            }

            return false;
        }

        return false;
    }

    private bool EnsureOsuGameValid(CancellationToken cancellationToken)
    {
        if (_anchor.OsuGameAddress >= 0x10000 &&
            _rpm.ReadMethodTable(_anchor.OsuGameAddress, out var mt) &&
            mt == _schema.OsuGameMethodTable)
        {
            return true;
        }

        GcRelocationCount++;

        if (_anchor.OsuGameRootSlotAddress is { } rootSlot &&
            _rpm.ReadPointer(rootSlot, out var newAddr) &&
            newAddr >= 0x10000 &&
            _rpm.ReadMethodTable(newAddr, out var newMt) &&
            newMt == _schema.OsuGameMethodTable)
        {
            _anchor.OsuGameAddress = newAddr;
            return true;
        }

        return LazerBootstrapper.RelocateOsuGame(_processId, _rpm, _schema, _anchor, cancellationToken);
    }

    private void EnsureObjectTypeResolved(ulong objAddr)
    {
        if (objAddr < 0x10000 || !_rpm.ReadMethodTable(objAddr, out var mt)) return;
        EnsureTypeResolved(mt);
    }

    private void EnsureTypeResolved(ulong mt)
    {
        if (_schema.ResolvedMethodTables.Contains(mt)) return;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return;
        if (_schema.MasterGccMethodTables.Contains(mt)) return;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
    }

    private ScreenTypeLayout? GetOrResolveScreenLayout(ulong mt)
    {
        if (_schema.ScreensByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.ScreensByMT.GetValueOrDefault(mt);
    }

    private ModTypeLayout? GetOrResolveModLayout(ulong mt)
    {
        if (_schema.ModsByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.ModsByMT.GetValueOrDefault(mt);
    }

    private ClockTypeLayout? GetOrResolveClockLayout(ulong mt)
    {
        if (_schema.ClocksByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.ClocksByMT.GetValueOrDefault(mt);
    }

    private CollectionTypeLayout? GetOrResolveCollectionLayout(ulong mt)
    {
        if (_schema.CollectionsByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.CollectionsByMT.GetValueOrDefault(mt);
    }

    private BindableTypeLayout? GetOrResolveBindableLayout(ulong mt)
    {
        if (_schema.BindablesByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.BindablesByMT.GetValueOrDefault(mt);
    }

    private StorageTypeLayout? GetOrResolveStorageLayout(ulong mt)
    {
        if (_schema.StoragesByMT.TryGetValue(mt, out var layout)) return layout;
        if (_schema.KnownUninterestingMTs.Contains(mt)) return null;
        LazyTypeResolutionCount++;
        LazerBootstrapper.ResolveMethodTableOnDemand(_processId, _schema, mt);
        return _schema.StoragesByMT.GetValueOrDefault(mt);
    }

    private static bool IsBeatmapCatalogResource(string filename)
    {
        var ext = Path.GetExtension(filename);
        return ext.Equals(".osu", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".osb", StringComparison.OrdinalIgnoreCase) ||
               OsuAudioFileCache.SupportExtensions.Contains(ext);
    }

    public void Dispose() => _rpm.Dispose();
}

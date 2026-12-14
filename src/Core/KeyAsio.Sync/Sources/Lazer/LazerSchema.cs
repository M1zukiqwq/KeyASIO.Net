using KeyAsio.Plugins.Contracts.Sync;

namespace KeyAsio.Sync.Sources.Lazer;

internal enum LazerScreenKind
{
    Unknown = 0,
    MainMenu,
    SongSelect,
    MultiSongSelect,
    BeatmapProcessing,
    Playing,
    ReplayPlaying,
    ResultsScreen,
    Editing,
}

internal sealed class ScreenTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public required LazerScreenKind Kind { get; init; }
    public int SubScreenStackOffset { get; init; } = -1;

    // Populated for Player subclasses
    public bool IsPlayer { get; init; }
    public int GameplayStateOffset { get; init; } = -1;
    public int ScoreProcessorOffset { get; init; } = -1;
    public int GameplayClockContainerOffset { get; init; } = -1;
}

internal sealed class ModTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public required string ShortName { get; init; }
    public Mods LegacyFlag { get; init; }
    public bool IsAutoplay { get; init; }
    public bool IsRateAdjust { get; init; }
    public bool IsNightcoreOrDaycore { get; init; }
    public int SpeedChangeBindableOffset { get; init; } = -1;
    public int AdjustPitchBindableOffset { get; init; } = -1;
}

internal sealed class ClockTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public int CurrentTimeOffset { get; init; } = -1;
    public int IsRunningOffset { get; init; } = -1;
    public int OffsetFieldOffset { get; init; } = -1;
    public int SourceClockOffset { get; init; } = -1;
}

internal sealed class CollectionTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public bool IsArray { get; init; }
    public int ItemsArrayOffset { get; init; } = -1;   // List<T>._items or Stack<T>._array
    public int SizeOffset { get; init; } = -1;         // List<T>._size or Stack<T>._size
    public int WrappedListOffset { get; init; } = -1;  // ReadOnlyCollection<T>.list
}

internal sealed class BindableTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public int ValueOffset { get; init; } = -1;
}

internal sealed class StorageTypeLayout
{
    public required ulong MethodTable { get; init; }
    public required string TypeName { get; init; }
    public int UnderlyingStorageOffset { get; init; } = -1;
    public int SubPathOffset { get; init; } = -1;
    public int BasePathOffset { get; init; } = -1;
}

/// <summary>
/// Dynamically-resolved CoreCLR x64 memory layout for the attached osu!lazer process.
/// Contains zero hardcoded hex offsets — every offset and MethodTable is computed from
/// live CoreCLR metadata during one-time passive bootstrap.
/// </summary>
internal sealed class LazerSchema
{
    // Root OsuGameDesktop / OsuGame
    public ulong OsuGameMethodTable { get; set; }
    public string OsuGameTypeName { get; set; } = string.Empty;
    public int ScreenStackOffset { get; set; } = -1;
    public int BeatmapBindableOffset { get; set; } = -1;
    public int SelectedModsBindableOffset { get; set; } = -1;
    public int StorageOffset { get; set; } = -1;
    public int SkinManagerOffset { get; set; } = -1;
    public int GameBeatmapClockOffset { get; set; } = -1;

    // ScreenStack
    public int ScreenStackStackOffset { get; set; } = -1;

    // GameplayState
    public ulong GameplayStateMT { get; set; }
    public int GameplayStateModsOffset { get; set; } = -1;
    public int GameplayStateScoreProcessorOffset { get; set; } = -1;

    // GameplayClockContainer & MasterGameplayClockContainer
    public int GccIsPausedOffset { get; set; } = -1;
    public int GccGameplayClockOffset { get; set; } = -1;
    public int GccAdjustmentsFromModsOffset { get; set; } = -1;
    public int MasterGccUserPlaybackRateOffset { get; set; } = -1;
    public int MasterGccTrackOffset { get; set; } = -1;
    public HashSet<ulong> MasterGccMethodTables { get; } = [];

    // FramedBeatmapClock
    public int FbcFinalClockSourceOffset { get; set; } = -1;
    public int FbcUserBeatmapOffsetClockOffset { get; set; } = -1;
    public int FbcUserAudioOffsetBindableOffset { get; set; } = -1;
    public int FbcDecoupledTrackOffset { get; set; } = -1;
    public int FbcInterpolatedTrackOffset { get; set; } = -1;

    // ScoreProcessor
    public int ScoreProcessorComboOffset { get; set; } = -1;
    public int ScoreProcessorTotalScoreOffset { get; set; } = -1;

    // WorkingBeatmap
    public int WorkingBeatmapInfoOffset { get; set; } = -1;
    public int WorkingBeatmapSetInfoOffset { get; set; } = -1;
    public int WorkingBeatmapTrackOffset { get; set; } = -1;

    // BeatmapInfo / BeatmapSetInfo / BeatmapUserSettings / RealmNamedFileUsage / RealmFile
    public int BeatmapInfoIdOffset { get; set; } = -1;
    public int BeatmapInfoHashOffset { get; set; } = -1;
    public int BeatmapInfoMd5HashOffset { get; set; } = -1;
    public int BeatmapInfoDifficultyNameOffset { get; set; } = -1;
    public int BeatmapInfoUserSettingsOffset { get; set; } = -1;
    public int BeatmapUserSettingsOffsetField { get; set; } = -1;
    public int BeatmapSetInfoIdOffset { get; set; } = -1;
    public int BeatmapSetInfoFilesOffset { get; set; } = -1;
    public int RealmNamedFileUsageFilenameOffset { get; set; } = -1;
    public int RealmNamedFileUsageFileOffset { get; set; } = -1;
    public int RealmFileHashOffset { get; set; } = -1;

    // TrackBass / AdjustableAudioComponent / AudioAdjustments / AggregateBindable<double>
    public int AdjustableAudioAdjustmentsOffset { get; set; } = -1;
    public int AudioAdjFreqAggOffset { get; set; } = -1;
    public int AudioAdjTempoAggOffset { get; set; } = -1;
    public int AggBindableResultOffset { get; set; } = -1;

    // SkinManager / Skin / Live<SkinInfo> / SkinInfo
    public int SkinManagerCurrentSkinOffset { get; set; } = -1;
    public int SkinManagerCurrentSkinInfoOffset { get; set; } = -1;
    public int SkinSkinInfoOffset { get; set; } = -1;
    public int SkinNameOffset { get; set; } = -1;
    public int LiveIdOffset { get; set; } = -1;
    public int RealmLiveDataOffset { get; set; } = -1;
    public int SkinInfoIdOffset { get; set; } = -1;
    public int SkinInfoNameOffset { get; set; } = -1;
    public int SkinInfoFilesOffset { get; set; } = -1;

    // Per-MT dynamic registries (populated at bootstrap + lazily on first encounter of unseen MTs)
    public Dictionary<ulong, ScreenTypeLayout> ScreensByMT { get; } = [];
    public Dictionary<ulong, ModTypeLayout> ModsByMT { get; } = [];
    public Dictionary<ulong, ClockTypeLayout> ClocksByMT { get; } = [];
    public Dictionary<ulong, CollectionTypeLayout> CollectionsByMT { get; } = [];
    public Dictionary<ulong, BindableTypeLayout> BindablesByMT { get; } = [];
    public Dictionary<ulong, StorageTypeLayout> StoragesByMT { get; } = [];
    public HashSet<ulong> ResolvedMethodTables { get; } = [];
    public HashSet<ulong> KnownUninterestingMTs { get; } = [];

    public static OsuMemoryStatus ToOsuMemoryStatus(LazerScreenKind kind) => kind switch
    {
        LazerScreenKind.MainMenu => OsuMemoryStatus.MainView,
        LazerScreenKind.SongSelect => OsuMemoryStatus.SongSelection,
        LazerScreenKind.MultiSongSelect => OsuMemoryStatus.MultiSongSelection,
        LazerScreenKind.BeatmapProcessing => OsuMemoryStatus.BeatmapProcessing,
        LazerScreenKind.Playing => OsuMemoryStatus.Playing,
        LazerScreenKind.ReplayPlaying => OsuMemoryStatus.Playing,
        LazerScreenKind.ResultsScreen => OsuMemoryStatus.ResultsScreen,
        LazerScreenKind.Editing => OsuMemoryStatus.Editing,
        _ => OsuMemoryStatus.MainView
    };
}

internal sealed class LazerRootAnchor
{
    public ulong OsuGameAddress { get; set; }
    public ulong? OsuGameRootSlotAddress { get; set; }
}

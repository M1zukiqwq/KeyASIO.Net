using System.Diagnostics;
using KeyAsio.Core.Memory;
using KeyAsio.Plugins.Contracts.Sync;

namespace KeyAsio.Sync.Sources.Lazer;

/// <summary>
/// Performs one-time passive CoreCLR metadata bootstrap against a running osu!lazer process,
/// resolving all required field offsets, MethodTables, and the live <c>OsuGameDesktop</c> instance address,
/// then immediately releasing the DAC session so the runtime loop runs on pure 64-bit ReadProcessMemory.
/// </summary>
internal static class LazerBootstrapper
{
    public static (LazerSchema Schema, LazerRootAnchor Anchor, TimeSpan Elapsed) Bootstrap(
        int processId, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        using var session = CoreClrMetadataSession.Attach(processId);
        var schema = new LazerSchema();

        ulong gameMt = 0;
        ulong screenStackBaseMt = 0;

        foreach (var mod in session.Modules)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = Path.GetFileName(mod.FileName);
            if (!fileName.StartsWith("osu.", StringComparison.OrdinalIgnoreCase) &&
                !fileName.Equals("osu!.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var mt in mod.EnumerateTypeDefMethodTables())
            {
                var typeName = session.GetMethodTableName(mt);
                if (string.IsNullOrEmpty(typeName)) continue;

                if (typeName == "osu.Desktop.OsuGameDesktop" || (gameMt == 0 && typeName == "osu.Game.OsuGame"))
                    gameMt = mt;

                if (typeName == "osu.Game.Screens.OsuScreenStack")
                    screenStackBaseMt = mt;

                ClassifyAndRegisterType(session, mt, typeName, schema);
            }
        }

        if (gameMt == 0)
            throw new InvalidOperationException("Could not find osu.Desktop.OsuGameDesktop MethodTable.");

        schema.OsuGameMethodTable = gameMt;
        schema.OsuGameTypeName = session.GetMethodTableName(gameMt) ?? "OsuGameDesktop";
        schema.ScreenStackOffset = session.ResolveFieldOffset(gameMt, "<ScreenStack>k__BackingField", "ScreenStack");
        schema.BeatmapBindableOffset = session.ResolveFieldOffset(gameMt, "<Beatmap>k__BackingField", "Beatmap");
        schema.SelectedModsBindableOffset = session.ResolveFieldOffset(gameMt, "SelectedMods", "<SelectedMods>k__BackingField");
        schema.StorageOffset = session.ResolveFieldOffset(gameMt, "<Storage>k__BackingField", "Storage");
        schema.SkinManagerOffset = session.ResolveFieldOffset(gameMt, "<SkinManager>k__BackingField", "SkinManager");
        schema.GameBeatmapClockOffset = session.ResolveFieldOffset(gameMt, "beatmapClock");

        using var rpm = new ProcessMemoryReader64(processId);
        ulong gameAddr = FindLiveOsuGameInstance(rpm, session, schema, gameMt, screenStackBaseMt, cancellationToken);
        if (gameAddr == 0)
            throw new InvalidOperationException("Located OsuGameDesktop MethodTable, but could not validate a live instance on heap.");

        RegisterInitialLiveConcreteTypes(rpm, session, schema, gameAddr);

        var anchor = new LazerRootAnchor
        {
            OsuGameAddress = gameAddr
        };

        sw.Stop();
        return (schema, anchor, sw.Elapsed);
    }

    public static bool ResolveMethodTableOnDemand(int processId, LazerSchema schema, ulong methodTable)
    {
        if (methodTable < 0x10000) return false;
        if (schema.KnownUninterestingMTs.Contains(methodTable)) return false;

        try
        {
            using var session = CoreClrMetadataSession.Attach(processId);
            return ResolveMethodTableInSession(session, schema, methodTable, depth: 2);
        }
        catch
        {
            return false;
        }
    }

    public static bool RelocateOsuGame(
        int processId, ProcessMemoryReader64 rpm, LazerSchema schema, LazerRootAnchor anchor,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var session = CoreClrMetadataSession.Attach(processId);
            ulong found = FindLiveOsuGameInstance(rpm, session, schema, schema.OsuGameMethodTable, 0, cancellationToken);
            if (found == 0) return false;
            anchor.OsuGameAddress = found;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ResolveMethodTableInSession(CoreClrMetadataSession session, LazerSchema schema, ulong mt, int depth)
    {
        if (mt < 0x10000 || schema.KnownUninterestingMTs.Contains(mt)) return false;

        var typeName = session.GetMethodTableName(mt);
        if (string.IsNullOrEmpty(typeName))
        {
            schema.KnownUninterestingMTs.Add(mt);
            return false;
        }

        bool registered = ClassifyAndRegisterType(session, mt, typeName, schema);
        if (registered && depth > 0)
        {
            foreach (var field in session.GetAllInstanceFields(mt))
            {
                if (field.TypeMethodTable < 0x10000 || field.TypeMethodTable == mt) continue;
                if (IsAlreadyRegistered(schema, field.TypeMethodTable)) continue;

                var ftName = session.GetMethodTableName(field.TypeMethodTable);
                if (string.IsNullOrEmpty(ftName)) continue;
                if (!ftName.StartsWith("osu.", StringComparison.Ordinal) &&
                    !ftName.StartsWith("System.Collections.", StringComparison.Ordinal))
                {
                    continue;
                }

                ResolveMethodTableInSession(session, schema, field.TypeMethodTable, depth - 1);
            }
        }
        else if (!registered)
        {
            schema.KnownUninterestingMTs.Add(mt);
        }

        return registered;
    }

    private static bool IsAlreadyRegistered(LazerSchema s, ulong mt)
        => s.ScreensByMT.ContainsKey(mt) || s.ModsByMT.ContainsKey(mt) || s.ClocksByMT.ContainsKey(mt) ||
           s.CollectionsByMT.ContainsKey(mt) || s.BindablesByMT.ContainsKey(mt) || s.StoragesByMT.ContainsKey(mt) ||
           s.KnownUninterestingMTs.Contains(mt);

    private static void RegisterInitialLiveConcreteTypes(
        ProcessMemoryReader64 rpm, CoreClrMetadataSession session, LazerSchema schema, ulong gameAddr)
    {
        void ResolveObject(ulong objAddr, int depth = 1)
        {
            if (objAddr < 0x10000 || !rpm.ReadMethodTable(objAddr, out var mt)) return;
            ResolveMethodTableInSession(session, schema, mt, depth);
        }

        if (schema.ScreenStackOffset >= 0 && rpm.ReadFieldPointer(gameAddr, schema.ScreenStackOffset, out var ssAddr))
        {
            ResolveObject(ssAddr);
            if (schema.ScreenStackStackOffset >= 0 && rpm.ReadFieldPointer(ssAddr, schema.ScreenStackStackOffset, out var stackAddr))
                ResolveObject(stackAddr);
        }

        if (schema.BeatmapBindableOffset >= 0 && rpm.ReadFieldPointer(gameAddr, schema.BeatmapBindableOffset, out var bmBind))
        {
            ResolveObject(bmBind);
            if (rpm.ReadMethodTable(bmBind, out var bmBindMt) &&
                schema.BindablesByMT.TryGetValue(bmBindMt, out var bmLayout) &&
                rpm.ReadFieldPointer(bmBind, bmLayout.ValueOffset, out var wbAddr))
            {
                ResolveObject(wbAddr, depth: 2);
                if (schema.WorkingBeatmapTrackOffset >= 0 && rpm.ReadFieldPointer(wbAddr, schema.WorkingBeatmapTrackOffset, out var trkAddr))
                {
                    ResolveObject(trkAddr, depth: 2);
                    if (schema.AdjustableAudioAdjustmentsOffset >= 0 &&
                        rpm.ReadFieldPointer(trkAddr, schema.AdjustableAudioAdjustmentsOffset, out var adjAddr))
                    {
                        ResolveObject(adjAddr, depth: 2);
                        if (schema.AudioAdjFreqAggOffset >= 0 && rpm.ReadFieldPointer(adjAddr, schema.AudioAdjFreqAggOffset, out var fAgg))
                        {
                            ResolveObject(fAgg);
                            if (schema.AggBindableResultOffset >= 0 && rpm.ReadFieldPointer(fAgg, schema.AggBindableResultOffset, out var fRes))
                                ResolveObject(fRes);
                        }
                    }
                }

                if (schema.WorkingBeatmapSetInfoOffset >= 0 && rpm.ReadFieldPointer(wbAddr, schema.WorkingBeatmapSetInfoOffset, out var setAddr))
                {
                    ResolveObject(setAddr, depth: 1);
                    if (schema.BeatmapSetInfoFilesOffset >= 0 && rpm.ReadFieldPointer(setAddr, schema.BeatmapSetInfoFilesOffset, out var filesAddr))
                        ResolveObject(filesAddr, depth: 1);
                }
            }
        }

        if (schema.SelectedModsBindableOffset >= 0 && rpm.ReadFieldPointer(gameAddr, schema.SelectedModsBindableOffset, out var modsBind))
        {
            ResolveObject(modsBind);
            if (rpm.ReadMethodTable(modsBind, out var mMt) &&
                schema.BindablesByMT.TryGetValue(mMt, out var mLayout) &&
                rpm.ReadFieldPointer(modsBind, mLayout.ValueOffset, out var modsCol))
            {
                ResolveObject(modsCol);
            }
        }

        if (schema.StorageOffset >= 0 && rpm.ReadFieldPointer(gameAddr, schema.StorageOffset, out var storAddr))
        {
            for (int i = 0; i < 4 && storAddr >= 0x10000; i++)
            {
                ResolveObject(storAddr);
                if (!rpm.ReadMethodTable(storAddr, out var sMt) ||
                    !schema.StoragesByMT.TryGetValue(sMt, out var sLayout) ||
                    sLayout.UnderlyingStorageOffset < 0 ||
                    !rpm.ReadFieldPointer(storAddr, sLayout.UnderlyingStorageOffset, out storAddr))
                {
                    break;
                }
            }
        }

        if (schema.SkinManagerOffset >= 0 && rpm.ReadFieldPointer(gameAddr, schema.SkinManagerOffset, out var smAddr))
        {
            ResolveObject(smAddr);
            if (schema.SkinManagerCurrentSkinOffset >= 0 && rpm.ReadFieldPointer(smAddr, schema.SkinManagerCurrentSkinOffset, out var skBind))
                ResolveObject(skBind);
            if (schema.SkinManagerCurrentSkinInfoOffset >= 0 && rpm.ReadFieldPointer(smAddr, schema.SkinManagerCurrentSkinInfoOffset, out var skiBind))
            {
                ResolveObject(skiBind);
                if (rpm.ReadMethodTable(skiBind, out var bMt) &&
                    schema.BindablesByMT.TryGetValue(bMt, out var bLayout) &&
                    rpm.ReadFieldPointer(skiBind, bLayout.ValueOffset, out var liveAddr))
                {
                    ResolveObject(liveAddr);
                }
            }
        }
    }

    private static ulong FindLiveOsuGameInstance(
        ProcessMemoryReader64 rpm, CoreClrMetadataSession session, LazerSchema schema,
        ulong gameMt, ulong expectedScreenStackMt, CancellationToken cancellationToken)
    {
        var candidates = rpm.ScanPrivateRwForMethodTable(gameMt, cancellationToken);

        foreach (var cand in candidates)
        {
            if (schema.ScreenStackOffset < 0 || schema.BeatmapBindableOffset < 0 || schema.StorageOffset < 0)
                continue;

            if (!rpm.ReadFieldPointer(cand, schema.ScreenStackOffset, out var ssPtr) || ssPtr < 0x10000)
                continue;
            if (!rpm.ReadMethodTable(ssPtr, out var ssMt))
                continue;

            if (expectedScreenStackMt != 0)
            {
                if (ssMt != expectedScreenStackMt)
                    continue;
            }
            else
            {
                var ssName = session.GetMethodTableName(ssMt);
                if (ssName == null || !ssName.Contains("ScreenStack", StringComparison.Ordinal))
                    continue;
            }

            if (!rpm.ReadFieldPointer(cand, schema.BeatmapBindableOffset, out var bmPtr) || bmPtr < 0x10000)
                continue;
            if (!rpm.ReadFieldPointer(cand, schema.StorageOffset, out var stPtr) || stPtr < 0x10000)
                continue;

            return cand;
        }

        return 0;
    }

    private static bool ClassifyAndRegisterType(CoreClrMetadataSession session, ulong mt, string name, LazerSchema schema)
    {
        bool matched = false;

        // 1. Concrete Bindable<T> / BindableNumber<T> / BindableBool / etc.
        if (session.InheritsFrom(mt, "osu.Framework.Bindables.Bindable"))
        {
            int valOff = session.ResolveFieldOffset(mt, "value");
            if (valOff >= 0)
            {
                schema.BindablesByMT[mt] = new BindableTypeLayout
                {
                    MethodTable = mt,
                    TypeName = name,
                    ValueOffset = valOff
                };
                matched = true;
            }
        }

        // 2. AggregateBindable<T>
        if (session.InheritsFrom(mt, "osu.Framework.Bindables.AggregateBindable"))
        {
            int resOff = session.ResolveFieldOffset(mt, "result");
            if (resOff >= 0) schema.AggBindableResultOffset = resOff;
            matched = true;
        }

        // 3. Collections: T[], List<T>, Stack<T>, ReadOnlyCollection<T>
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            schema.CollectionsByMT[mt] = new CollectionTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                IsArray = true
            };
            matched = true;
        }
        else if (CoreClrMetadataSession.StartsWithGenericName(name, "System.Collections.Generic.List"))
        {
            schema.CollectionsByMT[mt] = new CollectionTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                ItemsArrayOffset = session.ResolveFieldOffset(mt, "_items"),
                SizeOffset = session.ResolveFieldOffset(mt, "_size")
            };
            matched = true;
        }
        else if (CoreClrMetadataSession.StartsWithGenericName(name, "System.Collections.Generic.Stack"))
        {
            schema.CollectionsByMT[mt] = new CollectionTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                ItemsArrayOffset = session.ResolveFieldOffset(mt, "_array"),
                SizeOffset = session.ResolveFieldOffset(mt, "_size")
            };
            matched = true;
        }
        else if (CoreClrMetadataSession.StartsWithGenericName(name, "System.Collections.ObjectModel.ReadOnlyCollection"))
        {
            schema.CollectionsByMT[mt] = new CollectionTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                WrappedListOffset = session.ResolveFieldOffset(mt, "list")
            };
            matched = true;
        }

        // 4. Storage hierarchy
        if (session.InheritsFrom(mt, "osu.Framework.Platform.Storage"))
        {
            schema.StoragesByMT[mt] = new StorageTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                UnderlyingStorageOffset = session.ResolveFieldOffset(mt, "<UnderlyingStorage>k__BackingField"),
                SubPathOffset = session.ResolveFieldOffset(mt, "subPath"),
                BasePathOffset = session.ResolveFieldOffset(mt, "<BasePath>k__BackingField")
            };
            matched = true;
        }

        // 5. ScreenStack
        if (session.InheritsFrom(mt, "osu.Framework.Screens.ScreenStack"))
        {
            int stackOff = session.ResolveFieldOffset(mt, "stack");
            if (stackOff >= 0) schema.ScreenStackStackOffset = stackOff;
            matched = true;
        }

        // 6. Screens
        if (session.InheritsFrom(mt, "osu.Framework.Screens.Screen"))
        {
            var isPlayer = session.InheritsFrom(mt, "osu.Game.Screens.Play.Player");
            var isReplay = session.InheritsFrom(mt, "osu.Game.Screens.Play.ReplayPlayer") ||
                           session.InheritsFrom(mt, "osu.Game.Screens.Play.SpectatorPlayer");

            var kind = LazerScreenKind.Unknown;
            if (isReplay) kind = LazerScreenKind.ReplayPlaying;
            else if (isPlayer) kind = LazerScreenKind.Playing;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.Play.PlayerLoader")) kind = LazerScreenKind.BeatmapProcessing;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.OnlinePlay.OnlinePlaySongSelect")) kind = LazerScreenKind.MultiSongSelect;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.Select.SongSelect")) kind = LazerScreenKind.SongSelect;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.Ranking.ResultsScreen")) kind = LazerScreenKind.ResultsScreen;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.Edit.Editor")) kind = LazerScreenKind.Editing;
            else if (session.InheritsFrom(mt, "osu.Game.Screens.Menu.MainMenu")) kind = LazerScreenKind.MainMenu;

            int subStackOff = session.ResolveFieldOffset(mt, "screenStack", "<SubScreenStack>k__BackingField");

            schema.ScreensByMT[mt] = new ScreenTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                Kind = kind,
                SubScreenStackOffset = subStackOff,
                IsPlayer = isPlayer,
                GameplayStateOffset = isPlayer ? session.ResolveFieldOffset(mt, "<GameplayState>k__BackingField") : -1,
                ScoreProcessorOffset = isPlayer ? session.ResolveFieldOffset(mt, "<ScoreProcessor>k__BackingField") : -1,
                GameplayClockContainerOffset = isPlayer ? session.ResolveFieldOffset(mt, "<GameplayClockContainer>k__BackingField") : -1,
            };
            matched = true;
        }

        // 7. Mods
        if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.Mod") && name != "osu.Game.Rulesets.Mods.Mod")
        {
            var legacy = Mods.None;
            bool isAuto = false;
            bool isRateAdjust = false;
            bool isNcOrDc = false;

            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModNightcore"))
            {
                legacy |= Mods.Nightcore | Mods.DoubleTime;
                isRateAdjust = true;
                isNcOrDc = true;
            }
            else if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModDoubleTime"))
            {
                legacy |= Mods.DoubleTime;
                isRateAdjust = true;
            }
            else if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModDaycore"))
            {
                legacy |= Mods.HalfTime;
                isRateAdjust = true;
                isNcOrDc = true;
            }
            else if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModHalfTime"))
            {
                legacy |= Mods.HalfTime;
                isRateAdjust = true;
            }
            else if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModTimeRamp") ||
                     session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModAdaptiveSpeed"))
            {
                isRateAdjust = true;
            }

            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModAutoplay")) { legacy |= Mods.Autoplay; isAuto = true; }
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModCinema")) { legacy |= Mods.Cinema | Mods.Autoplay; isAuto = true; }
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModRelax")) legacy |= Mods.Relax;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModHidden")) legacy |= Mods.Hidden;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModHardRock")) legacy |= Mods.HardRock;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModNoFail")) legacy |= Mods.NoFail;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModEasy")) legacy |= Mods.Easy;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModSuddenDeath")) legacy |= Mods.SuddenDeath;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModPerfect")) legacy |= Mods.Perfect;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModFlashlight")) legacy |= Mods.Flashlight;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModMirror")) legacy |= Mods.Mirror;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModRandom")) legacy |= Mods.Random;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModSpunOut")) legacy |= Mods.SpunOut;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModTouchDevice")) legacy |= Mods.TouchDevice;
            if (session.InheritsFrom(mt, "osu.Game.Rulesets.Mods.ModFadeIn")) legacy |= Mods.FadeIn;

            int speedOff = session.ResolveFieldOffset(mt, "<SpeedChange>k__BackingField", "SpeedChange");
            int pitchOff = session.ResolveFieldOffset(mt, "<AdjustPitch>k__BackingField", "AdjustPitch");
            if (speedOff >= 0) isRateAdjust = true;

            schema.ModsByMT[mt] = new ModTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                ShortName = name.Split('.').Last(),
                LegacyFlag = legacy,
                IsAutoplay = isAuto,
                IsRateAdjust = isRateAdjust,
                IsNightcoreOrDaycore = isNcOrDc,
                SpeedChangeBindableOffset = speedOff,
                AdjustPitchBindableOffset = pitchOff
            };
            matched = true;
        }

        // 8. Clocks
        if (session.InheritsFrom(mt, "osu.Framework.Timing.FramedClock") ||
            session.InheritsFrom(mt, "osu.Framework.Timing.InterpolatingFramedClock") ||
            session.InheritsFrom(mt, "osu.Framework.Timing.DecouplingFramedClock") ||
            session.InheritsFrom(mt, "osu.Framework.Audio.Track.TrackBass"))
        {
            schema.ClocksByMT[mt] = new ClockTypeLayout
            {
                MethodTable = mt,
                TypeName = name,
                CurrentTimeOffset = session.ResolveFieldOffset(mt, "<CurrentTime>k__BackingField", "currentTime"),
                IsRunningOffset = session.ResolveFieldOffset(mt, "<IsRunning>k__BackingField", "isRunning"),
                OffsetFieldOffset = session.ResolveFieldOffset(mt, "offset"),
                SourceClockOffset = session.ResolveFieldOffset(mt, "<Source>k__BackingField")
            };
            matched = true;
        }

        // 9. Well-known types
        if (name == "osu.Game.Screens.Play.GameplayState")
        {
            schema.GameplayStateMT = mt;
            schema.GameplayStateModsOffset = session.ResolveFieldOffset(mt, "Mods");
            schema.GameplayStateScoreProcessorOffset = session.ResolveFieldOffset(mt, "ScoreProcessor");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Game.Screens.Play.GameplayClockContainer"))
        {
            schema.GccIsPausedOffset = session.ResolveFieldOffset(mt, "isPaused");
            schema.GccGameplayClockOffset = session.ResolveFieldOffset(mt, "GameplayClock");
            schema.GccAdjustmentsFromModsOffset = session.ResolveFieldOffset(mt, "<AdjustmentsFromMods>k__BackingField");
            if (session.InheritsFrom(mt, "osu.Game.Screens.Play.MasterGameplayClockContainer"))
            {
                schema.MasterGccMethodTables.Add(mt);
                schema.MasterGccUserPlaybackRateOffset = session.ResolveFieldOffset(mt, "UserPlaybackRate");
                schema.MasterGccTrackOffset = session.ResolveFieldOffset(mt, "track");
            }
            matched = true;
        }
        else if (name == "osu.Game.Beatmaps.FramedBeatmapClock")
        {
            schema.FbcFinalClockSourceOffset = session.ResolveFieldOffset(mt, "finalClockSource");
            schema.FbcUserBeatmapOffsetClockOffset = session.ResolveFieldOffset(mt, "userBeatmapOffsetClock");
            schema.FbcUserAudioOffsetBindableOffset = session.ResolveFieldOffset(mt, "userAudioOffset");
            schema.FbcDecoupledTrackOffset = session.ResolveFieldOffset(mt, "decoupledTrack");
            schema.FbcInterpolatedTrackOffset = session.ResolveFieldOffset(mt, "interpolatedTrack");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Game.Rulesets.Scoring.ScoreProcessor"))
        {
            schema.ScoreProcessorComboOffset = session.ResolveFieldOffset(mt, "Combo");
            schema.ScoreProcessorTotalScoreOffset = session.ResolveFieldOffset(mt, "TotalScore");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Game.Beatmaps.WorkingBeatmap"))
        {
            schema.WorkingBeatmapInfoOffset = session.ResolveFieldOffset(mt, "BeatmapInfo");
            schema.WorkingBeatmapSetInfoOffset = session.ResolveFieldOffset(mt, "BeatmapSetInfo");
            schema.WorkingBeatmapTrackOffset = session.ResolveFieldOffset(mt, "track");
            matched = true;
        }
        else if (name == "osu.Game.Beatmaps.BeatmapInfo")
        {
            schema.BeatmapInfoIdOffset = session.ResolveFieldOffset(mt, "<ID>k__BackingField");
            schema.BeatmapInfoHashOffset = session.ResolveFieldOffset(mt, "<Hash>k__BackingField");
            schema.BeatmapInfoMd5HashOffset = session.ResolveFieldOffset(mt, "<MD5Hash>k__BackingField");
            schema.BeatmapInfoDifficultyNameOffset = session.ResolveFieldOffset(mt, "<DifficultyName>k__BackingField");
            schema.BeatmapInfoUserSettingsOffset = session.ResolveFieldOffset(mt, "<UserSettings>k__BackingField");
            matched = true;
        }
        else if (name == "osu.Game.Beatmaps.BeatmapUserSettings")
        {
            schema.BeatmapUserSettingsOffsetField = session.ResolveFieldOffset(mt, "<Offset>k__BackingField");
            matched = true;
        }
        else if (name == "osu.Game.Beatmaps.BeatmapSetInfo")
        {
            schema.BeatmapSetInfoIdOffset = session.ResolveFieldOffset(mt, "<ID>k__BackingField");
            schema.BeatmapSetInfoFilesOffset = session.ResolveFieldOffset(mt, "<Files>k__BackingField");
            matched = true;
        }
        else if (name == "osu.Game.Models.RealmNamedFileUsage")
        {
            schema.RealmNamedFileUsageFilenameOffset = session.ResolveFieldOffset(mt, "<Filename>k__BackingField");
            schema.RealmNamedFileUsageFileOffset = session.ResolveFieldOffset(mt, "<File>k__BackingField");
            matched = true;
        }
        else if (name == "osu.Game.Models.RealmFile")
        {
            schema.RealmFileHashOffset = session.ResolveFieldOffset(mt, "<Hash>k__BackingField");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Framework.Audio.AdjustableAudioComponent"))
        {
            int adjOff = session.ResolveFieldOffset(mt, "adjustments");
            if (adjOff >= 0) schema.AdjustableAudioAdjustmentsOffset = adjOff;
            matched = true;
        }
        else if (name == "osu.Framework.Audio.AudioAdjustments")
        {
            schema.AudioAdjFreqAggOffset = session.ResolveFieldOffset(mt, "frequencyAggregate");
            schema.AudioAdjTempoAggOffset = session.ResolveFieldOffset(mt, "tempoAggregate");
            matched = true;
        }
        else if (name == "osu.Game.Skinning.SkinManager")
        {
            schema.SkinManagerCurrentSkinOffset = session.ResolveFieldOffset(mt, "CurrentSkin");
            schema.SkinManagerCurrentSkinInfoOffset = session.ResolveFieldOffset(mt, "CurrentSkinInfo");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Game.Skinning.Skin"))
        {
            schema.SkinSkinInfoOffset = session.ResolveFieldOffset(mt, "SkinInfo");
            schema.SkinNameOffset = session.ResolveFieldOffset(mt, "<Name>k__BackingField");
            matched = true;
        }
        else if (session.InheritsFrom(mt, "osu.Game.Database.Live"))
        {
            int idOff = session.ResolveFieldOffset(mt, "<ID>k__BackingField");
            if (idOff >= 0) schema.LiveIdOffset = idOff;
            int dataOff = session.ResolveFieldOffset(mt, "data");
            if (dataOff >= 0) schema.RealmLiveDataOffset = dataOff;
            matched = true;
        }
        else if (name == "osu.Game.Skinning.SkinInfo")
        {
            schema.SkinInfoIdOffset = session.ResolveFieldOffset(mt, "<ID>k__BackingField");
            schema.SkinInfoNameOffset = session.ResolveFieldOffset(mt, "<Name>k__BackingField");
            schema.SkinInfoFilesOffset = session.ResolveFieldOffset(mt, "<Files>k__BackingField");
            matched = true;
        }

        return matched;
    }
}

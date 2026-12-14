<div align="center">

<!--[![Discord](https://img.shields.io/discord/dicord_id?label=Discord&logo=discord&style=flat-square&color=5865F2)](link)
Join our [Discord](YOUR_DISCORD_LINK) for early access and updates.-->
<img src="assets/keyasio_32.svg" width="128" height="128" alt="KeyASIO.Net">

# KeyASIO.Net

**Low-Latency Audio Middleware for osu!**

[![Release](https://img.shields.io/github/v/release/Milkitic/KeyASIO.Net?style=flat-square&color=56b6c2)](https://github.com/Milkitic/KeyASIO.Net/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows-blue?style=flat-square)](https://github.com/Milkitic/KeyASIO.Net)
[![License](https://img.shields.io/github/license/Milkitic/KeyASIO.Net?style=flat-square)](LICENSE)
[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/Milkitic/KeyASIO.Net)

<p align="center">
  <b>Audio latency as low as 0.6ms.</b><br>
  <i>"I was hearing clicks before I even tapped." — player feedback</i>
</p>

</div>

---

## 🚀 Why KeyASIO?

osu!'s built-in audio stack typically sits around 30–40ms of latency. KeyASIO replaces it with an external
**ASIO / WASAPI Exclusive** backend that talks past the Windows mixer, and reconstructs hitsounds in real time
from the game's own memory.

- **⚡ Low latency:** ~0.6ms on high-end hardware (verified by [EmertxE](https://osu.ppy.sh/users/954557)),
  8–15ms on generic setups.
- **🎮 Real game integration:** reads game state via `ReadProcessMemory` (stable) or a named-pipe IPC bridge
  (lazer), so the hitsounds stay synchronized to the live beatmap and judgement state instead of just firing on keypress.
- **🎧 Full hitsound support:** custom hitsounds, storyboard samples, dynamic volume, skin overrides.
- **🎹 Mania-aware:** per-key sound processing matching the native game's behavior.

## 📸 Screenshots

<p align="center">
  <img src="docs/overview.png" width="45%" alt="Overview">
  <img src="docs/realtimeoptions.png" width="45%" alt="Options">
</p>

---

## ⚙️ Configuration Guide

KeyASIO has two main modes. Pick the one that matches your hardware.

### 🚩 Which mode should I choose?

- **I have a dedicated soundcard / audio interface / mixer:** → **Hardware Mix (Recommended)**.
  Lowest latency, needs hardware setup.
- **I'm on a laptop / integrated audio / no mixer:** → **Software Mix (FullMode)**.
  Easier setup, requires [VB-CABLE](https://vb-audio.com/Cable/).

<details>
<summary><h3>🔧 Option A: Hardware Mix (FullMode DISABLED) — Recommended</h3></summary>

**For:** users with more than one audio output (e.g. PC Line-out + dedicated soundcard) and a physical mixer.

1. **Prerequisites**
   - Your soundcard's ASIO driver, or [ASIO4ALL](https://www.asio4all.org/).
   - A physical mixer to combine osu! (music) and KeyASIO (hitsounds).
2. **Routing**
   - osu! music → `Device A` (e.g. motherboard Line-out).
   - KeyASIO hitsounds → `Device B` (e.g. external soundcard).
   - Mix A + B → headphones.
3. **In KeyASIO**
   - Select your ASIO device.
   - Set **Realtime Mode** to `TRUE`.
   - Set **FullMode (EnableMusicFunctions)** to `FALSE`.
4. **In osu!**
   - Set `Effect Volume` to 0.
   - Adjust your audio offset (likely below -40ms) to sync.

</details>

<details>
<summary><h3>💻 Option B: Software Mix (FullMode ENABLED)</h3></summary>

**For:** users with a single soundcard (laptops / desktops without a mixer).

1. **Prerequisites**
   - Install [VB-CABLE](https://vb-audio.com/Cable/).
2. **Routing**
   - Set osu!'s output to `VB-Cable Input`.
   - (Optional) If you stream, capture `VB-Cable Output` in OBS.
3. **In KeyASIO**
   - Select your real output device (headphones/speakers) with **WASAPI Exclusive** on.
   - Set **FullMode (EnableMusicFunctions)** to `TRUE`.
   - This mode fully replaces osu!'s audio engine.

</details>

---

**Full options in `appsettings.yaml`** (edit after the program is closed):

| Item | Description |
| --- | :-- |
| Debugging | Show debug logs. |
| Device | Device configuration (prefer configuring in the GUI). |
| HitsoundPath | Default hitsound path (relative or absolute). |
| Keys | Triggering keys. See [System.Windows.Forms.Keys](https://learn.microsoft.com/dotnet/api/system.windows.forms.keys). |
| RealtimeMode | When true, memory scanning is enabled and hitsounds are played from the loaded beatmap. |
| RealtimeMode.AudioOffset | Offset applied when `RealtimeMode` is on (adjustable in GUI). |
| RealtimeMode.BalanceFactor | Balance factor. |
| RealtimeMode.IgnoreBeatmapHitsound | Ignore the beatmap's hitsounds and force the user skin. |
| RealtimeMode.IgnoreComboBreak | Suppress the combo-break sound. |
| RealtimeMode.IgnoreSliderTicksAndSlides | Ignore slider ticks and slides. |
| RealtimeMode.IgnoreStoryboardSamples | Ignore the beatmap's storyboard samples. |
| RealtimeMode.SliderTailPlaybackBehavior | Slider-tail playback. `Normal`: always play; `KeepReverse`: only on multi-reverse sliders; `Ignore`: never play. |
| SampleRate | Device sample rate (adjustable in GUI). |
| SkinFolder | Skin folder used when `RealtimeMode` is on. |
| VolumeEnabled | Software volume control. Disable for lowest latency when `RealtimeMode` is off. |
| Volume | Configured device volume. |

### 🖥️ JSON Export & Headless CLI (`KeyASIO.Cli`)

You can export your configured settings to JSON from the GUI and run the audio/sync backend without any UI:

1. **Export JSON from GUI:** Open **Settings → General → Export Configuration (JSON)** to save your current configuration as a formatted `.json` file (field names, structure, and enum strings match `appsettings.yaml`, with legacy obsolete sections omitted).
2. **Start the headless CLI backend:** `KeyASIO.Cli` is a pure command-line executable with no Avalonia/GUI dependencies. It reads the JSON config in read-only mode (without overwriting your file), initializes the audio device, keyboard hooks, skin/memory sync, plugins, and RTSS monitoring, and shuts down cleanly on `Ctrl+C`.

```powershell
# Load ./appsettings.json and start the background backend
KeyASIO.Cli.exe

# Specify a JSON configuration file
KeyASIO.Cli.exe .\my-config.json
KeyASIO.Cli.exe -c .\my-config.json

# Validate a JSON configuration and print a summary without starting audio or hooks
KeyASIO.Cli.exe --validate .\my-config.json
```

| Option | Description |
| --- | :-- |
| `-c, --config <path>` | Path to the JSON configuration file (default: `./appsettings.json`). Can also be passed positionally. |
| `--validate` | Parse and validate the JSON configuration, print a summary, and exit. |
| `--no-plugins` | Skip loading `KeyAsio.Plugins.*.dll` assemblies. |
| `--allow-multiple` | Allow running alongside another KeyASIO instance. |
| `-v, --verbose` | Enable debug-level console logging. |
| `--log-level <level>` | Set minimum console log level (`Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, `None`). |
| `--version` | Print version information and exit. |
| `-h, --help` | Print CLI usage help and exit. |

## ❓ FAQ

<details>
<summary><b>Is this safe for my osu! account?</b></summary>
KeyASIO reads game state passively (like tosu, StreamCompanion or Gosumemory), an approach that has been accepted for similar tools. As always, <b>use at your own risk</b>.
</details>

<details>
<summary><b>Why do I hear no sound in Auto mod?</b></summary>
In Exclusive mode osu! can lose control of the audio device and its internal clock desyncs — this is expected when bypassing the Windows Mixer. Select a different audio device in osu!.
</details>

---

## 🛠️ For Developers

This section is for anyone who wants to build KeyASIO locally, write a plugin, or understand the internals.
The user-facing sections above are all most people need; the rest is optional.

### Build

- **.NET 10 SDK** (net10.0, x64). The solution file is `KeyAsio.Net.slnx`.
- Package versions are centralized in `Directory.Packages.props`.
- Some dependencies are vendored as projects under `dependencies/` (a trimmed `NAudio.Asio`,
  `Milki.Extensions.*`, and `OverlayAPI.LazerProtocol` for lazer IPC).
- Native AOT is supported via the `Satori.targets` import; assembly signing runs through `Signer.ps1`
  when a private key is present.
- SIMD benchmarks live in `benchmarks/SimdBenchmarks/` (BenchmarkDotNet).

```
dotnet build -c Release
dotnet run --project src/Apps/KeyAsio -c Release
dotnet run --project src/Apps/KeyAsio.Cli -c Release -- -c appsettings.json
```

### Solution layout

```
src/
  Apps/
    KeyAsio/                    Avalonia + Suki GUI, OS integration, DI composition root
    KeyAsio.Cli/                Pure headless CLI runner (no GUI deps), loads JSON config and hosts the backend
  Common/
    KeyAsio.Application/        Plugin host, skin discovery, keyboard bindings, localization, session adapters
    KeyAsio.Configuration/      appsettings.yaml, JSON export/load, migration, self-documenting YAML comments
    KeyAsio.Plugins.Contracts/  The only API surface plugins compile against (trimmable)
    KeyAsio.Plugins.Abstractions/
    KeyAsio.Common/             Implementation-independent utilities
    KeyAsio.Shared/
    KeyAsio.Sentry/              Crash reporting glue
    KeyAsio.Secrets/
  Core/
    KeyAsio.Core.Audio/         ASIO/WASAPI/DirectSound engine, mixing, caching, limiters
    KeyAsio.Core.Memory/        Process memory scanning, signature patterns, declarative reader
    KeyAsio.Core.OsuAudio/      Beatmap hitsound analysis, timeline, nightcore beat synthesis
    KeyAsio.Core.OsuPlayback/
    KeyAsio.Sync/               Game-state acquisition, state machine, hitsound sequencing
```

Dependency direction is inward, toward contracts and primitives. `KeyAsio.Sync` does not depend on
`KeyAsio.Application`; neither plugin contracts nor application services depend on Avalonia/Suki. See
[`docs/architecture.md`](docs/architecture.md) for the full boundary rules and the plugin contract
migration table.

### How it works

**Game state acquisition.** Two sources implement `IGameSyncSource` and are selected by priority:

- `StableMemoryGameSyncSource` opens the osu! process with `PROCESS_VM_READ` and resolves pointers
  declaratively from `osu_memory_rules.json` (signatures → pointer chains → typed values). Reads run on
  two cadences: timing data at ~2ms (500Hz), general data (mods, beatmap, combo, username) at ~50ms.
  The reader is single-threaded (`LongRunning`) to avoid pool switching; `timeBeginPeriod(1)` raises
  timer resolution and power throttling is disabled on the reader thread.
- `LazerIpcGameSyncSource` talks to lazer over two named pipes (timing + events) using the OverlayAPI
  delta protocol, and resolves beatmap files from lazer's hash-based store.

Both feed `SyncSessionContext`, which mirrors the game state and computes a **predicted, monotonic
PlayTime** anchored on the last memory read and extrapolated by the playback rate (1.5× for DT/Nightcore,
0.75× for HT). Backward motion is classified as a seek (>100ms) or a freeze (<100ms), so the 2ms read
jitter never reaches the audio engine.

**Sync loop.** `SyncController` runs a `LongRunning` 500Hz loop driven by `Stopwatch`. Each tick dispatches
into a `GameStateMachine` (`Playing` / `Browsing` / `Results` / `NotRunning`). `PlayingState` runs
hitsound sync at up to 1000Hz, drives the autoplay/manual playback queues, and handles slider-loop
pause/resume on `IsAudioPaused` edges.

**Hitsound sequencing.** Per-ruleset sequencers (`Standard` / `Taiko` / `Mania` / `Catch`) implement
`IHitsoundSequencer`. `BeatmapHitsoundLoader` parses the `.osu` with `Coosu.Beatmap`, builds a timeline
of `SampleEvent` (one-shot) and `ControlEvent` (loop / volume / balance), and maintains a **13-second
sliding precache window** so sounds are decoded before they're needed. Playback is dispatched through
`SfxPlaybackService` into the effect mixer.

**Audio engine.** `AudioEngine` uses the current STA or creates a dedicated one for ASIO device
setup. The driver calls the mixer on its own audio thread.

```
EffectMixer ──┐
              ├─→ RootMixer (QueueMixingSampleProvider) ─→ Volume ─→ Limiter ─→ output device
MusicMixer  ──┘
```

- **Backends:** ASIO (vendored `NAudio.Asio`), WASAPI (exclusive or shared, event-driven), DirectSound.
- **Caching:** audio is decoded once to 16-bit PCM in native memory (`UnmanagedByteMemoryOwner`),
  keyed by a Blake3 hash of the file content, and converted to float on playback via tiered SIMD
  (`SimdAudioConverter`: AVX-512 → AVX2 → `Vector<short>` → scalar).
- **Mixing.** Cached stereo PCM16 one-shots with ProMixFocus or panning off combine format conversion,
  gain, panning and accumulation in one pass. They return to a 64-slot pool on completion.
  Extra voices can be created on the input thread. Loops and other pan modes use the provider chain.
- **Rate / pitch:** `PlaybackTimelineClock` applies rate scaling with pitch-preservation position
  compensation; `IPlaybackRateProcessor` is the time-stretch extension point.
- **Limiters:** selectable per config — peak, soft (polynomial), hard, or off.

### ASIO timing

Leave the buffer size at zero to use the driver preference. The engine checks a requested size after
selecting the sample rate. If the dashboard shows two frame counts, the arrow points to the active
size. Output latency comes from the driver after buffer creation. A dash means it was unavailable.

The engine primes a temporary mixer before starting playback. The **MMCSS Pro Audio** setting
applies to the gameplay sync thread during ASIO play. The driver retains control of its callback thread.

- **Key to buffer P99** covers the keyboard callback through completion of the software output buffer.
  Hover for input processing and queue wait. The window includes up to 256 blocks containing direct
  key presses, using the oldest press per block. Hardware input and device output delays are excluded.
- **Render P99 / P99.9** covers the last 4,096 audio blocks. **Over budget** counts renders taking at
  least one buffer period since starting this device. A late driver wakeup can occur even if this count
  is zero.

Run the offline comparison on Windows from the repository root. The optional seed controls test order.

```powershell
dotnet run --project benchmarks/SimdBenchmarks -c Release -- --asio 513
dotnet run --project benchmarks/SimdBenchmarks -c Release -- --asio 513 --cold
```

The first data row measures startup with or without priming. The remaining pairs compare the provider
chain with the fused mixer using the same sample, limiter and stereo Int32 conversion. The probe never
opens an audio device.

### Plugin system

Plugins compile only against `KeyAsio.Plugins.Contracts` and must **not** reference the host,
`Sync`, `Configuration`, or Avalonia/Suki. The host loads each plugin into a collectible
`AssemblyLoadContext`, shares the contracts assembly with the default context (so types stay
identity-equal), and resolves plugin-private dependencies beside the plugin DLL.

Key contract interfaces:

| Interface | Purpose |
| --- | --- |
| `IPlugin` / `ISyncPlugin` | Lifecycle (`Startup`/`Shutdown`/`Unload`) and sync callbacks (`OnTick`, `OnStatusChanged`, `OnBeatmapChanged`). |
| `IPluginContext` | `LoggerFactory`, `IAudioEngine`, `IPluginSettings`, `IGameplaySession`, `IPluginInteractionService`. |
| `ISyncContext` | Read-only game-state view: `PlayTime`, `PlayMods`, `OsuStatus`, `Statistics`, `HitErrors`, `Beatmap`. |
| `IGameStateHandler` | Per-status handler with `Priority` and a `HandleResult` that can block lower-priority handlers or the base logic. |
| `IAudioEngine` | Narrow audio port: open files, add/remove music inputs, acquire seekable sample providers. |
| `IGameplaySession` | Resolve beatmap resources, create cached audio providers. |

`SyncPluginCoordinator` adapts `SyncSessionContext` to `ISyncContext` and dispatches handler calls by
priority; `HandleResult.BlockLowerPriority` / `BlockBaseLogic` lets a plugin override or suppress the
built-in sync logic.

### Configuration

`appsettings.yaml` (YamlDotNet, camelCase) is self-documenting — `[Description]` attributes are emitted
as YAML comments on save. Legacy configs are auto-migrated, including enum renames
(`MidSide → ProMixFocus`, `BinauralMix → LinearStereoPan`, `CrossMix → ConstantPower`,
`Polynomial → Soft`, `Master → Peak`). Top-level sections: `General`, `Input`, `Paths`, `Audio`,
`Logging`, `Performance`, `Sync`, `Update`.

Notable knobs: `Sync.Scanning.{General,Timing}ScanInterval`, `Sync.Playback.{NightcoreBeats,
LimiterType, BalanceMode}`, `Sync.Filters.{DisableBeatmapHitsounds, DisableStoryboardSamples,
DisableSliderTicksAndSlides}`, `Performance.EnableAvx512`, `Update.Channel` (Stable/Beta).

JSON export and loading are provided by `AppSettingsJsonExporter` and `AppSettingsJsonLoader` using
source-generated `System.Text.Json` (trimmable, camelCase, string enums aligned with YAML, excluding
`[Obsolete]` migration properties). The GUI exposes export in **Settings**, and `KeyASIO.Cli` consumes
these JSON files directly for headless execution.

## 🚧 Roadmap (v4 Preview)

A complete rewrite (**KeyASIO v4**) is in progress. Per-version changelogs live in
[`docs/Updates/`](docs/Updates).

---

<p align="center">
  Made for the osu! community.
</p>

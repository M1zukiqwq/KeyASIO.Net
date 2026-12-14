using System.Diagnostics;
using System.Runtime.CompilerServices;
using Coosu.Shared.IO;
using KeyAsio.Core.Memory;
using KeyAsio.Core.Memory.Configuration;
using KeyAsio.Core.Memory.Utils;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Plugins.Contracts.Sync;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Sources;

public class MemoryScan
{
    private readonly ILogger<MemoryScan> _logger;

    private int _generalInterval;
    private int _timingInterval;

    private Process? _process;
    private volatile bool _processExited;
    private bool _pollForExit;
    private SigScan? _sigScan;
    private MemoryProfile? _memoryProfile;
    private MemoryContext<OsuMemoryData>? _memoryContext;

    private string? _detectedExecutableDirectory;
    private string? _songsDirectory;
    private bool _scanSuccessful;
    private readonly OsuMemoryData _osuMemoryData = new();

    private Task? _readTask;
    private CancellationTokenSource? _cts;
    private bool _isStarted;
    private int _candidateId;
    private int _accessDeniedPid;
    private int _reportedCandidate;
    private long _nextErrorLog;
    public int CandidateId => Volatile.Read(ref _candidateId);
    public int AccessDeniedPid => Volatile.Read(ref _accessDeniedPid);

    private void ReportFailure(Exception ex)
    {
        var now = Environment.TickCount64;
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + 15000;
        _logger.LogWarning(ex, "osu!stable sync failed for PID {Pid}. Retrying.", CandidateId);
    }

    private void ReportAccessDenied(int pid, Exception? ex)
    {
        var now = Environment.TickCount64;
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + 15000;
        if (ex != null)
        {
            _logger.LogWarning(
                ex,
                "Access denied while attaching to osu!stable PID {Pid}. KeyASIO may be running at Low integrity or osu! may be running as Administrator.",
                pid);
        }
        else
        {
            _logger.LogWarning(
                "Access denied while inspecting osu! PID {Pid}. KeyASIO may be running at Low integrity or osu! may be running as Administrator.",
                pid);
        }
    }
    private readonly ManualResetEventSlim _intervalUpdatedEvent = new(false);
    private readonly ManualResetEventSlim _scanResumeEvent = new(true);
    private volatile bool _scanSuppressed;
    private ValueDefinition? _valueDefinition;
    private ValueDefinition? _scoreProcessorValueDefinition;
    private ValueDefinition? _scoreV2ValueDefinition;
    private ValueDefinition? _comboValueDefinition;
    private ValueDefinition? _hit100ValueDefinition;
    private ValueDefinition? _hit300ValueDefinition;
    private ValueDefinition? _hit50ValueDefinition;
    private ValueDefinition? _hitGekiValueDefinition;
    private ValueDefinition? _hitKatuValueDefinition;
    private ValueDefinition? _hitMissValueDefinition;

    private string? _folderName;

    public MemoryScan(ILogger<MemoryScan> logger)
    {
        _logger = logger;
    }

    public MemoryReadObject MemoryReadObject
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get;
    } = new();

    public void Start(int generalInterval, int timingInterval)
    {
        if (_isStarted) return;
        _isStarted = true;
        _generalInterval = generalInterval;
        _timingInterval = timingInterval;
        if (_scanSuppressed)
            _scanResumeEvent.Reset();
        else
            _scanResumeEvent.Set();

        try
        {
            // Load from the output directory or adjacent to the assembly
            var assemblyPath = Path.GetDirectoryName(typeof(MemoryScan).Assembly.Location) ?? string.Empty;
            var rulesPath = Path.Combine(assemblyPath, "osu_memory_rules.json");
            _memoryProfile = MemoryProfile.Load(rulesPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load memory rules");
            throw;
        }

        _cts = new CancellationTokenSource();
        // WARN: Single threaded reading to avoid thread pool switching
        _readTask = Task.Factory.StartNew(ReadImpl, CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
    }

    public async Task StopAsync()
    {
        if (!_isStarted) return;
        await _cts!.CancelAsync();
        _scanResumeEvent.Set();

        if (_readTask != null)
            await _readTask;

        CleanupProcess(MemoryReadObject, delayOnDisconnect: false);
        Volatile.Write(ref _candidateId, 0);
        Volatile.Write(ref _accessDeniedPid, 0);
        _reportedCandidate = 0;
        _cts.Dispose();
        _intervalUpdatedEvent.Reset();

        _isStarted = false;
    }

    public void UpdateIntervals(int generalInterval, int timingInterval)
    {
        _generalInterval = generalInterval;
        _timingInterval = timingInterval;
        _intervalUpdatedEvent.Set();
    }

    public void SetScanSuppressed(bool suppressed)
    {
        if (_scanSuppressed == suppressed) return;

        _scanSuppressed = suppressed;
        if (suppressed)
        {
            _scanResumeEvent.Reset();
            _logger.LogInformation("osu!stable memory scan suppressed.");
        }
        else
        {
            _scanResumeEvent.Set();
            _logger.LogInformation("osu!stable memory scan resumed.");
        }
    }

    public void ReloadRules()
    {
        try
        {
            var assemblyPath = Path.GetDirectoryName(typeof(MemoryScan).Assembly.Location) ?? string.Empty;
            var rulesPath = Path.Combine(assemblyPath, "osu_memory_rules.json");
            _memoryProfile = MemoryProfile.Load(rulesPath);

            // Force reconnection to rebuild MemoryContext with new profile
            CleanupProcess(MemoryReadObject);

            _logger.LogInformation("Memory rules reloaded.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reload memory rules");
        }
    }

    private void ReadImpl()
    {
        var memoryReadObject = MemoryReadObject;
        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation("osu!stable sync worker started");
        while (!_cts!.IsCancellationRequested)
        {
            try
            {
                if (_scanSuppressed)
                {
                    Volatile.Write(ref _candidateId, 0);
                    Volatile.Write(ref _accessDeniedPid, 0);
                    WaitWhileScanSuppressed(memoryReadObject);
                    continue;
                }

                if (!EnsureConnected(memoryReadObject))
                {
                    WaitInterruptible(500);
                    continue;
                }

                RunConnectedLoop(memoryReadObject, stopwatch);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Do not leave a faulted long-running task while the UI still says sync is on.
                _processExited = true;
                ReportFailure(ex);
                WaitInterruptible(1000);
            }
        }
    }

    private void RunConnectedLoop(MemoryReadObject memoryReadObject, Stopwatch stopwatch)
    {
        using var timerScope = new HighPrecisionTimerScope();
        var nextGeneralScan = 0L;
        var nextTimingScan = 0L;
        var nextLifetimeCheck = 0L;

        while (!_cts!.IsCancellationRequested && _process != null && !_processExited)
        {
            if (_scanSuppressed)
            {
                WaitWhileScanSuppressed(memoryReadObject);
                return;
            }

            if (_pollForExit && stopwatch.ElapsedMilliseconds >= nextLifetimeCheck)
            {
                nextLifetimeCheck = stopwatch.ElapsedMilliseconds + 1000;
                if (!IsStillRunning(_process.Id))
                {
                    _processExited = true;
                    return;
                }
            }

            if (!EnsureScanned())
            {
                WaitInterruptible(100);
                continue;
            }

            EnsureSongsDirectory();

            long now = stopwatch.ElapsedMilliseconds;
            bool didWork = false;

            if (now >= nextTimingScan)
            {
                ReadTiming(memoryReadObject);
                nextTimingScan = now + _timingInterval;
                didWork = true;
            }

            if (now >= nextGeneralScan)
            {
                if (!ReadGeneralData(memoryReadObject))
                {
                    return;
                }

                nextGeneralScan = now + _generalInterval;
                didWork = true;
            }

            if (!didWork)
            {
                long nextDue = Math.Min(nextTimingScan, nextGeneralScan);
                int sleepMs = (int)Math.Clamp(nextDue - stopwatch.ElapsedMilliseconds, 1, 50);
                Thread.Sleep(sleepMs);
            }
        }
    }

    private void WaitInterruptible(int milliseconds)
    {
        try
        {
            _cts?.Token.WaitHandle.WaitOne(milliseconds);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void WaitWhileScanSuppressed(MemoryReadObject memoryReadObject)
    {
        CleanupProcess(memoryReadObject, delayOnDisconnect: false);

        while (_scanSuppressed && _cts?.IsCancellationRequested == false)
        {
            try
            {
                _scanResumeEvent.Wait(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private bool EnsureConnected(MemoryReadObject memoryReadObject)
    {
        if (_scanSuppressed) return false;

        if (_process != null && !_processExited && _memoryContext != null)
            return true;

        CleanupProcess(memoryReadObject);

        try
        {
            var stableProcess = OsuProcessFilter.FindRunningStableProcess(
                out var executableDirectory,
                out var candidate,
                out var accessDenied);
            Volatile.Write(ref _candidateId, stableProcess?.Id ?? candidate);
            if (_reportedCandidate != CandidateId)
            {
                _reportedCandidate = CandidateId;
                if (stableProcess != null)
                    _logger.LogInformation("Detected osu!stable PID {Pid}", CandidateId);
                else if (accessDenied && candidate != 0)
                    _logger.LogWarning("Found osu! PID {Pid}, but process access was denied.", candidate);
                else if (candidate != 0)
                    _logger.LogInformation("Found osu! PID {Pid}, awaiting client identification", candidate);
            }

            if (stableProcess == null)
            {
                Volatile.Write(ref _accessDeniedPid, accessDenied ? candidate : 0);
                if (accessDenied && candidate != 0)
                {
                    ReportAccessDenied(candidate, null);
                }

                return false;
            }

            _process = stableProcess;
            _detectedExecutableDirectory = executableDirectory;
            _processExited = false;

            try
            {
                var uptime = DateTime.Now - _process.StartTime;
                if (uptime.TotalSeconds < 6)
                {
                    _logger.LogInformation(
                        "osu! process detected early (uptime {Uptime:F1}s). Waiting for the game to finish starting...",
                        uptime.TotalSeconds);
                    for (var i = 0; i < (6 - uptime.TotalSeconds) * 10; i++)
                    {
                        if (_cts?.IsCancellationRequested == true) return false;
                        if (_scanSuppressed) return false;
                        Thread.Sleep(100);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to check process uptime");
            }

            _pollForExit = false;
            try
            {
                _process.Exited += OnProcessExited;
                _process.EnableRaisingEvents = true;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Exit notifications are optional. Poll the public process list at 1 Hz instead.
                _process.Exited -= OnProcessExited;
                _pollForExit = true;
                _logger.LogDebug(ex, "Using polling for osu! exit notifications");
            }

            if (_processExited || (_pollForExit && !IsStillRunning(_process.Id)))
            {
                CleanupProcess(memoryReadObject);
                return false;
            }

            _sigScan = new SigScan(_process);
            _memoryContext = new MemoryContext<OsuMemoryData>(_sigScan, _memoryProfile!);
            if (!_memoryContext.TryGetProfile("AudioTime", out _valueDefinition))
            {
                _logger.LogWarning("Memory profile is missing required 'AudioTime' definition");
            }

            _memoryContext.TryGetProfile("ScoreProcessor", out _scoreProcessorValueDefinition);
            _memoryContext.TryGetProfile("ScoreV2", out _scoreV2ValueDefinition);
            _memoryContext.TryGetProfile("Combo", out _comboValueDefinition);
            _memoryContext.TryGetProfile("Hit100", out _hit100ValueDefinition);
            _memoryContext.TryGetProfile("Hit300", out _hit300ValueDefinition);
            _memoryContext.TryGetProfile("Hit50", out _hit50ValueDefinition);
            _memoryContext.TryGetProfile("HitGeki", out _hitGekiValueDefinition);
            _memoryContext.TryGetProfile("HitKatu", out _hitKatuValueDefinition);
            _memoryContext.TryGetProfile("HitMiss", out _hitMissValueDefinition);

            Volatile.Write(ref _accessDeniedPid, 0);
            _logger.LogInformation("Connected to osu! process");
            MemoryReadObject.ProcessId = _process.Id;
            return true;
        }
        catch (Exception ex)
        {
            if (ProcessIntegrityDiagnostics.IsAccessDeniedException(ex))
            {
                var deniedPid = _process?.Id ?? CandidateId;
                Volatile.Write(ref _accessDeniedPid, deniedPid);
                ReportAccessDenied(deniedPid, ex);
            }
            else
            {
                Volatile.Write(ref _accessDeniedPid, 0);
                ReportFailure(ex);
            }

            CleanupProcess(memoryReadObject, delayOnDisconnect: false);
        }

        return false;
    }

    private static bool IsStillRunning(int id)
    {
        var processes = Process.GetProcessesByName(OsuProcessFilter.OsuProcessName);
        try { return Array.Exists(processes, process => process.Id == id); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _process)) _processExited = true;
    }

    private void CleanupProcess(MemoryReadObject memoryReadObject, bool delayOnDisconnect = true)
    {
        var exiting = memoryReadObject.ProcessId > 0;
        if (_process != null)
        {
            _process.Exited -= OnProcessExited;
        }

        _process?.Dispose();
        _sigScan?.Dispose();

        _process = null;
        _sigScan = null;
        _memoryContext = null;
        _detectedExecutableDirectory = null;
        _songsDirectory = null;
        _scanSuccessful = false;
        _scoreProcessorValueDefinition = null;
        _scoreV2ValueDefinition = null;
        _comboValueDefinition = null;
        _hit100ValueDefinition = null;
        _hit300ValueDefinition = null;
        _hit50ValueDefinition = null;
        _hitGekiValueDefinition = null;
        _hitKatuValueDefinition = null;
        _hitMissValueDefinition = null;

        _folderName = null;
        memoryReadObject.OsuStatus = OsuMemoryStatus.NotRunning;
        memoryReadObject.PlayingTime = 0;
        memoryReadObject.ProcessId = 0;
        memoryReadObject.BeatmapIdentifier = default;
        memoryReadObject.Statistics = SyncStatistics.Empty;
        memoryReadObject.HitErrors = SyncHitErrors.Empty;
        if (exiting)
        {
            _logger.LogInformation("Disconnected from osu! process");
            if (delayOnDisconnect)
            {
                WaitInterruptible(500);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EnsureScanned()
    {
        if (_scanSuccessful) return true;
        if (_scanSuppressed) return false;
        if (_memoryContext == null) return false;

        _memoryContext.Scan();
        _memoryContext.BeginUpdate();

        if (_memoryContext.TryGetValueDef<int>(_valueDefinition, out _))
        {
            _scanSuccessful = true;
            EnsureSongsDirectory();
            return true;
        }

        _sigScan?.Reload();
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureSongsDirectory()
    {
        if (_songsDirectory != null) return;

        try
        {
            var baseDirectory = _detectedExecutableDirectory;
            if (string.IsNullOrEmpty(baseDirectory))
            {
                var mainModuleFileName = _process?.MainModule?.FileName;
                if (!string.IsNullOrEmpty(mainModuleFileName))
                {
                    baseDirectory = Path.GetDirectoryName(mainModuleFileName);
                }
            }

            if (string.IsNullOrEmpty(baseDirectory)) return;

            var beatmapDirectory = "Songs";
            var configPath = Path.Combine(baseDirectory, $"osu!.{Environment.UserName}.cfg");

            if (File.Exists(configPath))
            {
                try
                {
                    using var sr = new StreamReader(configPath);
                    using var lineReader = new EphemeralLineReader(sr);
                    while (lineReader.ReadLine() is { } memory)
                    {
                        var span = memory.Span.Trim();
                        if (span.StartsWith('#')) continue;
                        if (span.IsEmpty) continue;

                        var commentIndex = span.IndexOf('#');
                        var validSpan = commentIndex == -1 ? span : span.Slice(0, commentIndex).TrimEnd();

                        var splitterIndex = span.IndexOf('=');
                        if (splitterIndex == -1) continue;

                        var key = validSpan.Slice(0, splitterIndex).TrimEnd();
                        var value = validSpan.Slice(splitterIndex + 1).TrimStart();

                        if (key.Equals("BeatmapDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            beatmapDirectory = value.ToString();
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to read osu! configuration file");
                }
            }
            else
            {
                _logger.LogWarning("osu! configuration file not found at {ConfigPath}", configPath);
            }

            _songsDirectory = Path.IsPathRooted(beatmapDirectory)
                ? beatmapDirectory
                : Path.Combine(baseDirectory, beatmapDirectory);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting osu! main module path");
            // Ignore exceptions when accessing MainModule
        }
    }

    private bool ReadGeneralData(MemoryReadObject memoryReadObject)
    {
        try
        {
            _memoryContext!.BeginUpdate();
            // Populate leaves a property untouched when the read fails. Never mix
            // a stale folder with a filename from another scan, or vice versa.
            _osuMemoryData.FolderName = _osuMemoryData.OsuFileName = string.Empty;
            _memoryContext.Populate(_osuMemoryData);

            memoryReadObject.PlayerName = _osuMemoryData.Username;
            memoryReadObject.Mods = (Mods)_osuMemoryData.Mods;
            PublishBeatmapAndStatus(_osuMemoryData, _songsDirectory);

            if (memoryReadObject.OsuStatus == OsuMemoryStatus.Playing)
            {
                memoryReadObject.IsReplay = _osuMemoryData.IsReplay;
                var score = _osuMemoryData.Score;

                if (_scoreProcessorValueDefinition != null &&
                    _memoryContext.TryGetValueDef<int>(_scoreProcessorValueDefinition, out var scoreProcessor) &&
                    scoreProcessor != 0 &&
                    _scoreV2ValueDefinition != null &&
                    _memoryContext.TryGetValueDef<int>(_scoreV2ValueDefinition, out var scoreV2) &&
                    scoreV2 > 0)
                {
                    score = scoreV2;
                }

                memoryReadObject.Score = score;
                memoryReadObject.Combo = _osuMemoryData.Combo;
            }
            else
            {
                memoryReadObject.Score = 0;
                memoryReadObject.Combo = 0;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading memory");
            CleanupProcess(memoryReadObject);
            return false;
        }
    }

    internal void PublishBeatmapAndStatus(OsuMemoryData data, string? songsDirectory)
    {
        var memory = MemoryReadObject;
        var status = (OsuMemoryStatus)data.RawStatus;
        var enteringPlay = status == OsuMemoryStatus.Playing && memory.OsuStatus != status;

        // Each setter publishes a snapshot. Exit gameplay before showing a menu map,
        // but publish the current map before starting a new round.
        if (!enteringPlay) memory.OsuStatus = status;

        if (songsDirectory != null && !string.IsNullOrWhiteSpace(data.FolderName) &&
            !string.IsNullOrWhiteSpace(data.OsuFileName))
        {
            if (_folderName != data.FolderName || memory.BeatmapIdentifier.Filename != data.OsuFileName)
            {
                var directory = Path.Combine(songsDirectory, data.FolderName);
                _folderName = data.FolderName;
                memory.BeatmapIdentifier = new BeatmapIdentifier(directory, data.OsuFileName);
            }
        }
        else if (enteringPlay)
        {
            // Wait for the first complete pair rather than playing the previous room's map.
            // A transient failure during an active round must not interrupt that round.
            _folderName = null;
            memory.BeatmapIdentifier = default;
        }

        if (enteringPlay) memory.OsuStatus = status;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadTiming(MemoryReadObject memoryReadObject)
    {
        if (_memoryContext != null && _memoryContext.TryGetValueDef<int>(_valueDefinition, out var audioTime))
        {
            memoryReadObject.PlayingTime = audioTime;
        }

        if (memoryReadObject.OsuStatus != OsuMemoryStatus.Playing)
        {
            memoryReadObject.Statistics = SyncStatistics.Empty;
            memoryReadObject.HitErrors = SyncHitErrors.Empty;
            return;
        }

        memoryReadObject.Statistics = new SyncStatistics(
            ReadStat(_hitGekiValueDefinition),
            ReadStat(_hit300ValueDefinition),
            ReadStat(_hitKatuValueDefinition),
            ReadStat(_hit100ValueDefinition),
            ReadStat(_hit50ValueDefinition),
            ReadStat(_hitMissValueDefinition));

        memoryReadObject.HitErrors = ReadHitErrors(memoryReadObject.HitErrors.Index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadStat(ValueDefinition? definition)
    {
        return _memoryContext != null && _memoryContext.TryGetValueDef<short>(definition, out var value)
            ? value
            : 0;
    }

    private SyncHitErrors ReadHitErrors(int lastIndex)
    {
        int safeLastIndex = Math.Max(0, lastIndex);

        if (_memoryContext == null || _sigScan == null || _comboValueDefinition == null)
        {
            return new SyncHitErrors(safeLastIndex, []);
        }

        var scoreBase = _memoryContext.ResolveBaseAddress(_comboValueDefinition);
        if (scoreBase == IntPtr.Zero)
        {
            return new SyncHitErrors(safeLastIndex, []);
        }

        if (!MemoryReadHelper.TryGetPointer(_sigScan, scoreBase + 0x38, out var hitErrorsListBase) ||
            hitErrorsListBase == IntPtr.Zero)
        {
            return new SyncHitErrors(safeLastIndex, []);
        }

        if (!MemoryReadHelper.TryGetPointer(_sigScan, hitErrorsListBase + 0x4, out var itemsBase) ||
            itemsBase == IntPtr.Zero)
        {
            return new SyncHitErrors(safeLastIndex, []);
        }

        if (!MemoryReadHelper.TryGetValue<int>(_sigScan, hitErrorsListBase + 0xc, out var size) ||
            size is < 0 or > 100_000)
        {
            return new SyncHitErrors(safeLastIndex, []);
        }

        if (safeLastIndex > size)
        {
            safeLastIndex = 0;
        }

        int count = size - safeLastIndex;
        if (count <= 0)
        {
            return new SyncHitErrors(size, []);
        }

        var errors = new int[count];
        int readCount = 0;
        int index = safeLastIndex;
        for (int i = safeLastIndex; i < size; i++)
        {
            if (!MemoryReadHelper.TryGetValue<int>(_sigScan, itemsBase + 0x8 + 0x4 * i, out var error))
            {
                break;
            }

            if (error is < -10_000 or > 10_000)
            {
                _logger.LogDebug("Strange value in hitErrors: {HitError}", error);
                break;
            }

            errors[readCount++] = error;
            index = i + 1;
        }

        if (readCount != errors.Length)
        {
            Array.Resize(ref errors, readCount);
        }

        return new SyncHitErrors(index, errors);
    }
}

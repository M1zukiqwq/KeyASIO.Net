using System.Diagnostics;
using KeyAsio.Core.Memory;
using KeyAsio.Core.Memory.Utils;
using KeyAsio.Plugins.Contracts.Sync;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Sync.Sources.Lazer;

/// <summary>
/// Background non-invasive memory scanner for 64-bit osu!lazer.
/// Runs one-time passive CoreCLR metadata bootstrap on process attach, then polls via pure 64-bit ReadProcessMemory
/// at <see cref="_timingInterval"/> (~500Hz during gameplay) and <see cref="_generalInterval"/> (~20Hz for screen/mod/beatmap/skin metadata).
/// </summary>
public sealed class LazerMemoryScan : IDisposable
{
    private readonly ILogger<LazerMemoryScan> _logger;

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Process? _process;
    private LazerMemoryReader? _reader;
    private volatile bool _processExited;

    private int _generalInterval = 50;
    private int _timingInterval = 2;

    private string? _lastExeDir;
    private string? _lastDataDir;
    private Guid _lastSkinId;
    private int _candidateId;
    private int _accessDeniedPid;
    private long _nextAccessDeniedLog;

    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;
    public bool IsConnected { get; private set; }
    public int CandidateId => Volatile.Read(ref _candidateId);
    public int AccessDeniedPid => Volatile.Read(ref _accessDeniedPid);
    public string? ExecutableDirectory { get; private set; }
    public string? DataDirectory { get; private set; }
    public Guid CurrentSkinId { get; private set; }

    internal event Action<bool>? ConnectionChanged;
    internal event Action<int, LazerLiveState>? StateUpdated;
    public event Action<string?, string?>? EnvironmentChanged;
    public event Action<Guid>? CurrentSkinIdChanged;

    public LazerMemoryScan(ILogger<LazerMemoryScan> logger)
    {
        _logger = logger;
    }

    public void ConfigureIntervals(int generalIntervalMs, int timingIntervalMs)
    {
        _generalInterval = Math.Max(10, generalIntervalMs);
        _timingInterval = Math.Max(1, timingIntervalMs);
    }

    public void Start()
    {
        if (IsRunning) return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _workerTask = Task.Factory.StartNew(
            () => RunLoop(token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;

        _cts.Cancel();
        if (_workerTask != null)
        {
            try
            {
                await _workerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while stopping osu!lazer memory scan.");
            }
        }

        _cts.Dispose();
        _cts = null;
        _workerTask = null;
        Volatile.Write(ref _candidateId, 0);
        Volatile.Write(ref _accessDeniedPid, 0);
        CleanupConnection();
    }

    private void RunLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!EnsureConnected(token))
            {
                WaitInterruptible(1000, token);
                continue;
            }

            RunConnectedLoop(token);
        }

        CleanupConnection();
    }

    private void RunConnectedLoop(CancellationToken token)
    {
        using var highPrecisionTimerScope = new HighPrecisionTimerScope();

        var sw = Stopwatch.StartNew();
        long nextGeneralScan = 0;
        long nextTimingScan = 0;

        while (!token.IsCancellationRequested && _process != null && _reader != null && !_processExited)
        {
            long now = sw.ElapsedMilliseconds;
            bool didWork = false;
            var reader = _reader;
            int pid = _process.Id;

            if (now >= nextGeneralScan)
            {
                if (HasProcessExited(_process) || !reader.ReadGeneralTick(token))
                {
                    _logger.LogInformation("Lost osu!lazer OsuGameDesktop anchor; reconnecting.");
                    CleanupConnection();
                    WaitInterruptible(500, token);
                    return;
                }

                PublishEnvironmentAndSkinChanges(reader.State);
                nextGeneralScan = now + _generalInterval;
                didWork = true;
            }

            bool isPlaying = reader.State.Status == OsuMemoryStatus.Playing;
            int effectiveTimingInterval = isPlaying ? _timingInterval : Math.Max(20, _generalInterval);

            if (now >= nextTimingScan)
            {
                if (!reader.ReadTimingTick(token))
                {
                    _logger.LogInformation("osu!lazer timing read failed; reconnecting.");
                    CleanupConnection();
                    WaitInterruptible(500, token);
                    return;
                }

                StateUpdated?.Invoke(pid, reader.State);
                nextTimingScan = now + effectiveTimingInterval;
                didWork = true;
            }

            if (!didWork)
            {
                long nextDue = Math.Min(nextGeneralScan, nextTimingScan);
                int sleepMs = (int)Math.Clamp(nextDue - sw.ElapsedMilliseconds, 1, 50);
                if (sleepMs > 2)
                {
                    WaitInterruptible(sleepMs, token);
                }
                else
                {
                    Thread.Sleep(sleepMs);
                }
            }
        }

        if (_processExited)
        {
            CleanupConnection();
        }
    }

    private bool EnsureConnected(CancellationToken token)
    {
        if (_process != null && _reader != null && !_processExited)
            return true;

        CleanupConnection();

        var proc = OsuProcessFilter.FindRunningLazerProcess(out var exeDir, out var candidateId, out var accessDenied);
        Volatile.Write(ref _candidateId, proc?.Id ?? candidateId);
        if (proc == null)
        {
            Volatile.Write(ref _accessDeniedPid, accessDenied ? candidateId : 0);
            if (accessDenied && candidateId != 0)
            {
                ReportAccessDenied(candidateId, null);
            }

            return false;
        }

        try
        {
            // Give a freshly launched osu!lazer process time to finish constructing OsuGameDesktop & ScreenStack.
            try
            {
                var uptime = DateTime.Now - proc.StartTime;
                if (uptime.TotalSeconds < 5)
                {
                    _logger.LogInformation(
                        "Detected newly launched osu!lazer (PID={Pid}, uptime {Uptime:F1}s); waiting for game initialization...",
                        proc.Id, uptime.TotalSeconds);
                    WaitInterruptible(3000, token);
                    if (token.IsCancellationRequested || proc.HasExited)
                    {
                        proc.Dispose();
                        return false;
                    }
                }
            }
            catch
            {
                // Ignore StartTime access issues.
            }

            var (schema, anchor, elapsed) = LazerBootstrapper.Bootstrap(proc.Id, token);
            var reader = new LazerMemoryReader(proc.Id, schema, anchor);

            // Seed initial state synchronously before exposing connection so the first snapshot is complete.
            if (!reader.ReadGeneralTick(token) || !reader.ReadTimingTick(token))
            {
                reader.Dispose();
                proc.Dispose();
                return false;
            }

            try
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += OnProcessExited;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                proc.Exited -= OnProcessExited;
                _logger.LogDebug(ex, "Could not subscribe to osu!lazer exit event; relying on read ticks.");
            }
            _processExited = false;

            _process = proc;
            _reader = reader;
            ExecutableDirectory = exeDir;
            DataDirectory = reader.State.LazerDataDir;
            Volatile.Write(ref _accessDeniedPid, 0);

            _logger.LogInformation(
                "Attached to osu!lazer non-invasively (PID={Pid}, bootstrap={ElapsedMs:F1}ms, screens={Screens}, mods={Mods}, dataDir={DataDir}).",
                proc.Id, elapsed.TotalMilliseconds, schema.ScreensByMT.Count, schema.ModsByMT.Count, DataDirectory);

            StateUpdated?.Invoke(proc.Id, reader.State);
            IsConnected = true;
            ConnectionChanged?.Invoke(true);
            PublishEnvironmentAndSkinChanges(reader.State);
            return true;
        }
        catch (OperationCanceledException)
        {
            proc.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            if (ProcessIntegrityDiagnostics.IsAccessDeniedException(ex))
            {
                Volatile.Write(ref _accessDeniedPid, proc.Id);
                ReportAccessDenied(proc.Id, ex);
            }
            else
            {
                Volatile.Write(ref _accessDeniedPid, 0);
                _logger.LogDebug(ex, "osu!lazer metadata bootstrap not ready yet (PID={Pid}); will retry.", proc.Id);
            }

            proc.Dispose();
            return false;
        }
    }

    private void ReportAccessDenied(int pid, Exception? ex)
    {
        var now = Environment.TickCount64;
        if (now < _nextAccessDeniedLog) return;
        _nextAccessDeniedLog = now + 15000;
        if (ex != null)
        {
            _logger.LogWarning(
                ex,
                "Access denied while attaching to osu!lazer PID {Pid}. KeyASIO may be running at Low integrity or osu! may be running as Administrator.",
                pid);
        }
        else
        {
            _logger.LogWarning(
                "Access denied while inspecting osu!lazer PID {Pid}. KeyASIO may be running at Low integrity or osu! may be running as Administrator.",
                pid);
        }
    }

    private void PublishEnvironmentAndSkinChanges(LazerLiveState state)
    {
        var exeDir = ExecutableDirectory;
        var dataDir = state.LazerDataDir;
        if (!string.Equals(exeDir, _lastExeDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(dataDir, _lastDataDir, StringComparison.OrdinalIgnoreCase))
        {
            _lastExeDir = exeDir;
            _lastDataDir = dataDir;
            DataDirectory = dataDir;
            EnvironmentChanged?.Invoke(exeDir, dataDir);
        }

        if (state.CurrentSkinId != Guid.Empty && state.CurrentSkinId != _lastSkinId)
        {
            _lastSkinId = state.CurrentSkinId;
            CurrentSkinId = state.CurrentSkinId;
            CurrentSkinIdChanged?.Invoke(state.CurrentSkinId);
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        _processExited = true;
    }

    private void CleanupConnection()
    {
        bool wasConnected = IsConnected;

        if (_reader != null)
        {
            _reader.Dispose();
            _reader = null;
        }

        if (_process != null)
        {
            try
            {
                _process.Exited -= OnProcessExited;
            }
            catch
            {
            }

            _process.Dispose();
            _process = null;
        }

        _processExited = false;
        ExecutableDirectory = null;
        DataDirectory = null;
        CurrentSkinId = Guid.Empty;
        _lastExeDir = null;
        _lastDataDir = null;
        _lastSkinId = Guid.Empty;

        if (wasConnected)
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(false);
            _logger.LogInformation("Detached from osu!lazer process.");
        }
    }

    private static bool HasProcessExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void WaitInterruptible(int milliseconds, CancellationToken token)
    {
        try
        {
            token.WaitHandle.WaitOne(milliseconds);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        Volatile.Write(ref _candidateId, 0);
        Volatile.Write(ref _accessDeniedPid, 0);
        CleanupConnection();
        _cts?.Dispose();
        _cts = null;
    }
}

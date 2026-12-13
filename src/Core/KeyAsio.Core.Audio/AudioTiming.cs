using System.Buffers;
using System.Diagnostics;

namespace KeyAsio.Core.Audio;

/// <summary>One writer on the ASIO callback. Readers compute percentiles off the audio thread.</summary>
public sealed class AudioTiming
{
    private readonly long _period;
    private readonly History _render = new(4096);
    private readonly History _dispatch = new(256);
    private readonly History _wait = new(256);
    private readonly History _keyToFill = new(256);
    private long _started, _keyDown, _queued, _mixed;
    private long _overruns;

    internal AudioTiming(int frames, int sampleRate)
    {
        _period = (long)Math.Ceiling((double)frames * Stopwatch.Frequency / sampleRate);
    }

    internal void BeginBlock()
    {
        _started = Stopwatch.GetTimestamp();
        _keyDown = 0;
    }

    internal void OnInput(long keyDown, long queued)
    {
        // A single press may trigger several layers. Sample the oldest press in the block.
        if (keyDown == 0 || (_keyDown != 0 && keyDown >= _keyDown)) return;
        _keyDown = keyDown;
        _queued = queued;
        _mixed = Stopwatch.GetTimestamp();
    }

    internal void ClearInputs() => _keyDown = 0;

    internal void Reset()
    {
        _render.Reset();
        _dispatch.Reset();
        _wait.Reset();
        _keyToFill.Reset();
        _overruns = _keyDown = 0;
    }

    internal void EndBlock()
    {
        long end = Stopwatch.GetTimestamp();
        long elapsed = end - _started;
        _render.Add(elapsed);
        if (elapsed >= _period) Interlocked.Increment(ref _overruns);
        if (_keyDown == 0) return;
        _dispatch.Add(_queued - _keyDown);
        _wait.Add(_mixed - _queued);
        _keyToFill.Add(end - _keyDown);
    }

    public readonly record struct Snapshot(double RenderP99Us, double RenderP999Us, long Overruns,
        double DispatchP99Ms, double QueueP99Ms, double KeyToFillP99Ms, int SampledHits);

    public Snapshot Read()
    {
        const double microseconds = 1e6;
        var scratch = ArrayPool<long>.Shared.Rent(_render.Capacity);
        try
        {
            int n = _render.CopySorted(scratch);
            var p99 = Percentile(scratch, n, .99) * microseconds;
            var p999 = Percentile(scratch, n, .999) * microseconds;
            var dispatch = Percentile(scratch, _dispatch.CopySorted(scratch), .99) * 1000;
            var wait = Percentile(scratch, _wait.CopySorted(scratch), .99) * 1000;
            int hits = _keyToFill.CopySorted(scratch);
            var total = Percentile(scratch, hits, .99) * 1000;
            return new Snapshot(p99, p999, Interlocked.Read(ref _overruns), dispatch, wait, total, hits);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(scratch);
        }
    }

    private static double Percentile(long[] values, int count, double percentile) =>
        count == 0 ? 0 : (double)values[(int)Math.Ceiling(count * percentile) - 1] / Stopwatch.Frequency;

    // Each slot is an independent atomic measurement. Reading during wraparound can
    // include a newer sample, without blocking the writer or exposing a torn value.
    private sealed class History(int capacity)
    {
        private readonly long[] _ticks = new long[capacity];
        private int _next;
        private int _count;
        internal int Capacity => _ticks.Length;

        internal void Reset() => _count = _next = 0;

        internal void Add(long value)
        {
            Volatile.Write(ref _ticks[_next], value);
            if (++_next == Capacity) _next = 0;
            if (_count < Capacity) Volatile.Write(ref _count, _count + 1);
        }

        internal int CopySorted(long[] destination)
        {
            int count = Volatile.Read(ref _count);
            for (int i = 0; i < count; i++) destination[i] = Volatile.Read(ref _ticks[i]);
            Array.Sort(destination, 0, count);
            return count;
        }
    }
}

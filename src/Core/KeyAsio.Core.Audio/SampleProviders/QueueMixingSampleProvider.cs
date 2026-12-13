using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics.Tensors;
using KeyAsio.Core.Audio.Utils;
using NAudio.Utils;
using NAudio.Wave;

namespace KeyAsio.Core.Audio.SampleProviders;

public sealed class QueueMixingSampleProvider : IMixingSampleProvider, IDisposable
{
    private readonly record struct PendingOperation(PendingOperationType Type, ISampleProvider? Source,
        long KeyDown = 0, long Queued = 0);
    private enum PendingOperationType { Add, Remove, Clear }

    /// <summary>
    /// 一个特殊的返回值，表示该 Provider 虽然没有数据，但仍需保持在混合器中（不被移除）。
    /// </summary>
    public const int SignalKeepAlive = -0x1BF52;

    private const int MaxInputs = 1024;

    private readonly List<ISampleProvider> _sources = new(64);
    private readonly ConcurrentQueue<PendingOperation> _pendingOperations = new();

    private int _estimatedSourceCount;

    private float[] _mixerBuffer = new float[1024];
    private bool _isDisposed;

    public QueueMixingSampleProvider(WaveFormat waveFormat)
    {
        ArgumentNullException.ThrowIfNull(waveFormat);
        if (waveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            throw new ArgumentException("Mixer wave format must be IEEE float");
        WaveFormat = waveFormat;
    }

    public QueueMixingSampleProvider(IEnumerable<ISampleProvider> sources)
    {
        _sources = new List<ISampleProvider>();
        ISampleProvider? firstSource = null;
        foreach (var mixerInput in sources)
        {
            if (firstSource == null)
            {
                WaveFormat = mixerInput.WaveFormat
                             ?? throw new InvalidOperationException("Mixer input wave format is not initialized.");
                firstSource = mixerInput;
            }
            else
            {
                EnsureWaveFormat(mixerInput);
            }

            _sources.Add(mixerInput);
        }

        if (firstSource == null) throw new ArgumentException("Must provide at least one input");
        _estimatedSourceCount = _sources.Count;
    }

    public WaveFormat WaveFormat { get; private set; } = null!;

    public bool ReadFully { get; set; }
    public bool WantsKeep { get; set; }
    internal AudioTiming? Timing { get; set; }

    internal void Prepare(int samples)
    {
        _mixerBuffer = BufferHelpers.Ensure(_mixerBuffer, samples);
        _sources.EnsureCapacity(MaxInputs);
    }

    public void AddMixerInput(ISampleProvider mixerInput) => AddMixerInput(mixerInput, 0);

    internal void AddMixerInput(ISampleProvider mixerInput, long keyDown)
    {
        ArgumentNullException.ThrowIfNull(mixerInput);
        if (_isDisposed) return;

        EnsureWaveFormat(mixerInput);

        var currentCount = Interlocked.Increment(ref _estimatedSourceCount);
        if (currentCount > MaxInputs)
        {
            Interlocked.Decrement(ref _estimatedSourceCount);
            throw new InvalidOperationException("Too many mixer inputs");
        }

        long queued = keyDown == 0 ? 0 : Stopwatch.GetTimestamp();
        _pendingOperations.Enqueue(new PendingOperation(PendingOperationType.Add, mixerInput, keyDown, queued));
    }

    public void RemoveMixerInput(ISampleProvider mixerInput)
    {
        _pendingOperations.Enqueue(new PendingOperation(PendingOperationType.Remove, mixerInput));
    }

    public void RemoveAllMixerInputs()
    {
        // Keep the boundary between old and new inputs even if a hit arrives before the next Read.
        _pendingOperations.Enqueue(new PendingOperation(PendingOperationType.Clear, null));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        ProcessPendingChanges();

        if (_sources.Count == 0)
        {
            if (WantsKeep) return SignalKeepAlive;

            if (ReadFully)
            {
                buffer.AsSpan(offset, count).Clear();
                return count;
            }

            return 0;
        }

        var maxSamplesRead = 0;

        _mixerBuffer = BufferHelpers.Ensure(_mixerBuffer, count);

        var outSpan = buffer.AsSpan(offset, count);
        outSpan.Clear();

        for (var index = _sources.Count - 1; index >= 0; index--)
        {
            var source = _sources[index];

            int samplesRead;
            if (source is CachedEffect effect)
            {
                samplesRead = effect.MixInto(outSpan);
            }
            else
            {
                samplesRead = source.Read(_mixerBuffer, 0, count);
                if (samplesRead > 0)
                {
                    var dst = outSpan[..samplesRead];
                    TensorPrimitives.Add(dst, _mixerBuffer.AsSpan(0, samplesRead), dst);
                }
            }

            maxSamplesRead = Math.Max(maxSamplesRead, samplesRead);
            if (samplesRead == SignalKeepAlive) continue;

            if (samplesRead < count)
            {
                RemoveSourceAt(index);
                AudioRecycling.QueueForRecycle(source);
            }
        }

        return ReadFully ? count : maxSamplesRead;
    }

    private void ProcessPendingChanges()
    {
        while (_pendingOperations.TryDequeue(out var op))
        {
            switch (op.Type)
            {
                case PendingOperationType.Clear:
                    Timing?.ClearInputs();
                    foreach (var source in _sources)
                        AudioRecycling.QueueForRecycle(source);
                    Interlocked.Add(ref _estimatedSourceCount, -_sources.Count);
                    _sources.Clear();
                    break;
                case PendingOperationType.Add:
                    if (_sources.Count < MaxInputs)
                    {
                        _sources.Add(op.Source!);
                        if (op.KeyDown != 0) Timing?.OnInput(op.KeyDown, op.Queued);
                    }
                    else
                    {
                        AudioRecycling.QueueForRecycle(op.Source!);
                        Interlocked.Decrement(ref _estimatedSourceCount);
                    }

                    break;
                case PendingOperationType.Remove:
                    if (_sources.Remove(op.Source!))
                    {
                        AudioRecycling.QueueForRecycle(op.Source!);
                        Interlocked.Decrement(ref _estimatedSourceCount);
                    }

                    break;
            }
        }
    }

    private void EnsureWaveFormat(ISampleProvider mixerInput)
    {
        var mixerFormat = WaveFormat
                          ?? throw new InvalidOperationException("Mixer wave format is not initialized.");
        var inputFormat = mixerInput.WaveFormat
                          ?? throw new InvalidOperationException("Mixer input wave format is not initialized.");

        if (mixerFormat.SampleRate != inputFormat.SampleRate ||
            mixerFormat.Channels != inputFormat.Channels)
        {
            throw new ArgumentException("All mixer inputs must have the same WaveFormat");
        }
    }

    private void RemoveSourceAt(int index)
    {
        var lastIndex = _sources.Count - 1;
        if (index < lastIndex)
        {
            _sources[index] = _sources[lastIndex];
        }

        _sources.RemoveAt(lastIndex);
        Interlocked.Decrement(ref _estimatedSourceCount);
    }

    public void Dispose()
    {
        _isDisposed = true;
        RemoveAllMixerInputs();
    }
}

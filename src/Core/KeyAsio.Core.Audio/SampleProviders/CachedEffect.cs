using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.Utils;
using NAudio.Wave;

namespace KeyAsio.Core.Audio.SampleProviders;

/// <summary>A one-shot stereo voice. Once enqueued only the render thread advances the cursor.</summary>
internal sealed class CachedEffect : ISampleProvider
{
    // Several input threads can rent voices. Return must never wait, allocate a queue
    // segment or wake the background recycler on the ASIO thread.
    private static readonly CachedEffect?[] s_pool = CreatePool();
    private CachedAudio? _audio;
    private int _position;
    private float _scale, _balance;
    public WaveFormat WaveFormat { get; private set; } = null!;

    private static CachedEffect?[] CreatePool()
    {
        var slots = new CachedEffect?[64];
        for (int i = 0; i < slots.Length; i++) slots[i] = new CachedEffect();
        return slots;
    }

    private static CachedEffect Take()
    {
        foreach (ref var slot in s_pool.AsSpan())
        {
            if (Volatile.Read(ref slot) != null && Interlocked.Exchange(ref slot, null) is { } voice)
                return voice;
        }
        // Only input threads may allocate overflow voices. Never refuse a hit if the pool is empty.
        return new CachedEffect();
    }

    internal static CachedEffect Rent(CachedAudio audio, WaveFormat format, float volume, float balance)
    {
        var voice = Take();
        voice._audio = audio;
        voice.WaveFormat = format;
        // Match the tolerance of EnhancedVolumeSampleProvider and ProfessionalBalanceProvider.
        voice._scale = (Math.Abs(volume - 1f) <= 0.001f ? 1f : volume) / 32768f;
        voice._balance = Math.Abs(balance) < 0.0001f ? 0f : Math.Clamp(balance, -1f, 1f);
        return voice;
    }

    internal void Return()
    {
        _audio = null;
        _position = 0;
        foreach (ref var slot in s_pool.AsSpan())
        {
            if (Volatile.Read(ref slot) == null && Interlocked.CompareExchange(ref slot, this, null) == null)
                return;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var target = buffer.AsSpan(offset, count);
        target.Clear();
        return MixInto(target);
    }

    internal unsafe int MixInto(Span<float> destination)
    {
        var audio = _audio!;
        if (!audio.TryAcquirePointer(out var data)) return 0;
        try
        {
            if (data == null) return 0;
            var samples = new ReadOnlySpan<short>(data, audio.Length / sizeof(short) & ~1);
            int count = Math.Min(samples.Length - _position, destination.Length);
            if (count <= 0) return 0;

            Mix(samples, _position, destination[..count], _scale, _balance);
            _position += count;
            return count;
        }
        finally
        {
            audio.ReleasePointer();
        }
    }

    // Convert, apply gain and ProMixFocus, and add to the bus without an intermediate float buffer.
    private static void Mix(ReadOnlySpan<short> samples, int start, Span<float> target, float scale, float pan)
    {
        float left = 1f - pan * 0.5f, right = 1f + pan * 0.5f, side = 1f - Math.Abs(pan);
        int i = 0;
        if ((start & 1) != 0 && !target.IsEmpty)
        {
            target[0] += MixSingle(samples, start, scale, right, side, pan);
            i++;
        }

        if (Vector256.IsHardwareAccelerated)
        {
            var gains = Vector256.Create(left, right, left, right, left, right, left, right);
            if (Vector512.IsHardwareAccelerated && SimdAudioConverter.EnableAvx512 &&
                ProfessionalBalanceProvider.EnableAvx512)
            {
                var gain512 = Vector512.Create(gains, gains);
                for (; i <= target.Length - 32; i += 32)
                {
                    var (lo, hi) = Vector512.Widen(Vector512.LoadUnsafe(in samples[start + i]));
                    Add512(Vector512.ConvertToSingle(lo) * scale, ref target[i], gain512, side, pan);
                    Add512(Vector512.ConvertToSingle(hi) * scale, ref target[i + 16], gain512, side, pan);
                }
            }

            for (; i <= target.Length - 16; i += 16)
            {
                var (lo, hi) = Vector256.Widen(Vector256.LoadUnsafe(in samples[start + i]));
                Add256(Vector256.ConvertToSingle(lo) * scale, ref target[i], gains, side, pan);
                Add256(Vector256.ConvertToSingle(hi) * scale, ref target[i + 8], gains, side, pan);
            }
        }

        for (; i < target.Length; i++)
        {
            int index = start + i;
            target[i] += MixSingle(samples, index, scale, (index & 1) == 0 ? left : right, side, pan);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float MixSingle(ReadOnlySpan<short> samples, int index, float scale, float gain, float side, float pan)
    {
        float sample = samples[index] * scale;
        if (pan == 0) return sample;
        float other = samples[index ^ 1] * scale;
        return (sample + other) * 0.5f * gain + (sample - other) * 0.5f * side;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add256(Vector256<float> value, ref float target, Vector256<float> gains, float side, float pan)
    {
        if (pan != 0)
        {
            var other = Vector256.Shuffle(value, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6));
            value = (value + other) * 0.5f * gains + (value - other) * 0.5f * side;
        }
        (Vector256.LoadUnsafe(ref target) + value).StoreUnsafe(ref target);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add512(Vector512<float> value, ref float target, Vector512<float> gains, float side, float pan)
    {
        if (pan != 0)
        {
            var other = Vector512.Shuffle(value, Vector512.Create(1, 0, 3, 2, 5, 4, 7, 6, 9, 8, 11, 10, 13, 12, 15, 14));
            value = (value + other) * 0.5f * gains + (value - other) * 0.5f * side;
        }
        (Vector512.LoadUnsafe(ref target) + value).StoreUnsafe(ref target);
    }
}

using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.SampleProviders.Limiters;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Core.Audio.Wave;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Asio.SampleConverters;
using NAudio.Wave;
using NAudio.Wave.Asio;

namespace SimdBenchmarks;

/// <summary>Run from repository root with --asio [seed] [--cold]. No device is opened.</summary>
[SupportedOSPlatform("windows")]
internal static class AsioLatencyProbe
{
    private const int Rate = 48000;
    private const int Count = 30000;

    internal static void Run(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var cache = new AudioCacheManager(NullLogger<AudioCacheManager>.Instance);
        var loaded = cache.GetOrCreateOrEmptyFromFileAsync("tests/AudioTests/files/normal-hitnormal.wav",
            new WaveFormat(Rate, 16, 2)).GetAwaiter().GetResult();
        using var sound = loaded.CachedAudio ?? throw new InvalidOperationException("No test sound");
        var random = new Random(args.Length > 1 && int.TryParse(args[1], out int seed) ? seed : 0);
        bool warm = Array.IndexOf(args, "--cold") < 0;

        Console.WriteLine("frames,voices,mode,first_queue_us,first_block_us,tail_block_us,p50_us,p99_us,p999_us,max_us,render_bytes");
        // Run the same first-hit case in each process, then alternate the order of the pairs.
        Measure(sound, 64, 1, true, warm);
        foreach (int frames in new[] { 32, 64, 128 })
        foreach (int voices in new[] { 1, 8, 32 })
        {
            bool first = random.Next(2) == 0;
            Measure(sound, frames, voices, first, warm);
            Measure(sound, frames, voices, !first, warm);
        }
    }

    private static unsafe void Measure(CachedAudio sound, int frames, int voices, bool fused, bool warm)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
        var timing = new AudioTiming(frames, Rate);
        using var effects = new QueueMixingSampleProvider(format) { ReadFully = true, WantsKeep = true, Timing = timing };
        using var music = new QueueMixingSampleProvider(format) { ReadFully = true, WantsKeep = true };
        using var root = new QueueMixingSampleProvider(format) { ReadFully = true };
        root.AddMixerInput(new EnhancedVolumeSampleProvider(effects));
        root.AddMixerInput(new EnhancedVolumeSampleProvider(music));
        var main = new EnhancedVolumeSampleProvider(root) { Volume = 0.5f };
        var source = new PerfSampleToWaveProvider(new DynamicLimiterProvider(main, LimiterType.Peak));
        var buffer = new byte[frames * 2 * sizeof(float)];
        AsioFillBufferCallback render = AsioPlayback.WithTiming((_, output) =>
        {
            source.Read(buffer, 0, buffer.Length);
            fixed (byte* input = buffer)
                FloatToIntSampleConverter.Instance.Convert2Channels((nint)input, output, frames);
        }, timing);
        if (warm) AudioWarmup.Run(source, LimiterType.Peak, frames, render, timing);
        long[] elapsed = new long[Count];
        int blocks = sound.Length / sound.WaveFormat.BlockAlign / frames;
        if (blocks < 2) throw new InvalidOperationException("Test sound too short");
        long allocated = 0, firstQueue = 0, firstBlock = 0, tail = 0;
        int measured = 0;
        fixed (int* output = new int[frames * 2])
        {
            nint[] channels = [(nint)output, (nint)(output + frames)];
            for (int i = 0; i < 5000; i++) render([], channels);
            for (int batch = 0; measured < Count; batch++)
            {
                long start = Stopwatch.GetTimestamp();
                for (int j = 0; j < voices; j++)
                {
                    float balance = j % 2 == 0 ? -0.15f : 0.15f;
                    if (fused)
                        effects.AddCachedEffect(sound, 0.85f, balance, BalanceMode.ProMixFocus, start);
                    else
                    {
                        var pcm = RecyclableSampleProviderFactory.RentCacheProvider(sound);
                        var gain = RecyclableSampleProviderFactory.RentVolumeProvider(pcm, 0.85f);
                        var pan = RecyclableSampleProviderFactory.RentBalanceProvider(gain, balance, BalanceMode.ProMixFocus);
                        effects.AddEffect(pan, start);
                    }
                }
                long queued = Stopwatch.GetTimestamp();
                render([], channels);
                if (batch == 0)
                {
                    firstBlock = Stopwatch.GetTimestamp() - queued;
                    firstQueue = queued - start;
                }
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 1; i < blocks; i++)
                {
                    long t = Stopwatch.GetTimestamp();
                    render([], channels);
                    long delta = Stopwatch.GetTimestamp() - t;
                    if (batch >= 5 && measured < Count) elapsed[measured++] = delta;
                }
                if (batch >= 5) allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                long last = Stopwatch.GetTimestamp();
                render([], channels);
                if (batch == 0) tail = Stopwatch.GetTimestamp() - last;
            }
        }

        Array.Sort(elapsed);
        double us = 1e6 / Stopwatch.Frequency;
        string mode = fused ? "fused" : "chain";
        Console.WriteLine($"{frames},{voices},{mode},{firstQueue * us:F1},{firstBlock * us:F1},{tail * us:F1}," +
            $"{elapsed[Count / 2] * us:F1},{elapsed[Count * 99 / 100] * us:F1}," +
            $"{elapsed[Count * 999 / 1000] * us:F1},{elapsed[^1] * us:F1},{allocated}");
    }
}

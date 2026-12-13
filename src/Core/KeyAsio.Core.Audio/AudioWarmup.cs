using System.Diagnostics;
using System.Runtime.Versioning;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.SampleProviders.Limiters;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Core.Audio.Wave;
using NAudio.Wave;
using NAudio.Wave.Asio;

namespace KeyAsio.Core.Audio;

internal static class AudioWarmup
{
    // Only call after Init and before Play. Render into scratch storage so no queued
    // live sounds are consumed and no limiter state or synthetic hits reach the player.
    [SupportedOSPlatform("windows")]
    internal static unsafe void Run(PerfSampleToWaveProvider output, LimiterType limiter,
        int frames, AsioFillBufferCallback render, AudioTiming timing)
    {
        var format = output.WaveFormat;
        if (format.Channels != 2 || frames <= 0) return;

        using var effects = new QueueMixingSampleProvider(format)
        {
            ReadFully = true,
            WantsKeep = true,
            Timing = timing
        };
        using var root = new QueueMixingSampleProvider(format) { ReadFully = true };
        root.AddMixerInput(new EnhancedVolumeSampleProvider(effects) { Volume = 0.8f });
        var temporary = new DynamicLimiterProvider(root, limiter);
        var pcmFormat = new WaveFormat(format.SampleRate, 16, 2);
        // Include both the narrower SIMD remainder and the scalar stereo tail.
        int tailFrames = Math.Min(frames - 1, 25);
        int length = checked((frames + tailFrames) * pcmFormat.BlockAlign);
        using var pcm = new CachedAudio("warmup", UnmanagedByteMemoryOwner.Allocate(length), length, pcmFormat);
        if (pcm.TryAcquireSpan(out var bytes))
        {
            bytes.Fill(0x18);
            pcm.ReleaseSpan();
        }

        effects.AddCachedEffect(pcm, 0.8f, 0.25f, BalanceMode.ProMixFocus, Stopwatch.GetTimestamp());
        effects.AddCachedEffect(pcm, 0.8f, -0.25f, BalanceMode.ConstantPower);
        var scratch = new int[checked(2 * frames)];
        var live = output.SetSourceBeforePlayback(temporary);
        try
        {
            fixed (int* p = scratch)
            {
                nint[] channels = [(nint)p, (nint)(p + frames)];
                // Fill, partial tail (including the first recycle), then silence.
                for (int i = 0; i < 3; i++) render([], channels);
            }
        }
        finally
        {
            output.SetSourceBeforePlayback(live);
            timing.Reset();
        }
    }
}

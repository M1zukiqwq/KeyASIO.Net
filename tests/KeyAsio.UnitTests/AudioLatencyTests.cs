using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.Caching;
using KeyAsio.Core.Audio.SampleProviders;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.SampleProviders.Limiters;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Core.Audio.Wave;
using NAudio.Wave;
using NAudio.Wave.Asio;

namespace KeyAsio.UnitTests;

public sealed class AudioLatencyTests
{
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    private static CachedAudio CreateSound(int frames)
    {
        var owner = UnmanagedByteMemoryOwner.Allocate(frames * 4);
        var pcm = MemoryMarshal.Cast<byte, short>(owner.Memory.Span);
        for (int i = 0; i < pcm.Length; i++) pcm[i] = unchecked((short)(i * 23497 - 32768));
        return new CachedAudio("test", owner, frames * 4, new WaveFormat(48000, 16, 2));
    }

    [Theory]
    [InlineData(32, 1024, -1, 0, 128)]
    [InlineData(32, 1024, -1, 32, 32)]
    [InlineData(32, 1024, -1, 1024, 1024)]
    [InlineData(32, 1024, -1, 33, 128)]
    [InlineData(32, 1024, -1, 16, 128)]
    [InlineData(32, 1024, -1, 2048, 128)]
    [InlineData(128, 128, 0, 64, 128)]
    [InlineData(32, 256, 16, 48, 48)]
    [InlineData(32, 256, 16, 51, 128)]
    [SupportedOSPlatform("windows")]
    public void BufferMustRespectDriverCapabilities(int min, int max, int step, int requested, int expected)
    {
        var caps = new AsioDriverCapability
        {
            BufferMinSize = min, BufferMaxSize = max, BufferGranularity = step, BufferPreferredSize = 128
        };
        Assert.Equal(expected, AsioPlayback.SelectFrames(caps, requested));
    }

    [Theory]
    [InlineData(48000, 192, 4)]
    [InlineData(44100, 441, 10)]
    [InlineData(48000, -1, 0)]
    [SupportedOSPlatform("windows")]
    public void DriverLatencyAndBufferSizeAreSeparate(int rate, int latencySamples, double expectedMs)
    {
        var settings = new DeviceDescription { ForceASIOBufferSize = 63 };
        var active = AsioPlayback.Describe(settings, 64, latencySamples, rate);
        Assert.Equal(63, active.ForceASIOBufferSize);
        Assert.Equal(64, active.AsioBufferFrames);
        Assert.Equal(latencySamples, active.AsioActualSamples);
        Assert.Equal(expectedMs, active.AsioLatencyMs);
    }

    [Theory]
    [InlineData(BalanceMode.ProMixFocus, 0f, 1f)]
    [InlineData(BalanceMode.ProMixFocus, 1f, 0.85f)]
    [InlineData(BalanceMode.ProMixFocus, -1f, 1.25f)]
    [InlineData(BalanceMode.ProMixFocus, -0.28f, 0.67f)]
    [InlineData(BalanceMode.ProMixFocus, 0.39f, 0.9999f)]
    [InlineData(BalanceMode.ProMixFocus, 0.00001f, 1.5f)]
    [InlineData(BalanceMode.ProMixFocus, 1.5f, 0f)]
    [InlineData(BalanceMode.Off, 0.95f, 0.72f)]
    [InlineData(BalanceMode.LinearStereoPan, 0.37f, 1.1f)]
    [InlineData(BalanceMode.ConstantPower, -0.31f, 0.68f)]
    public void OneShotMatchesOriginalChainIncludingPartialTail(BalanceMode mode, float balance, float volume)
    {
        using var audio = CreateSound(267);
        using var mixer = new QueueMixingSampleProvider(Format);
        mixer.AddCachedEffect(audio, volume, balance, mode);
        mixer.AddCachedEffect(audio, volume, balance, mode);

        var reference = new ProfessionalBalanceProvider(
            new EnhancedVolumeSampleProvider(new CachedAudioProvider(audio)) { Volume = volume }, mode)
            { Balance = balance };
        var expected = new float[256];
        var actual = new float[260];
        foreach (int count in new[] { 64, 128, 2, 30, 256, 128, 64 })
        {
            Array.Fill(actual, 42f);
            int read = reference.Read(expected, 0, count);
            Assert.Equal(read, mixer.Read(actual, 2, count));
            for (int i = 0; i < read; i++)
                Assert.InRange(Math.Abs(actual[i + 2] - 2 * expected[i]), 0f, 0.000001f);
            Assert.Equal(42f, actual[1]);
            Assert.Equal(42f, actual[2 + count]);
        }
    }

    [Fact]
    public void StereoVoiceHandlesOddReadsAndDisposal()
    {
        using var sound = CreateSound(67);
        var effect = CachedEffect.Rent(sound, Format, 0.85f, -0.6f);
        var reference = new ProfessionalBalanceProvider(new EnhancedVolumeSampleProvider(
            new CachedAudioProvider(sound)) { Volume = 0.85f }) { Balance = -0.6f };
        var expected = new float[134];
        var actual = new float[134];
        reference.Read(expected, 0, 134);
        Assert.Equal(1, effect.Read(actual, 0, 1));
        Assert.Equal(133, effect.Read(actual, 1, 133));
        for (int i = 0; i < 134; i++) Assert.Equal(expected[i], actual[i], 6);
        var pending = CachedEffect.Rent(sound, Format, 1, 0);
        sound.Dispose();
        Assert.Equal(0, pending.MixInto(actual));
    }

    [Fact]
    public void ConcurrentTriggersBeyondPoolCapacityPlayEveryVoiceAndReuseSafely()
    {
        using var sound = CreateSound(5);
        using var mixer = new QueueMixingSampleProvider(Format);
        mixer.Prepare(128);
        var target = new float[128];
        for (int pass = 0; pass < 10; pass++)
        {
            // Additional voices may allocate on the producers. They must never be dropped.
            Parallel.For(0, 96, _ => mixer.AddCachedEffect(sound, 0.5f, 0, BalanceMode.ProMixFocus));
            Assert.Equal(10, mixer.Read(target, 0, target.Length));
            Assert.Equal(-48f, target[0]);
            Assert.Equal(0, mixer.Read(target, 0, target.Length));
        }
    }

    [Fact]
    public void OneShotRetirementDoesNotAllocateOnTheMixerThread()
    {
        using var sound = CreateSound(25);
        using var mixer = new QueueMixingSampleProvider(Format);
        var target = new float[128];
        mixer.AddCachedEffect(sound, 0.8f, 0.25f, BalanceMode.ProMixFocus);
        mixer.Read(target, 0, target.Length);

        mixer.AddCachedEffect(sound, 0.8f, 0.25f, BalanceMode.ProMixFocus);
        long start = GC.GetAllocatedBytesForCurrentThread();
        int count = mixer.Read(target, 0, target.Length);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(50, count);
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void TimingsCoalesceLayersAndDiscardClearedHits()
    {
        using var sound = CreateSound(3);
        var timing = new AudioTiming(32, 48000);
        using var mixer = new QueueMixingSampleProvider(Format) { Timing = timing, ReadFully = true };
        float[] buffer = new float[64];

        timing.BeginBlock();
        mixer.AddCachedEffect(sound, 1, 0, BalanceMode.Off, Stopwatch.GetTimestamp());
        mixer.RemoveAllMixerInputs();
        mixer.Read(buffer, 0, buffer.Length);
        timing.EndBlock();
        Assert.Equal(0, timing.Read().SampledHits);

        var key = Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10;
        timing.BeginBlock();
        mixer.AddCachedEffect(sound, 1, 0, BalanceMode.Off, key);
        mixer.AddCachedEffect(sound, 1, 0, BalanceMode.Off, key);
        mixer.Read(buffer, 0, buffer.Length);
        timing.EndBlock();
        var result = timing.Read();
        Assert.Equal(1, result.SampledHits);
        Assert.True(result.KeyToFillP99Ms >= result.DispatchP99Ms + result.QueueP99Ms - 0.000001);
        Assert.True(result.DispatchP99Ms >= 99);
    }

    [Fact]
    public void TimingHistoryIsBoundedAndAllocationFreeOnWriter()
    {
        var timing = new AudioTiming(64, 48000);
        timing.BeginBlock();
        timing.OnInput(1, 2);
        timing.EndBlock();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5000; i++)
        {
            long start = Stopwatch.GetTimestamp();
            timing.BeginBlock();
            timing.OnInput(start, start);
            timing.EndBlock();
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        var stats = timing.Read();
        Assert.Equal(256, stats.SampledHits);
        Assert.True(stats.RenderP999Us >= stats.RenderP99Us);
        timing.Reset();
        Assert.Equal(default, timing.Read());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(129)]
    [SupportedOSPlatform("windows")]
    public void WarmupPreservesLiveInputAndFloatRendererDeinterleavesAndPadsShortTail(int frames)
    {
        using var sound = CreateSound(Math.Max(1, frames - 1));
        using var mixer = new QueueMixingSampleProvider(Format);
        mixer.AddCachedEffect(sound, 1, 0, BalanceMode.Off);
        var output = new PerfSampleToWaveProvider(mixer);
        var timing = new AudioTiming(frames, 48000);
        var callback = AsioPlayback.CreateFloatRenderer(output, frames);
        var render = AsioPlayback.WithTiming(callback, timing);
        AudioWarmup.Run(output, LimiterType.Peak, frames, render, timing);
        Assert.Equal(default, timing.Read());
        float[] left = new float[frames + 1], right = new float[frames + 1];
        Array.Fill(left, 33f);
        Array.Fill(right, 44f);
        var l = GCHandle.Alloc(left, GCHandleType.Pinned);
        var r = GCHandle.Alloc(right, GCHandleType.Pinned);
        try
        {
            render([], [l.AddrOfPinnedObject(), r.AddrOfPinnedObject()]);
        }
        finally
        {
            l.Free();
            r.Free();
        }
        var expected = new float[frames * 2];
        new CachedAudioProvider(sound).Read(expected, 0, expected.Length);
        for (int i = 0; i < frames; i++)
        {
            Assert.Equal(expected[i * 2], left[i]);
            Assert.Equal(expected[i * 2 + 1], right[i]);
        }
        Assert.Equal(33f, left[^1]);
        Assert.Equal(44f, right[^1]);
    }

    [Fact]
    public void LimiterChangesDoNotBlockOnAnInProgressRead()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var limiter = new DynamicLimiterProvider(new WaitingSource(entered, release), LimiterType.Peak);
        var reader = new Thread(() => limiter.Read(new float[128], 0, 128));
        reader.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
            var update = new Thread(() => limiter.UpdateLimiter(LimiterType.Hard));
            update.Start();
            Assert.True(update.Join(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            release.Set();
            reader.Join();
        }
    }

    private sealed class WaitingSource(ManualResetEventSlim entered, ManualResetEventSlim release) : ISampleProvider
    {
        public WaveFormat WaveFormat => Format;
        public int Read(float[] buffer, int offset, int count)
        {
            entered.Set();
            release.Wait();
            return count;
        }
    }
}

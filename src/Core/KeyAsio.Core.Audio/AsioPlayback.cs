using System.Numerics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using NAudio.Asio.SampleConverters;
using NAudio.Wave;
using NAudio.Wave.Asio;

namespace KeyAsio.Core.Audio;

[SupportedOSPlatform("windows")]
internal static class AsioPlayback
{
    // ASIOGetBufferSize: -1 denotes powers of two, 0 a fixed size, otherwise a frame step.
    internal static int SelectFrames(AsioDriverCapability caps, int requested)
    {
        int min = caps.BufferMinSize;
        if (requested <= 0 || requested < min || requested > caps.BufferMaxSize)
            return caps.BufferPreferredSize;

        bool supported = caps.BufferGranularity switch
        {
            -1 => BitOperations.IsPow2(requested),
            > 0 => (requested - min) % caps.BufferGranularity == 0,
            _ => requested == caps.BufferPreferredSize
        };
        return supported ? requested : caps.BufferPreferredSize;
    }

    internal static DeviceDescription Initialize(AsioOut device, IWaveProvider source,
        DeviceDescription settings, ILogger logger)
    {
        var driver = device.UnderlineDriver;
        int rate = source.WaveFormat.SampleRate;
        if (driver.Capabilities.SampleRate != rate)
        {
            if (!device.IsSampleRateSupported(rate))
                throw new ArgumentException($"ASIO sample rate {rate} Hz is not supported.");
            driver.SetSampleRate(rate); // Replaces the entire capabilities object.
        }

        var caps = driver.Capabilities;
        int requested = settings.ForceASIOBufferSize;
        caps.BufferPreferredSize = SelectFrames(caps, requested);
        device.Init(source);

        var frames = device.FramesPerBuffer;
        if (requested != 0 && frames != requested)
            logger.LogWarning("ASIO requested {Requested} frames, using {Frames} supported by the driver", requested, frames);

        // Some drivers return ASE_NotPresent until buffers have actually been created.
        var result = driver.Driver.GetLatencies(out _, out var samples);
        if (result != AsioError.ASE_OK || samples < 0)
        {
            logger.LogWarning("ASIO output latency unavailable ({Result})", result);
            samples = -1;
        }

        // Use the rate read back by the driver after negotiation.
        double actualRate = driver.Capabilities.SampleRate;
        return Describe(settings, frames, samples, actualRate > 0 ? actualRate : rate);
    }

    internal static DeviceDescription Describe(DeviceDescription settings, int frames, int samples, double rate) =>
        settings with
        {
            AsioBufferFrames = frames,
            AsioActualSamples = samples,
            AsioLatencyMs = samples < 0 ? 0 : samples * 1000d / rate
        };

    internal static void AttachRenderer(AsioOut device, IWaveProvider source, AudioTiming timing)
    {
        var driver = device.UnderlineDriver;
        var render = driver.FillBufferCallback;
        if (device.NumberOfInputChannels == 0 && device.NumberOfOutputChannels == 2 &&
            source.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat && source.WaveFormat.BitsPerSample == 32 &&
            driver.Capabilities.OutputChannelInfos[0].type == AsioSampleType.Float32LSB &&
            driver.Capabilities.OutputChannelInfos[1].type == AsioSampleType.Float32LSB)
        {
            render = CreateFloatRenderer(source, device.FramesPerBuffer);
        }

        // Keep the driver's double buffering, channel offsets and OutputReady notification.
        driver.FillBufferCallback = WithTiming(render, timing);
    }

    internal static AsioFillBufferCallback WithTiming(AsioFillBufferCallback render, AudioTiming timing) =>
        (inputs, outputs) =>
        {
            timing.BeginBlock();
            render(inputs, outputs);
            timing.EndBlock();
        };

    internal static AsioFillBufferCallback CreateFloatRenderer(IWaveProvider source, int frames)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(checked(frames * 2 * sizeof(float)), pinned: true);
        var converter = FloatToFloatSampleConverter.Instance;
        return (_, outputs) =>
        {
            int read = source.Read(buffer, 0, buffer.Length);
            if (read < buffer.Length) buffer.AsSpan(read).Clear();
            unsafe
            {
                fixed (byte* input = buffer)
                    converter.Convert2Channels((nint)input, outputs, frames);
            }
        };
    }
}

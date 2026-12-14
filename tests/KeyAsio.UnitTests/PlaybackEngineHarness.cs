using KeyAsio.Core.Audio;
using Moq;
using NAudio.Wave;

namespace KeyAsio.UnitTests;

internal sealed class PlaybackEngineHarness
{
    private readonly IWavePlayer _device = Mock.Of<IWavePlayer>();
    private IWavePlayer? _currentDevice;
    private DeviceDescription? _description;
    private WaveFormat _sourceFormat;

    public PlaybackEngineHarness(DeviceDescription? initialDevice, int initialSampleRate)
    {
        _currentDevice = initialDevice is null ? null : _device;
        _description = initialDevice;
        _sourceFormat = new WaveFormat(initialSampleRate, 2);

        Engine.SetupGet(x => x.CurrentDevice).Returns(() => _currentDevice);
        Engine.SetupGet(x => x.CurrentDeviceDescription).Returns(() => _description);
        Engine.SetupGet(x => x.SourceWaveFormat).Returns(() => _sourceFormat);
        Engine.Setup(x => x.StopDevice()).Callback(() =>
        {
            Events.Add($"stop:{_description?.DeviceId}");
            if (StopFailuresRemaining > 0)
            {
                StopFailuresRemaining--;
                throw new IOException("transient stop failure");
            }

            _currentDevice = null;
            _description = null;
        });
        Engine.Setup(x => x.StartDevice(It.IsAny<DeviceDescription?>(), It.IsAny<WaveFormat?>()))
            .Callback((DeviceDescription? device, WaveFormat? format) =>
            {
                Events.Add($"start:{device?.DeviceId}");
                var failure = StartFailure?.Invoke(device);
                if (failure is not null)
                {
                    throw failure;
                }

                _currentDevice = device is null ? null : _device;
                _description = device;
                if (format is not null)
                {
                    _sourceFormat = format;
                }
            });
    }

    public Mock<IPlaybackEngine> Engine { get; } = new();
    public List<string> Events { get; } = [];
    public Func<DeviceDescription?, Exception?>? StartFailure { get; set; }
    public int StopFailuresRemaining { get; set; }
}

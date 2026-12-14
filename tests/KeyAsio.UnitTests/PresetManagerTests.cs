using KeyAsio.Configuration;
using KeyAsio.Application.Services;

namespace KeyAsio.UnitTests;

public class PresetManagerTests
{
    [Fact]
    public void GetCurrentPresetMode_ReturnsFast_AfterApplyingFastPreset()
    {
        var settings = new AppSettings();
        var manager = new PresetManager(settings);

        manager.Apply(PresetManager.For(PresetMode.Fast));

        Assert.Equal(PresetMode.Fast, manager.GetCurrentPresetMode());
    }

    [Fact]
    public void GetCurrentPresetMode_ReturnsExtreme_AfterApplyingExtremePreset()
    {
        var settings = new AppSettings();
        var manager = new PresetManager(settings);

        manager.Apply(PresetManager.For(PresetMode.Extreme));

        Assert.Equal(PresetMode.Extreme, manager.GetCurrentPresetMode());
    }
}

using Avalonia;
using Avalonia.Headless;
using KeyAsio.UnitTests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace KeyAsio.UnitTests;

public class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<KeyAsio.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

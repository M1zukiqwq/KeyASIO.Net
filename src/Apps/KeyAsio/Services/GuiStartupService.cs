using Avalonia;
using KeyAsio.Configuration;
using KeyAsio.Utils;
using Microsoft.Extensions.Hosting;

namespace KeyAsio.Services;

internal class GuiStartupService : IHostedService
{
    private readonly AppSettings _appSettings;
    private readonly IHostApplicationLifetime _lifetime;

    public GuiStartupService(AppSettings appSettings, IHostApplicationLifetime lifetime)
    {
        _appSettings = appSettings;
        _lifetime = lifetime;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_appSettings.Logging.EnableDebugConsole)
        {
            ConsoleManager.Show();
        }

        var thread = new Thread(() =>
        {
            try
            {
                Program.BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
            }
            finally
            {
                // Host.RunAsync owns service shutdown after the desktop event loop ends.
                _lifetime.StopApplication();
            }
        })
        {
            IsBackground = true
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}

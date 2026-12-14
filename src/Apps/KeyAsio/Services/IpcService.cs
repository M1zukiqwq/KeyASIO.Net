using System.IO.Pipes;
using Avalonia.Controls;
using Avalonia.Threading;
using KeyAsio.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Services;

public class IpcService : BackgroundService
{
    private readonly ILogger<IpcService> _logger;
    public const string PipeName = "KeyAsio.Net.Pipe";

    public IpcService(ILogger<IpcService> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(token);

                using var reader = new StreamReader(server);
                var message = await reader.ReadToEndAsync(token);

                if (message == "SHOW_WINDOW")
                {
                    Dispatcher.UIThread.Post(WindowActivation.Show);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in IPC Service");
                await Task.Delay(1000, token);
            }
        }
    }
}
internal static class WindowActivation
{
    public static void Show()
    {
        if (AppExtensions.CurrentDesktop?.MainWindow is not { } window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
        window.Focus();
    }
}

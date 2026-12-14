using KeyAsio.Application.Abstractions;
using KeyAsio.Application.Models;
using KeyAsio.Application.Services;
using KeyAsio.Configuration;
using KeyAsio.Plugins.Contracts;
using KeyAsio.Sync.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KeyAsio.Cli;

public sealed class HeadlessApplicationDispatcher : IApplicationDispatcher
{
    private readonly Lock _gate = new();

    public Task InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            action();
        }

        return Task.CompletedTask;
    }
}

public sealed class HeadlessPluginInteractionService(ILogger<HeadlessPluginInteractionService> logger)
    : IPluginInteractionService
{
    public ValueTask InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
        return ValueTask.CompletedTask;
    }

    public void ShowDialog(object content) =>
        logger.LogDebug("Plugin requested dialog in headless mode (ignored): {Content}", content);

    public void DismissDialog() =>
        logger.LogDebug("Plugin requested dialog dismissal in headless mode (ignored).");

    public void ShowMessage(string title, string content) =>
        logger.LogInformation("[Plugin] {Title}: {Content}", title, content);

    public void ShowNotification(
        string title,
        string content,
        PluginNotificationKind kind = PluginNotificationKind.Information)
    {
        var level = kind switch
        {
            PluginNotificationKind.Error => LogLevel.Error,
            PluginNotificationKind.Warning => LogLevel.Warning,
            _ => LogLevel.Information
        };
        logger.Log(level, "[Plugin] {Title}: {Content}", title, content);
    }
}

public sealed class ReadOnlyAppSettingsPersistence : IAppSettingsPersistence
{
    public void Save()
    {
    }

    public Task SaveAsync() => Task.CompletedTask;
}

public static class CliDependencyInjectionExtensions
{
    public static IServiceCollection AddCliModule(this IServiceCollection services, CliOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.AddSingleton<ApplicationState>();
        services.AddSingleton<IPlaybackRuntimeState>(static provider =>
            provider.GetRequiredService<ApplicationState>());

        services.AddSingleton<IApplicationDispatcher, HeadlessApplicationDispatcher>();
        services.AddSingleton<SkinManager>();
        services.AddSingleton<ISkinResourceProvider>(static provider =>
            provider.GetRequiredService<SkinManager>());

        services.AddSingleton<IPluginInteractionService, HeadlessPluginInteractionService>();
        services.AddSingleton<IAppSettingsPersistence, ReadOnlyAppSettingsPersistence>();
        services.AddSingleton<IAudioDeviceOperationCoordinator, AudioDeviceOperationCoordinator>();
        services.AddSingleton<RtssMonitorService>();
        services.AddSingleton<KeyboardBindingInitializer>();
        services.AddHostedService<HeadlessEngineHostedService>();
        return services;
    }
}

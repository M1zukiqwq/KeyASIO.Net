using Avalonia.Controls.Notifications;
using Avalonia.Threading;
using KeyAsio.Plugins.Contracts;
using SukiUI.Dialogs;
using SukiUI.Toasts;

namespace KeyAsio.Services;

public sealed class PluginInteractionService : IPluginInteractionService
{
    private readonly ISukiDialogManager _dialogs;
    private readonly ISukiToastManager _toasts;
    private ISukiDialog? _owned;

    public PluginInteractionService(ISukiDialogManager dialogs, ISukiToastManager toasts)
    {
        _dialogs = dialogs;
        _toasts = toasts;
    }

    public async ValueTask InvokeAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await Dispatcher.UIThread.InvokeAsync(action);
    }

    public void ShowDialog(object content) => Dispatcher.UIThread.Post(() =>
        Show(_dialogs.CreateDialog().WithContent(content)));

    public void DismissDialog() => Dispatcher.UIThread.Post(() =>
    {
        if (_owned != null) _dialogs.TryDismissDialog(_owned);
    });

    private void Show(SukiDialogBuilder builder)
    {
        if (builder.OnDismissed(d => { if (_owned == d) _owned = null; }).TryShow())
            _owned = builder.Dialog;
    }

    public void ShowMessage(string title, string content) => Dispatcher.UIThread.Post(() =>
        Show(_dialogs.CreateDialog().WithTitle(title).WithContent(content)
            .WithActionButton(Lang.SR.Common_OK, _ => { }, true)));

    public void ShowNotification(
        string title,
        string content,
        PluginNotificationKind kind = PluginNotificationKind.Information) =>
        Dispatcher.UIThread.Post(() =>
            _toasts.CreateToast()
                .WithTitle(title)
                .WithContent(content)
                .OfType(kind switch
                {
                    PluginNotificationKind.Success => NotificationType.Success,
                    PluginNotificationKind.Warning => NotificationType.Warning,
                    PluginNotificationKind.Error => NotificationType.Error,
                    _ => NotificationType.Information
                })
                .Queue());
}

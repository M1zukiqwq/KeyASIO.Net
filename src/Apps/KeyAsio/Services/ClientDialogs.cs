using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using KeyAsio.Application.Localization;
using KeyAsio.Core.Memory;
using KeyAsio.Lang;
using KeyAsio.Utils;
using SukiUI.Dialogs;
using SukiUI.Toasts;

namespace KeyAsio.Services;

public enum LeaveChoice { Cancel, Apply, Discard }

public sealed class ClientDialogs(ISukiDialogManager manager, ISukiToastManager toasts)
{
    private ISukiDialog? _owned;
    private Action? _close;
    public bool HasDialog => _owned != null;

    public void Close() => _close?.Invoke();

    public async Task<bool> PresentAsync(SukiDialogBuilder builder, Action? onShown = null, Action? onClosed = null)
    {
        if (_owned != null) return false;
        var dialog = builder.Dialog;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Dismissed(object sender, SukiDialogManagerEventArgs args)
        {
            if (ReferenceEquals(dialog, args.Dialog)) End();
        }

        void End()
        {
            if (!ReferenceEquals(_owned, dialog)) return;
            _owned = null;
            _close = null;
            try { onClosed?.Invoke(); }
            finally { done.TrySetResult(); }
        }

        _owned = dialog;
        _close = () =>
        {
            manager.TryDismissDialog(dialog);
            End();
        };
        manager.OnDialogDismissed += Dismissed;
        try
        {
            if (!builder.OnDismissed(_ => End()).TryShow()) return false;
            if (!done.Task.IsCompleted) onShown?.Invoke();
            await done.Task;
            return true;
        }
        finally
        {
            manager.OnDialogDismissed -= Dismissed;
            if (ReferenceEquals(_owned, dialog)) Close();
        }
    }

    public async Task<LeaveChoice> AskToLeaveAsync(bool canApply)
    {
        var choice = LeaveChoice.Cancel;
        var builder = manager.CreateDialog()
            .WithTitle(UiText.Get("UnsavedTitle"))
            .WithContent(UiText.Get("UnsavedPrompt"))
            .OfType(NotificationType.Warning)
            .WithActionButton(SR.Settings_Apply, _ => choice = LeaveChoice.Apply, true)
            .WithActionButton(SR.Common_Discard, _ => choice = LeaveChoice.Discard, true)
            .WithActionButton(SR.Common_Cancel, _ => { }, true);
        if (builder.Dialog.ActionButtons[0] is Button apply) apply.IsEnabled = canApply;
        await PresentAsync(builder);
        return choice;
    }

    public async Task<bool> ConfirmExitWithoutSavingAsync()
    {
        var discard = false;
        await PresentAsync(manager.CreateDialog().WithTitle(UiText.Get("SaveFailed"))
            .WithContent(UiText.Get("ExitPrompt")).OfType(NotificationType.Warning)
            .WithActionButton(SR.Common_Cancel, _ => { }, true)
            .WithActionButton(UiText.Get("ExitWithoutSaving"), _ => discard = true, true));
        return discard;
    }

    public Task ShowErrorAsync(string details) => PresentAsync(manager.CreateDialog()
        .WithTitle(UiText.Get("DeviceFault"))
        .WithContent(new ScrollViewer
        {
            Content = new SelectableTextBlock { Text = details, TextWrapping = TextWrapping.Wrap },
            MaxHeight = 300
        })
        .WithActionButton(SR.Common_OK, _ => { }, true));

    public Task ShowSyncPermissionGuideAsync(SyncPermissionSnapshot snapshot)
    {
        if (!snapshot.HasIssue) return Task.CompletedTask;

        var guide = BuildSyncPermissionGuide(snapshot);
        var panel = new StackPanel { Spacing = 12, MaxWidth = 520 };
        panel.Children.Add(new SelectableTextBlock
        {
            Text = guide.Body,
            TextWrapping = TextWrapping.Wrap
        });

        if (!string.IsNullOrEmpty(guide.RepairCommand))
        {
            var commandSection = new StackPanel { Spacing = 6 };
            commandSection.Children.Add(new TextBlock
            {
                Text = UiText.Get("SyncPermissionCommandLabel"),
                FontWeight = FontWeight.SemiBold,
                FontSize = 12
            });
            commandSection.Children.Add(new Border
            {
                Padding = new Thickness(10, 8),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(24, 128, 128, 128)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128)),
                BorderThickness = new Thickness(1),
                Child = new SelectableTextBlock
                {
                    Text = guide.RepairCommand,
                    FontFamily = new FontFamily("Consolas, Cascadia Mono, monospace"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            panel.Children.Add(commandSection);
        }

        if (!string.IsNullOrEmpty(guide.Footnote))
        {
            panel.Children.Add(new SelectableTextBlock
            {
                Text = guide.Footnote,
                FontSize = 12,
                Opacity = 0.85,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var content = new ScrollViewer
        {
            Content = panel,
            MaxHeight = 380
        };

        var builder = manager.CreateDialog()
            .WithTitle(guide.Title)
            .OfType(NotificationType.Warning)
            .WithContent(content);

        if (!string.IsNullOrEmpty(guide.RepairCommand))
        {
            var commandText = guide.RepairCommand;
            builder.WithActionButton(UiText.Get("SyncPermissionCopyCommand"),
                dialog => { _ = CopyTextToClipboardAsync(content, commandText); }, false);
        }

        if (!string.IsNullOrEmpty(guide.FolderToOpen) && Directory.Exists(guide.FolderToOpen))
        {
            var folderPath = guide.FolderToOpen;
            builder.WithActionButton(UiText.Get("SyncPermissionOpenFolder"),
                _ => OpenFolder(folderPath), false);
        }

        builder.WithActionButton(SR.Common_OK, _ => { }, true);
        return PresentAsync(builder);
    }

    internal static SyncPermissionGuideContent BuildSyncPermissionGuide(SyncPermissionSnapshot snapshot)
    {
        var targetDir = snapshot.Integrity.TargetDirectory;
        var lowRoot = snapshot.Integrity.LowIntegrityRootDirectory;

        if (snapshot.Kind == SyncPermissionIssueKind.LowIntegrity)
        {
            var body = new StringBuilder();
            body.AppendLine(UiText.Get("SyncPermissionLowIntegrityBody", snapshot.Integrity.ProcessLevel.ToString()));

            if (!string.IsNullOrEmpty(targetDir))
            {
                body.AppendLine();
                body.AppendLine(UiText.Get("SyncPermissionCurrentFolder", targetDir));
            }

            bool hasDistinctRoot = !string.IsNullOrEmpty(lowRoot) &&
                                   !string.Equals(lowRoot, targetDir, StringComparison.OrdinalIgnoreCase);
            if (hasDistinctRoot)
            {
                body.AppendLine(UiText.Get("SyncPermissionInheritedRoot", lowRoot!));
            }

            body.AppendLine();
            body.Append(UiText.Get("SyncPermissionLowIntegritySteps"));

            string? repairCommand = !string.IsNullOrEmpty(targetDir)
                ? ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(targetDir, recursive: true)
                : null;

            string? footnote = null;
            if (hasDistinctRoot)
            {
                var rootCommand = ProcessIntegrityDiagnostics.BuildIcaclsFixCommand(lowRoot!, recursive: false);
                footnote = UiText.Get("SyncPermissionLowIntegrityRootNote", rootCommand);
            }
            else if (!snapshot.Integrity.HasLowIntegrityFilesystemLabel)
            {
                footnote = UiText.Get("SyncPermissionLowIntegritySandboxNote");
            }

            return new SyncPermissionGuideContent(
                UiText.Get("SyncPermissionLowIntegrityTitle"),
                body.ToString().TrimEnd(),
                repairCommand,
                footnote,
                targetDir);
        }

        var clientLabel = snapshot.BlockedClientType switch
        {
            KeyAsio.Configuration.Models.GameClientType.Stable => "osu!stable",
            KeyAsio.Configuration.Models.GameClientType.Lazer => "osu!lazer",
            _ => "osu!"
        };
        var bodyText = UiText.Get("SyncPermissionAccessDeniedBody", snapshot.BlockedPid);
        if (snapshot.BlockedClientType != null)
        {
            bodyText = $"[{clientLabel}] " + bodyText;
        }

        return new SyncPermissionGuideContent(
            UiText.Get("SyncPermissionAccessDeniedTitle"),
            bodyText,
            null,
            null,
            targetDir);
    }

    private async Task CopyTextToClipboardAsync(Control anchor, string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(anchor)?.Clipboard
                            ?? AppExtensions.CurrentDesktop?.MainWindow?.Clipboard;
            if (clipboard == null) return;
            await clipboard.SetTextAsync(text);
            toasts.CreateToast()
                .OfType(NotificationType.Success)
                .WithTitle(UiText.Get("SyncPermissionCopyCommand"))
                .WithContent(UiText.Get("SyncPermissionCommandCopied"))
                .Dismiss().ByClicking()
                .Queue();
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
    }

    public void ReportError(Exception error) => toasts.CreateToast()
        .OfType(NotificationType.Error).WithTitle(UiText.Get("SaveFailed"))
        .WithContent(error.Message).Dismiss().ByClicking().Queue();
}

internal sealed record SyncPermissionGuideContent(
    string Title,
    string Body,
    string? RepairCommand,
    string? Footnote,
    string? FolderToOpen);

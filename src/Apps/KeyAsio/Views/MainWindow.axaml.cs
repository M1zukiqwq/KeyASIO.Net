using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using KeyAsio.Application.Localization;
using KeyAsio.Core.Audio;
using KeyAsio.Core.Audio.SampleProviders.BalancePans;
using KeyAsio.Core.Audio.Utils;
using KeyAsio.Lang;
using KeyAsio.Services;
using KeyAsio.Configuration;
using KeyAsio.Application.Services;
using KeyAsio.Utils;
using KeyAsio.ViewModels;
using Microsoft.Extensions.Logging;
using SukiUI;
using SukiUI.Controls;
using SukiUI.Enums;
using SukiUI.Models;
using SukiUI.Toasts;

namespace KeyAsio.Views;

public partial class MainWindow : SukiWindow
{
    private readonly ILogger<MainWindow> _logger;
    private readonly MainWindowViewModel _viewModel;
    private readonly SkinManager _skinManager;

    private bool _started;
    private bool _selecting;
    private TrayIcon? _tray;
    private NativeMenuItem? _trayOpen;
    private NativeMenuItem? _trayAsio;
    private NativeMenuItem? _trayExit;
    private bool _desktopAttached;
    private int _notifiedAccessDeniedPid;

    public MainWindow(ILogger<MainWindow> logger, MainWindowViewModel mainWindowViewModel, SkinManager skinManager)
    {
        _logger = logger;
        _skinManager = skinManager;
        DataContext = _viewModel = mainWindowViewModel;
        Avalonia.Application.Current!.ActualThemeVariantChanged += OnThemeChanged;
        _viewModel.Runtime.Changed += OnRuntimeChanged;
        UpdateThemeByDevice(null);

        InitializeComponent();
        ToastHost.Manager = _viewModel.MainToastManager;
        SelectCurrentPage();
        NavigationMenu.PropertyChanged += MenuChanged;
        _viewModel.Navigation.PropertyChanged += CurrentPageChanged;
        Activated += (_, _) => SetRecording(true);
        Deactivated += (_, _) => SetRecording(false);
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanged -= UpdateTrayLanguage;
            _viewModel.Dashboard.SyncDisplay.PropertyChanged -= OnSyncDisplayPropertyChanged;
            _tray?.Dispose();
            _tray = null;
            NavigationMenu.PropertyChanged -= MenuChanged;
            _viewModel.Navigation.PropertyChanged -= CurrentPageChanged;
            _viewModel.Runtime.Changed -= OnRuntimeChanged;
            Avalonia.Application.Current!.ActualThemeVariantChanged -= OnThemeChanged;
        };
    }

    internal void AttachDesktop()
    {
        _desktopAttached = true;
        Loaded += Control_OnLoaded;
        Opened += CreateTray;
        _viewModel.Dashboard.SyncDisplay.PropertyChanged += OnSyncDisplayPropertyChanged;

        ConsoleManager.BindExitAction(() =>
        {
            Dispatcher.UIThread.Post(() => _viewModel.ExitApplicationCommand.Execute(null));
        });

        var appSettings = _viewModel.AppSettings;
        appSettings.Logging.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettingsLogging.EnableDebugConsole))
            {
                if (appSettings.Logging.EnableDebugConsole)
                {
                    ConsoleManager.Show();
                }
                else
                {
                    ConsoleManager.Hide();
                }
            }
        };
        appSettings.Performance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettingsPerformance.EnableAvx512))
            {
                SimdAudioConverter.EnableAvx512 = appSettings.Performance.EnableAvx512;
                ProfessionalBalanceProvider.EnableAvx512 = appSettings.Performance.EnableAvx512;
            }
        };
    }

    private void CreateTray(object? sender, EventArgs args)
    {
        if (_tray != null) return;
        try
        {
            // Native menus are outside the window's logical tree. Supply the commands directly.
            _tray = new TrayIcon
            {
                IsVisible = false,
                Icon = Icon,
                Command = _viewModel.ShowMainWindowCommand
            };
            _trayAsio = new NativeMenuItem
            {
                Command = _viewModel.Runtime.OpenAsioPanelCommand,
                IsVisible = _viewModel.Runtime.IsAsio
            };
            _trayOpen = new NativeMenuItem { Command = _viewModel.ShowMainWindowCommand };
            _trayExit = new NativeMenuItem { Command = _viewModel.ExitApplicationCommand };
            RefreshTrayText();
            _tray.Menu = new NativeMenu
            {
                Items = { _trayOpen, _trayAsio, new NativeMenuItemSeparator(), _trayExit }
            };
            TrayIcon.SetIcons(Avalonia.Application.Current!, new TrayIcons { _tray });
            _tray.IsVisible = true;
            _viewModel.PropertyChanged += UpdateTrayLanguage;
        }
        catch (Exception error)
        {
            _logger.LogWarning(error, "Could not initialize the tray icon");
            _tray?.Dispose();
            _tray = null;
        }
    }

    private void UpdateTrayLanguage(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.WindowTitle)) RefreshTrayText();
    }

    private void RefreshTrayText()
    {
        if (_tray == null || _trayOpen == null || _trayAsio == null || _trayExit == null) return;
        _tray.ToolTipText = SR.App_Title;
        _trayOpen.Header = SR.TrayIcon_OpenDashboard;
        _trayAsio.Header = SR.TrayIcon_OpenAsioPanel;
        _trayExit.Header = SR.TrayIcon_Exit;
    }

    private async void Control_OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Design.IsDesignMode || _started) return;
        _started = true;
        SelectCurrentPage();
        try
        {
            if (_viewModel.AppSettings.General.IsFirstRun)
                await _viewModel.Preferences.OpenWizard();
            if (_viewModel.IsExiting) return;
            _skinManager.Start();
            OfferErrorReporting();
            NotifyPermissionIssueIfNeeded();
            await _viewModel.Runtime.InitializeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize main window");
            _viewModel.Dialogs.ReportError(ex);
        }
    }

    private void OnThemeChanged(object? sender, EventArgs args) => OnRuntimeChanged();
    private void OnRuntimeChanged()
    {
        if (_trayAsio != null) _trayAsio.IsVisible = _viewModel.Runtime.IsAsio;
        UpdateThemeByDevice(_viewModel.Runtime.ActiveDevice);
    }

    private async void MenuChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (_selecting || args.Property != SukiSideMenu.SelectedItemProperty) return;
        var index = NavigationMenu.Items.IndexOf(NavigationMenu.SelectedItem);
        if (index < 0 || !Enum.IsDefined((PageId)index)) return;

        var request = _viewModel.Navigation.RequestAsync((PageId)index);
        if (!request.IsCompleted) SelectCurrentPage();
        await request;
        SelectCurrentPage();
    }

    private void CurrentPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        SelectCurrentPage();
        if (_viewModel.Navigation.CurrentPage == PageId.Audio)
            _ = _viewModel.Audio.RefreshDevicesAsync();
    }

    private void SelectCurrentPage()
    {
        _selecting = true;
        try
        {
            var page = (SukiSideMenuItem)NavigationMenu.Items[(int)_viewModel.Navigation.CurrentPage]!;
            if (!ReferenceEquals(NavigationMenu.SelectedItem, page))
                NavigationMenu.SetCurrentValue(SukiSideMenu.SelectedItemProperty, page);
        }
        finally { _selecting = false; }
        UpdateActivity();
    }

    private void SetRecording(bool active) =>
        _viewModel.Dashboard.KeyBinding.SetWindowActive(active && IsVisible && WindowState != WindowState.Minimized);

    private void UpdateActivity()
    {
        var visible = IsVisible && WindowState != WindowState.Minimized;
        _viewModel.Dashboard.SyncDisplay.SetActive(
            visible && _viewModel.Navigation.CurrentPage is PageId.Dashboard or PageId.Sync);
        SetRecording(IsActive);
        if (!visible) _viewModel.Dialogs.Close();
    }

    private void UpdateThemeByDevice(DeviceDescription? device)
    {
        if (device == null)
        {
            BackgroundStyle = SukiBackgroundStyle.Flat;
            UpdatePinkTheme();
            _viewModel.Hue = 150;
        }
        else
        {
            //BackgroundStyle = SukiBackgroundStyle.GradientSoft;
            if (device.WavePlayerType == WavePlayerType.ASIO ||
                device is { WavePlayerType: WavePlayerType.WASAPI, IsExclusive: true })
            {
                UpdateRedTheme();
                _viewModel.Hue = 170;
            }
            else
            {
                UpdatePinkTheme();
                _viewModel.Hue = 150;
            }
        }
    }

    private void UpdatePinkTheme()
    {
        var isDark = Avalonia.Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        if (isDark)
        {
            SukiTheme.GetInstance().ChangeColorTheme(new SukiColorTheme("Pink",
                Color.Parse("#D01373"), Color.Parse("#FFC0CB")));
        }
        else
        {
            // Light theme: Use a darker accent for better visibility
            SukiTheme.GetInstance().ChangeColorTheme(new SukiColorTheme("Pink",
                Color.Parse("#D01373"), Color.Parse("#C2185B")));
        }
    }

    private void UpdateRedTheme()
    {
        var isDark = Avalonia.Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        if (isDark)
        {
            SukiTheme.GetInstance().ChangeColorTheme(new SukiColorTheme("Red",
                Color.Parse("#D03A2F"), Color.Parse("#FF8A80")));
        }
        else
        {
            SukiTheme.GetInstance().ChangeColorTheme(new SukiColorTheme("Red",
                Color.Parse("#D03A2F"), Color.Parse("#B71C1C")));
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_viewModel != null && (change.Property == IsVisibleProperty || change.Property == WindowStateProperty))
        {
            UpdateActivity();
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!_viewModel.IsExiting)
        {
            e.Cancel = true;
            if (_desktopAttached && _tray?.IsVisible != true)
            {
                Dispatcher.UIThread.Post(() => _viewModel.ExitApplicationCommand.Execute(null));
                return;
            }
            Hide();
            UpdateActivity();
        }
    }

    private void Slider_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is Slider slider)
        {
            slider.Value += e.Delta.Y;
            e.Handled = true;
        }
    }

    private void OfferErrorReporting()
    {
        if (_viewModel.AppSettings.Logging.EnableErrorReporting == null)
        {
            _viewModel.MainToastManager.CreateToast()
                .WithTitle(SR.MainWindow_ErrorReporting_Title)
                .WithContent(SR.MainWindow_ErrorReporting_Content)
                .WithActionButton(SR.Common_No, _ =>
                {
                    _viewModel.AppSettings.Logging.EnableErrorReporting = false;
                }, true, SukiButtonStyles.Basic)
                .WithActionButton(SR.Common_Yes, _ =>
                {
                    _viewModel.AppSettings.Logging.EnableErrorReporting = true;
                }, true)
                .Queue();
        }
    }

    private void NotifyPermissionIssueIfNeeded()
    {
        var snapshot = _viewModel.Dashboard.SyncDisplay.CurrentPermissionSnapshot;
        if (snapshot.Kind == SyncPermissionIssueKind.LowIntegrity)
        {
            _viewModel.MainToastManager.CreateToast()
                .OfType(NotificationType.Warning)
                .WithTitle(UiText.Get("SyncPermissionLowIntegrityTitle"))
                .WithContent(UiText.Get("SyncPermissionLowIntegrityToast"))
                .WithActionButton(UiText.Get("SyncPermissionHowToFix"), toast =>
                {
                    _ = _viewModel.Dashboard.ShowSyncPermissionGuideCommand.ExecuteAsync(null);
                }, true)
                .Dismiss().ByClicking()
                .Queue();
        }
        else if (snapshot.Kind == SyncPermissionIssueKind.AccessDenied)
        {
            NotifyAccessDeniedIfNeeded(snapshot.BlockedPid);
        }
    }

    private void OnSyncDisplayPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_started) return;
        if (e.PropertyName is not (nameof(SyncDisplayViewModel.PermissionIssueKind) or nameof(SyncDisplayViewModel.PermissionBlockedPid)))
            return;

        var syncDisplay = _viewModel.Dashboard.SyncDisplay;
        if (syncDisplay.PermissionIssueKind == SyncPermissionIssueKind.AccessDenied)
        {
            NotifyAccessDeniedIfNeeded(syncDisplay.PermissionBlockedPid);
        }
        else if (syncDisplay.PermissionIssueKind == SyncPermissionIssueKind.None)
        {
            _notifiedAccessDeniedPid = 0;
        }
    }

    private void NotifyAccessDeniedIfNeeded(int pid)
    {
        if (pid <= 0 || _notifiedAccessDeniedPid == pid) return;
        _notifiedAccessDeniedPid = pid;

        _viewModel.MainToastManager.CreateToast()
            .OfType(NotificationType.Warning)
            .WithTitle(UiText.Get("SyncPermissionAccessDeniedTitle"))
            .WithContent(UiText.Get("SyncPermissionAccessDeniedSummary", pid))
            .WithActionButton(UiText.Get("SyncPermissionHowToFix"), toast =>
            {
                _ = _viewModel.Dashboard.ShowSyncPermissionGuideCommand.ExecuteAsync(null);
            }, true)
            .Dismiss().ByClicking()
            .Queue();
    }
}

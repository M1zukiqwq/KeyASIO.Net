using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using KeyAsio.Plugins.Contracts.Sync;
using KeyAsio.ViewModels;

namespace KeyAsio.Views.Pages;

public partial class DashboardPage : UserControl
{
    private MainWindowViewModel? _viewModel;
    private Window? _hostWindow;
    private readonly DispatcherTimer _timingTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public DashboardPage()
    {
        InitializeComponent();
        _timingTimer.Tick += (_, _) => _viewModel?.AudioSettings.RefreshAsioTiming();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        if (_hostWindow != null)
        {
            _hostWindow.PropertyChanged += OnHostWindowPropertyChanged;
        }

        UpdateTimingTimerState();
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        if (_hostWindow != null)
        {
            _hostWindow.PropertyChanged -= OnHostWindowPropertyChanged;
            _hostWindow = null;
        }

        _timingTimer.Stop();
    }

    private void OnHostWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty || e.Property == Window.WindowStateProperty)
        {
            UpdateTimingTimerState();
        }
    }

    private void UpdateTimingTimerState()
    {
        bool windowActive = _hostWindow == null || (_hostWindow.IsVisible && _hostWindow.WindowState != WindowState.Minimized);
        if (windowActive)
        {
            _viewModel?.AudioSettings.RefreshAsioTiming();
            if (!_timingTimer.IsEnabled)
            {
                _timingTimer.Start();
            }
        }
        else if (_timingTimer.IsEnabled)
        {
            _timingTimer.Stop();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel != null)
        {
            _viewModel.PluginManager.PropertyChanged -= OnPluginManagerPropertyChanged;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _viewModel = vm;
            UpdateSwitchColor(vm.PluginManager.IsMixModeTagPro);
            vm.PluginManager.PropertyChanged += OnPluginManagerPropertyChanged;
        }
        else
        {
            _viewModel = null;
        }
    }

    private void OnPluginManagerPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_viewModel != null && args.PropertyName == nameof(PluginManagerViewModel.IsMixModeTagPro))
        {
            UpdateSwitchColor(_viewModel.PluginManager.IsMixModeTagPro);
        }
    }

    private void UpdateSwitchColor(bool isPro)
    {
        if (isPro)
        {
            MixSwitch.Resources["SukiPrimaryColor"] = Color.Parse("#FFD700");
        }
        else
        {
            MixSwitch.Resources.Remove("SukiPrimaryColor");
        }
    }

    private void CbControlStatus_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_viewModel != null && sender is CheckBox checkBox)
        {
            _viewModel.SyncSession.OsuStatus = checkBox.IsChecked == true
                ? OsuMemoryStatus.MainView
                : OsuMemoryStatus.NotRunning;
        }
    }
}

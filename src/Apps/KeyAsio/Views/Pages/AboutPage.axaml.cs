using Avalonia.Controls;
using Avalonia.Interactivity;
using KeyAsio.ViewModels;

namespace KeyAsio.Views.Pages;

public partial class AboutPage : UserControl
{
    public AboutPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.About.EnsureSupportersLoaded();
        }
    }
}

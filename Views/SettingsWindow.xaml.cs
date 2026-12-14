using System.Windows;
using System.Windows.Input;
using TabDock.Infrastructure;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

/// <summary>
/// Dedicated Settings window reachable via Ctrl+,, MainWindow header, and
/// ContainerWindow's Workspace menu.
/// </summary>
public partial class SettingsWindow : Window
{
    public SettingsWindow(SettingsViewModel viewModel) : this(viewModel, null)
    {
    }

    internal SettingsWindow(SettingsViewModel viewModel, ResourceDictionary? resources)
    {
        if (resources != null)
            Resources.MergedDictionaries.Add(resources);
        InitializeComponent();
        DataContext = viewModel;
        SourceInitialized += (_, _) => WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme);
        PreviewKeyDown += OnPreviewKeyDown;
        MotionProfile.PlayEntrance((FrameworkElement)Content);
    }

    private void SelectDarkTheme_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            vm.ThemeMode = Models.ThemeMode.Dark;
    }

    private void SelectLightTheme_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            vm.ThemeMode = Models.ThemeMode.Light;
    }

    private void SelectSystemTheme_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
            vm.ThemeMode = Models.ThemeMode.System;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }
}

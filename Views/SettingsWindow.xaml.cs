using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        // Don't dismiss the entire Settings window if a ComboBox dropdown is
        // currently open or the user is actively editing a TextBox.
        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            for (DependencyObject? cur = focused; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is ComboBox { IsDropDownOpen: true })
                    return;
            }
            if (focused is TextBox)
            {
                Keyboard.ClearFocus();
                e.Handled = true;
                return;
            }
        }

        e.Handled = true;
        Close();
    }

    private void ShortcutGestureBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter
            && sender is TextBox box
            && DataContext is SettingsViewModel vm
            && vm.ApplyShortcutCommand.CanExecute(box.DataContext))
        {
            vm.ApplyShortcutCommand.Execute(box.DataContext);
            e.Handled = true;
        }
    }
}

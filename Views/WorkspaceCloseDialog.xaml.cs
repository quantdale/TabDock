using System.Windows;
using TabDock.Infrastructure;
using TabDock.Services;

namespace TabDock.Views;

/// <summary>
/// Themed confirmation dialog shown when closing a populated workspace.
/// Defaults safely to <see cref="MessageBoxResult.No"/> ("Undock All to Desktop")
/// so pressing Enter can never accidentally close unsaved user applications.
/// </summary>
public partial class WorkspaceCloseDialog : Window
{
    public MessageBoxResult Choice { get; private set; } = MessageBoxResult.Cancel;

    public WorkspaceCloseDialog(string workspaceName, int tabCount)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme);

        string safeName = string.IsNullOrWhiteSpace(workspaceName) ? "this workspace" : $"\"{workspaceName}\"";
        string windowLabel = tabCount == 1 ? "1 docked window" : $"{tabCount} docked windows";
        HeadingText.Text = $"Close {safeName}?";
        BodyText.Text = $"Choose what happens to the {windowLabel}. Undocking returns every app untouched to your desktop.";
    }

    public static MessageBoxResult ShowPrompt(Window owner, string workspaceName, int tabCount)
    {
        var dialog = new WorkspaceCloseDialog(workspaceName, tabCount)
        {
            Owner = owner,
        };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    private void UndockAll_Click(object sender, RoutedEventArgs e)
    {
        Choice = MessageBoxResult.No;
        DialogResult = true;
    }

    private void CloseAllApps_Click(object sender, RoutedEventArgs e)
    {
        Choice = MessageBoxResult.Yes;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = MessageBoxResult.Cancel;
        DialogResult = false;
    }
}

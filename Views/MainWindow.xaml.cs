using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

/// <summary>
/// The application's compact Workspaces &amp; Templates dashboard window.
/// A row is a live affordance: double-clicking it (or pressing Enter on the
/// selection) opens that group's container through the registry-first
/// OpenContainer path.
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel ViewModel { get; }

    public MainWindow(MainViewModel viewModel) : this(viewModel, null)
    {
    }

    internal MainWindow(MainViewModel viewModel, ResourceDictionary? resources)
    {
        if (resources != null)
            Resources.MergedDictionaries.Add(resources);
        InitializeComponent();
        DataContext = viewModel;
        ViewModel = viewModel;
        SourceInitialized += (_, _) => WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme);
        PreviewKeyDown += OnWindowPreviewKeyDown;
        GroupsListView.MouseDoubleClick += OnGroupsListDoubleClick;
        GroupsListView.PreviewKeyDown += OnGroupsListKeyDown;
        GroupsListView.MouseRightButtonUp += OnGroupsListRightClick;
        MotionProfile.PlayEntrance((FrameworkElement)Content);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            ViewModel.OpenSettingsCommand.Execute(null);
        }
    }

    private void OnGroupsListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindRowGroup(e.OriginalSource) is not Group group)
            return;

        ViewModel.SelectedGroup = group;
        var menu = new ContextMenu { PlacementTarget = GroupsListView };

        var renameItem = new MenuItem { Header = "Rename" };
        renameItem.Click += (_, _) =>
        {
            ViewModel.BeginRename(group);
            DashboardRenameBox.Focus();
            DashboardRenameBox.SelectAll();
        };
        menu.Items.Add(renameItem);

        var saveTemplateItem = new MenuItem
        {
            Header = "Save as template",
            IsEnabled = ViewModel.SaveGroupAsTemplateCommand.CanExecute(group),
        };
        saveTemplateItem.Click += (_, _) => ViewModel.SaveGroupAsTemplateCommand.Execute(group);
        menu.Items.Add(saveTemplateItem);

        if (group.HasSavedTabsToRestore)
        {
            var restoreItem = new MenuItem { Header = "Restore" };
            restoreItem.Click += (_, _) => ViewModel.RestoreGroupCommand.Execute(group);
            menu.Items.Add(restoreItem);
        }

        menu.Items.Add(new Separator());

        var deleteItem = new MenuItem { Header = "Delete" };
        deleteItem.Click += (_, _) => ViewModel.DeleteGroupCommand.Execute(group);
        menu.Items.Add(deleteItem);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnGroupsListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a row click opens: a double-click on blank list space must not
        // re-open whatever happens to be selected.
        if (FindRowGroup(e.OriginalSource) is Group group)
            ViewModel.OpenSelectedGroupCommand.Execute(group);
    }

    private void OnGroupsListKeyDown(object sender, KeyEventArgs e)
    {
        // A nested Open button owns its row-specific command parameter. Only
        // navigation-container Enter should fall back to the selected workspace.
        if (e.Key != Key.Enter || (e.OriginalSource is not ListViewItem
            && !ReferenceEquals(e.OriginalSource, GroupsListView)))
            return;
        if (ViewModel.SelectedGroup is Group group)
        {
            e.Handled = true;
            ViewModel.OpenSelectedGroupCommand.Execute(group);
        }
    }

    private void DashboardRenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ViewModel.CommitRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ViewModel.CancelRename();
        }
    }

    private Group? FindRowGroup(object source)
    {
        for (DependencyObject? current = source as DependencyObject; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is System.Windows.Controls.ListViewItem item)
                return item.Content as Group;
        }
        return null;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

public partial class MainWindow : Window
{
    private MainViewModel ViewModel { get; }
    private readonly CollectionViewSource _workspaces = new();
    private readonly CollectionViewSource _templates = new();
    private readonly CollectionViewSource _rules = new();
    private QuickSwitcherViewModel? _paletteVm;
    private IInputElement? _focusBeforePalette;
    private HwndSource? _hwndSource;
    private bool _registerReady;

    public MainWindow(MainViewModel viewModel)
        : this(viewModel, null)
    {
    }

    internal MainWindow(MainViewModel viewModel, ResourceDictionary? resources)
    {
        if (resources != null)
            Resources.MergedDictionaries.Add(resources);

        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;

        _workspaces.Source = viewModel.Groups;
        _templates.Source = viewModel.Templates;
        _rules.Source = viewModel.Rules;
        _workspaces.Filter += FilterWorkspace;
        _templates.Filter += FilterTemplate;
        _rules.Filter += FilterRule;
        GroupsListView.ItemsSource = _workspaces.View;
        TemplatesListView.ItemsSource = _templates.View;
        RulesListView.ItemsSource = _rules.View;
        _registerReady = true;

        SourceInitialized += OnSourceInitialized;
        Activated += OnWindowActivated;
        StateChanged += OnStateChanged;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        DashboardRenameBox.IsVisibleChanged += OnRenameBoxIsVisibleChanged;
        GroupsListView.MouseDoubleClick += OnGroupsListDoubleClick;
        GroupsListView.PreviewKeyDown += OnGroupsListKeyDown;
        GroupsListView.MouseRightButtonUp += OnGroupsListRightClick;
        TemplatesListView.MouseDoubleClick += OnTemplatesListDoubleClick;
        TemplatesListView.PreviewKeyDown += OnTemplatesListKeyDown;

        if (ViewModel.IsDesktopView)
            ViewModel.EnsureDesktopRadarLoaded(refresh: true);

        Closed += (_, _) =>
        {
            _registerReady = false;
            ClosePalette();
            Activated -= OnWindowActivated;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            DashboardRenameBox.IsVisibleChanged -= OnRenameBoxIsVisibleChanged;
            ViewModel.DisposeDesktopRadar();
            _workspaces.Filter -= FilterWorkspace;
            _templates.Filter -= FilterTemplate;
            _rules.Filter -= FilterRule;
            _workspaces.Source = null;
            _templates.Source = null;
            _rules.Source = null;
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }
        };

        MotionProfile.PlayEntrance((FrameworkElement)Content);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        ViewModel.RefreshSelectedGroupMemberTitles();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (MaximizeButton != null)
        {
            MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE739";
            MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var info = new NativeMethods.MONITORINFO { cbSize = (uint)Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                if (NativeMethods.GetMonitorInfo(monitor, ref info))
                {
                    var mmi = Marshal.PtrToStructure<NativeMethods.MINMAXINFO>(lParam);
                    mmi.ptMaxPosition.x = info.rcWork.left - info.rcMonitor.left;
                    mmi.ptMaxPosition.y = info.rcWork.top - info.rcMonitor.top;
                    mmi.ptMaxSize.x = info.rcWork.Width;
                    mmi.ptMaxSize.y = info.rcWork.Height;
                    Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
                    handled = true;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsRenaming) && ViewModel.IsRenaming && DashboardRenameBox.IsVisible)
        {
            FocusRenameBox();
        }
        else if (e.PropertyName == nameof(MainViewModel.ActiveSection) && ViewModel.IsDesktopView && ViewModel.DesktopRadar != null)
        {
            ViewModel.DesktopRadar.SearchText = RegisterSearch.Text;
        }
    }

    private void OnRenameBoxIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DashboardRenameBox.IsVisible && ViewModel.IsRenaming)
            FocusRenameBox();
    }

    private void FocusRenameBox()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (DashboardRenameBox.IsVisible)
            {
                DashboardRenameBox.Focus();
                Keyboard.Focus(DashboardRenameBox);
                DashboardRenameBox.SelectAll();
            }
        }));
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static bool Matches(string? value, string term) =>
        value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    private void FilterWorkspace(object sender, FilterEventArgs e)
    {
        string term = RegisterSearch.Text.Trim();
        if (e.Item is not Group group)
        {
            e.Accepted = false;
            return;
        }
        if (term.Length == 0)
        {
            e.Accepted = true;
            return;
        }
        e.Accepted = Matches(group.Name, term)
            || Matches(group.WorkspaceStatusSummary, term)
            || group.Members.Any(m => Matches(m.DisplayLabel, term) || Matches(m.ExePath, term));
    }

    private void FilterTemplate(object sender, FilterEventArgs e)
    {
        string term = RegisterSearch.Text.Trim();
        e.Accepted = e.Item is WorkspaceTemplate template
            && (term.Length == 0
                || Matches(template.Name, term)
                || Matches(template.SlotCountSummary, term)
                || template.Slots.Any(s => Matches(s.CustomLabel, term) || Matches(s.ExePath, term)));
    }

    private void FilterRule(object sender, FilterEventArgs e)
    {
        string term = RegisterSearch.Text.Trim();
        e.Accepted = e.Item is WorkspaceRule rule
            && (term.Length == 0
                || Matches(rule.Name, term)
                || Matches(rule.ExePath, term)
                || Matches(rule.TitleContains, term)
                || Matches(rule.Mode.ToString(), term));
    }

    private void RegisterSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_registerReady)
            return;
        _workspaces.View.Refresh();
        _templates.View.Refresh();
        _rules.View.Refresh();
        ViewModel.UpdateFilterEmptyStates(
            groupsEmpty: _workspaces.View.IsEmpty,
            templatesEmpty: _templates.View.IsEmpty,
            rulesEmpty: _rules.View.IsEmpty);
        if (ViewModel.IsDesktopView && ViewModel.DesktopRadar != null)
            ViewModel.DesktopRadar.SearchText = RegisterSearch.Text;
    }

    private void ClearFind_Click(object sender, RoutedEventArgs e)
    {
        RegisterSearch.Clear();
        RegisterSearch.Focus();
    }

    private void OpenPalette_Click(object sender, RoutedEventArgs e) => OpenPalette();

    private void OpenPalette()
    {
        if (PaletteOverlay.Visibility == Visibility.Visible)
        {
            ClosePalette();
            return;
        }

        _focusBeforePalette = Keyboard.FocusedElement;
        _paletteVm = new QuickSwitcherViewModel(
            getGroups: () => ViewModel.Groups.ToList(),
            getCommands: BuildPaletteCommands,
            getCurrentGroup: () => ViewModel.SelectedGroup);
        _paletteVm.ItemActivated += OnPaletteItemActivated;
        _paletteVm.Dismissed += OnPaletteDismissed;
        PaletteControl.DataContext = _paletteVm;
        PaletteOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() => PaletteControl.FocusSearchBox()));
    }

    private void ClosePalette()
    {
        bool wasVisible = PaletteOverlay.Visibility == Visibility.Visible;
        if (_paletteVm != null)
        {
            _paletteVm.ItemActivated -= OnPaletteItemActivated;
            _paletteVm.Dismissed -= OnPaletteDismissed;
            _paletteVm = null;
        }
        PaletteControl.DataContext = null;
        PaletteOverlay.Visibility = Visibility.Collapsed;

        IInputElement? restoreTarget = _focusBeforePalette;
        _focusBeforePalette = null;
        if (wasVisible && restoreTarget is FrameworkElement { IsLoaded: true, IsVisible: true, Focusable: true } uiTarget)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                if (uiTarget.IsLoaded && uiTarget.IsVisible)
                    Keyboard.Focus(uiTarget);
            }));
        }
    }

    private IReadOnlyList<QuickSwitcherCommand> BuildPaletteCommands() => new[]
    {
        new QuickSwitcherCommand("cmd.new-workspace", "New workspace", () => ViewModel.NewGroupCommand.Execute(null), "Ctrl+N"),
        new QuickSwitcherCommand("cmd.capture", "Capture windows", () => { if (ViewModel.CaptureCommand.CanExecute(null)) ViewModel.CaptureCommand.Execute(null); }, ViewModel.CaptureShortcutLabel),
        new QuickSwitcherCommand("cmd.view-workspaces", "Go to Workspaces", () => ViewModel.ShowWorkspacesCommand.Execute(null), "Ctrl+1"),
        new QuickSwitcherCommand("cmd.view-desktop", "Go to Live Desktop Radar", () => ViewModel.ShowDesktopCommand.Execute(null), "Ctrl+2"),
        new QuickSwitcherCommand("cmd.view-templates", "Go to Templates", () => ViewModel.ShowTemplatesCommand.Execute(null), "Ctrl+3"),
        new QuickSwitcherCommand("cmd.view-rules", "Go to Automation Rules", () => ViewModel.ShowRulesCommand.Execute(null), "Ctrl+4"),
        new QuickSwitcherCommand("cmd.cycle-theme", "Cycle theme (Obsidian Dark / Drafting Light / Follow System)", () => ViewModel.CycleThemeCommand.Execute(null)),
        new QuickSwitcherCommand("cmd.settings", "Open Settings", () => ViewModel.OpenSettingsCommand.Execute(null), "Ctrl+,"),
    };

    private void OnPaletteItemActivated(object? sender, QuickSwitcherMatch match)
    {
        ClosePalette();
        switch (match.Kind)
        {
            case QuickSwitcherItemKind.Tab when match.Group != null && match.Tab != null:
                ViewModel.FocusMemberCommand.Execute(new InspectorMemberItem(match.Group, match.Tab, false));
                break;
            case QuickSwitcherItemKind.Workspace when match.Group != null:
                ViewModel.SelectedGroup = match.Group;
                ViewModel.OpenSelectedGroupCommand.Execute(match.Group);
                break;
            case QuickSwitcherItemKind.Command:
                match.Command?.Execute();
                break;
        }
    }

    private void OnPaletteDismissed(object? sender, EventArgs e) => ClosePalette();

    private void PaletteOverlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, PaletteOverlay))
        {
            ClosePalette();
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (PaletteOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape || (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control))
            {
                ClosePalette();
                e.Handled = true;
            }
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.K:
                    e.Handled = true;
                    OpenPalette();
                    return;
                case Key.OemComma:
                    e.Handled = true;
                    ViewModel.OpenSettingsCommand.Execute(null);
                    return;
                case Key.F:
                    e.Handled = true;
                    RegisterSearch.Focus();
                    RegisterSearch.SelectAll();
                    return;
                case Key.N:
                    e.Handled = true;
                    ViewModel.NewGroupCommand.Execute(null);
                    return;
                case Key.D1:
                    e.Handled = true;
                    ViewModel.ShowWorkspacesCommand.Execute(null);
                    return;
                case Key.D2:
                    e.Handled = true;
                    ViewModel.ShowDesktopCommand.Execute(null);
                    return;
                case Key.D3:
                    e.Handled = true;
                    ViewModel.ShowTemplatesCommand.Execute(null);
                    return;
                case Key.D4:
                    e.Handled = true;
                    ViewModel.ShowRulesCommand.Execute(null);
                    return;
            }
        }

        if (e.Key == Key.Escape && RegisterSearch.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            RegisterSearch.Clear();
        }
    }

    private void OnGroupsListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindRowItem<Group>(e.OriginalSource) is not Group group)
            return;
        ViewModel.SelectedGroup = group;
        var menu = new ContextMenu { PlacementTarget = GroupsListView };

        var open = new MenuItem { Header = "Open workspace" };
        open.Click += (_, _) => ViewModel.OpenSelectedGroupCommand.Execute(group);
        menu.Items.Add(open);

        var rename = new MenuItem { Header = "Rename" };
        rename.Click += (_, _) =>
        {
            ViewModel.BeginRename(group);
            DashboardRenameBox.Focus();
            DashboardRenameBox.SelectAll();
        };
        menu.Items.Add(rename);

        var save = new MenuItem
        {
            Header = "Save as template",
            IsEnabled = ViewModel.SaveGroupAsTemplateCommand.CanExecute(group),
        };
        save.Click += (_, _) => ViewModel.SaveGroupAsTemplateCommand.Execute(group);
        menu.Items.Add(save);

        if (group.HasSavedTabsToRestore)
        {
            var restore = new MenuItem { Header = "Restore saved windows" };
            restore.Click += (_, _) => ViewModel.RestoreGroupCommand.Execute(group);
            menu.Items.Add(restore);
        }

        menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "Delete" };
        delete.Click += (_, _) => ViewModel.DeleteGroupCommand.Execute(group);
        menu.Items.Add(delete);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnGroupsListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindRowItem<Group>(e.OriginalSource) is Group group)
            ViewModel.OpenSelectedGroupCommand.Execute(group);
    }

    private void OnTemplatesListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindRowItem<WorkspaceTemplate>(e.OriginalSource) is WorkspaceTemplate template)
            ViewModel.RestoreTemplateCommand.Execute(template);
    }

    private void OnGroupsListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not ListViewItem && !ReferenceEquals(e.OriginalSource, GroupsListView))
            return;
        if (e.Key == Key.Enter && ViewModel.SelectedGroup is Group group)
        {
            e.Handled = true;
            ViewModel.OpenSelectedGroupCommand.Execute(group);
        }
        else if (e.Key == Key.F2 && ViewModel.SelectedGroup is Group renameGroup)
        {
            e.Handled = true;
            ViewModel.BeginRename(renameGroup);
        }
    }

    private void OnTemplatesListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not ListViewItem && !ReferenceEquals(e.OriginalSource, TemplatesListView))
            return;
        if (e.Key == Key.Enter && ViewModel.SelectedTemplate is WorkspaceTemplate template)
        {
            e.Handled = true;
            ViewModel.RestoreTemplateCommand.Execute(template);
        }
        else if (e.Key == Key.F2 && ViewModel.SelectedTemplate is WorkspaceTemplate renameTemplate)
        {
            e.Handled = true;
            ViewModel.BeginRename(renameTemplate);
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

    private static T? FindRowItem<T>(object source) where T : class
    {
        for (DependencyObject? current = source as DependencyObject; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListViewItem item)
                return item.Content as T;
        }
        return null;
    }
}

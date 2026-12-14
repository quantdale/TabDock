using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

public partial class ContainerWindow
{
    internal bool PrepareMemberForTransfer(CapturedWindow member)
    {
        if (member == null)
            return false;

        if (IsSplitMember(member))
        {
            LiveComposite? owner = _splitController.FindCompositeForMember(member);
            CapturedWindow? survivor = owner?.Members.FirstOrDefault(m => !ReferenceEquals(m, member));
            ExitSplit(keepActive: survivor, compositeId: owner?.CompositeId);
        }

        return !IsSplitMember(member);
    }

    internal bool PrepareTargetForTransferredTab(CapturedWindow member)
    {
        if (member == null)
            return false;

        if (!IsSplitPresented || IsSplitMember(member))
            return true;

        if (!_shepherd.IsCurrentCapturedWindow(member))
        {
            DiagnosticRuntime.Record("split.suspend", _containerHwnd, member.Hwnd,
                group: Group.Id.ToString("N"), action: "transfer-into-split", result: "target-identity-rejected");
            return false;
        }

        if (!_splitController.SuspendForGuest(member))
        {
            LayoutSplitPanes();
            DiagnosticRuntime.Record("split.suspend", _containerHwnd, member.Hwnd,
                group: Group.Id.ToString("N"), action: "transfer-into-split", result: "recovery-pending-pair-retained");
            return false;
        }

        DisarmSplitPresentationSettle();
        HideSplitDividerPopup();
        _constraintDirty = true;
        _paneContainment.InvalidateAll();
        _log.Log($"SPLIT[suspend] transfer guest=0x{member.Hwnd.ToInt64():X} pair=dormant");
        DiagnosticRuntime.Record("split.suspend", _containerHwnd, member.Hwnd,
            group: Group.Id.ToString("N"), action: "transfer-into-split", result: "pair-suspended");
        return true;
    }

    internal void ActivateTransferredTab(CapturedWindow member)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();

        if (member != null && ReferenceEquals(ShepherdActiveWindow, member))
        {
            LayoutShepherdActiveWindow();
            _shepherd.SetForeground(member);
        }
    }

    internal void RollbackFailedTransferPresentation()
    {
        SyncShepherdActiveWindow();
        RelayoutGuests();
    }

    internal void RestoreSourcePresentationAfterFailedTransfer()
    {
        SyncShepherdActiveWindow();
        RelayoutGuests();
    }

    internal bool IsMemberVisibleInPresentation(CapturedWindow member)
    {
        if (member == null)
            return false;
        if (ReferenceEquals(ShepherdActiveWindow, member))
            return true;
        if (IsSplitPresented && _splitController.IsPresentedMember(member))
            return true;
        return _shepherd.IsWindowVisible(member);
    }

    internal bool ActivateMemberFromExternal(CapturedWindow member)
    {
        if (member == null)
            return false;

        TabViewModel? tab = _viewModel.Tabs.FirstOrDefault(t => ReferenceEquals(t.Model, member));
        if (tab == null)
            return false;

        if (IsSplitPresented && IsSplitMember(member))
            FocusSplitMember(tab);
        else
            _viewModel.SetActiveTab(tab);

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        return true;
    }

    private void ConfigureTabMenuItems(ContextMenu menu, TabViewModel? initiatingTab)
    {
        var stale = menu.Items.OfType<Control>()
            .Where(item => item.Tag is string s && s.StartsWith("TAB-", StringComparison.Ordinal))
            .ToList();
        foreach (Control item in stale)
            menu.Items.Remove(item);

        if (initiatingTab == null)
            return;

        // Insert tab management actions immediately after any SPLIT-* entries.
        int insertIndex = 0;
        while (insertIndex < menu.Items.Count
            && menu.Items[insertIndex] is Control c
            && c.Tag is string tag
            && tag.StartsWith("SPLIT-", StringComparison.Ordinal))
        {
            insertIndex++;
        }

        var renameItem = new MenuItem
        {
            Header = "Rename tab",
            Tag = "TAB-RENAME",
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(renameItem, "TabRename");
        renameItem.Click += (_, _) => BeginTabRename(initiatingTab);
        menu.Items.Insert(insertIndex++, renameItem);

        if (initiatingTab.HasCustomLabel)
        {
            var resetItem = new MenuItem
            {
                Header = "Reset title",
                Tag = "TAB-RESET-TITLE",
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(resetItem, "TabResetTitle");
            resetItem.Click += (_, _) => _viewModel.SetTabCustomLabel(initiatingTab, null);
            menu.Items.Insert(insertIndex++, resetItem);
        }

        bool currentlyPinned = initiatingTab.IsPinned;
        var pinItem = new MenuItem
        {
            Header = currentlyPinned ? "Unpin tab" : "Pin tab",
            Tag = "TAB-PIN",
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(pinItem, "TabPin");
        pinItem.Click += (_, _) => _viewModel.SetTabPinned(initiatingTab, !currentlyPinned);
        menu.Items.Insert(insertIndex++, pinItem);

        var moveSubmenu = new MenuItem
        {
            Header = "Move to workspace",
            Tag = "TAB-MOVE",
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(moveSubmenu, "MoveToWorkspace");

        var otherGroups = _manager.Groups.Where(g => !ReferenceEquals(g, Group)).ToList();
        foreach (Group targetGroup in otherGroups)
        {
            Group capturedTarget = targetGroup;
            var groupItem = new MenuItem { Header = capturedTarget.Name };
            groupItem.Click += (_, _) =>
                TabTransferRequested?.Invoke(this, new TabTransferRequestedEventArgs(Group, capturedTarget, initiatingTab.Model));
            moveSubmenu.Items.Add(groupItem);
        }

        if (otherGroups.Count > 0)
            moveSubmenu.Items.Add(new Separator());

        var newWorkspaceItem = new MenuItem { Header = "+ New workspace" };
        System.Windows.Automation.AutomationProperties.SetAutomationId(newWorkspaceItem, "MoveToNewWorkspace");
        newWorkspaceItem.Click += (_, _) =>
            TabTransferRequested?.Invoke(this, new TabTransferRequestedEventArgs(Group, null, initiatingTab.Model));
        moveSubmenu.Items.Add(newWorkspaceItem);
        menu.Items.Insert(insertIndex++, moveSubmenu);

        menu.Items.Insert(insertIndex++, new Separator { Tag = "TAB-SEP-TOP" });

        bool hasOtherUnpinned = _viewModel.Tabs.Any(t => !ReferenceEquals(t, initiatingTab) && !t.IsPinned);
        var detachOthers = new MenuItem
        {
            Header = "Detach others",
            Tag = "TAB-DETACH-OTHERS",
            IsEnabled = hasOtherUnpinned,
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(detachOthers, "DetachOthers");
        detachOthers.Click += (_, _) => _viewModel.DetachOtherUnpinnedTabs(initiatingTab);

        var closeOthers = new MenuItem
        {
            Header = "Close others",
            Tag = "TAB-CLOSE-OTHERS",
            IsEnabled = hasOtherUnpinned,
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(closeOthers, "CloseOthers");
        closeOthers.Click += (_, _) => _viewModel.CloseOtherUnpinnedTabs(initiatingTab);

        menu.Items.Add(new Separator { Tag = "TAB-SEP-BULK" });
        menu.Items.Add(detachOthers);
        menu.Items.Add(closeOthers);
    }

    private void HandleMiddleClickTab(TabViewModel tab)
    {
        MiddleClickTabAction action = _settings?.Current.TabBehavior.MiddleClickAction ?? MiddleClickTabAction.Detach;
        switch (action)
        {
            case MiddleClickTabAction.Detach:
                _viewModel.DetachTabManually(tab);
                break;
            case MiddleClickTabAction.Close:
                _viewModel.RequestCloseTab(tab);
                break;
            case MiddleClickTabAction.None:
                break;
        }
    }

    private bool HandleF2Rename()
    {
        if (Keyboard.FocusedElement is TextBox)
            return false;

        if (Keyboard.FocusedElement is DependencyObject focused)
        {
            // Check TabsListBox BEFORE WorkspaceControlsStrip: in the unified bar,
            // TabsListBox lives inside CaptionBand, so checking CaptionBand first
            // would shadow F2 tab rename.
            if (ItemsControl.ContainerFromElement(TabsListBox, focused) is ListBoxItem item)
            {
                TabViewModel? target = ResolveTabFromStripItem(item.DataContext, focused);
                if (target != null)
                {
                    BeginTabRename(target);
                    return true;
                }
            }

            if (IsDescendantOf(focused, WorkspaceControlsStrip))
            {
                BeginRename();
                return true;
            }
        }

        if (_viewModel.ActiveTab != null && !IsSplitPresented)
        {
            BeginTabRename(_viewModel.ActiveTab);
            return true;
        }

        BeginRename();
        return true;
    }

    private TabViewModel? ResolveTabFromStripItem(object? dataContext, DependencyObject? focused)
    {
        if (dataContext is TabViewModel tab)
            return tab;

        if (dataContext is SplitCompositeViewModel composite)
        {
            for (DependencyObject? cur = focused; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is Border { Tag: string tag })
                {
                    TabViewModel? slot = ResolveCompositeSlot(composite, tag);
                    if (slot != null)
                        return slot;
                }
            }
            foreach (TabViewModel m in composite.Members)
            {
                if (ReferenceEquals(_splitController.Foreground, m.Model))
                    return m;
            }
            return composite.Left;
        }

        return null;
    }

    internal void BeginTabRename(TabViewModel tab)
    {
        if (tab == null || !_viewModel.Tabs.Contains(tab))
            return;

        if (_renamingTab != null && !ReferenceEquals(_renamingTab, tab))
            _renamingTab.IsRenaming = false;

        _renamingTab = tab;
        tab.IsRenaming = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!tab.IsRenaming)
                return;

            TextBox? box = FindTabRenameBox(tab);
            if (box == null)
            {
                tab.IsRenaming = false;
                if (ReferenceEquals(_renamingTab, tab))
                    _renamingTab = null;
                return;
            }

            box.Text = tab.Title;
            box.Focus();
            Keyboard.Focus(box);
            box.SelectAll();
        }));
    }

    internal TextBox? FindTabRenameBox(TabViewModel tab)
    {
        DependencyObject? container = TabsListBox.ItemContainerGenerator.ContainerFromItem(tab);
        if (container != null)
            return FindVisualDescendant<TextBox>(container, "TabRenameBox");

        SplitCompositeViewModel? composite = _viewModel.DisplayTabs
            .OfType<SplitCompositeViewModel>()
            .FirstOrDefault(c => c.Members.Any(m => ReferenceEquals(m, tab)));
        if (composite == null)
            return null;

        DependencyObject? compositeContainer = TabsListBox.ItemContainerGenerator.ContainerFromItem(composite);
        if (compositeContainer == null)
            return null;

        return FindVisualDescendant<TextBox>(compositeContainer, tb => ReferenceEquals(tb.DataContext, tab));
    }

    private void TabRenameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.DataContext is not TabViewModel tab)
            return;

        if (e.Key == Key.Enter)
        {
            CommitTabRename(tab, box);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelTabRename(tab);
            e.Handled = true;
        }
    }

    private bool _cancelingTabRename;

    private void TabRenameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_cancelingTabRename)
        {
            _cancelingTabRename = false;
            return;
        }
        if (sender is TextBox box && box.DataContext is TabViewModel tab)
            CommitTabRename(tab, box);
    }

    private void CommitTabRename(TabViewModel tab, TextBox box)
    {
        if (!tab.IsRenaming)
            return;

        tab.IsRenaming = false;
        if (ReferenceEquals(_renamingTab, tab))
            _renamingTab = null;

        _viewModel.SetTabCustomLabel(tab, box.Text);
        RestoreFocusToTabItem(tab);
    }

    private void CancelTabRename(TabViewModel tab)
    {
        if (!tab.IsRenaming)
            return;

        _cancelingTabRename = true;
        try
        {
            tab.IsRenaming = false;
            if (ReferenceEquals(_renamingTab, tab))
                _renamingTab = null;

            RestoreFocusToTabItem(tab);
        }
        finally
        {
            _cancelingTabRename = false;
        }
    }

    private void RestoreFocusToTabItem(TabViewModel tab)
    {
        if (TabsListBox.ItemContainerGenerator.ContainerFromItem(tab) is ListBoxItem item)
        {
            item.Focus();
            return;
        }

        SplitCompositeViewModel? composite = _viewModel.DisplayTabs
            .OfType<SplitCompositeViewModel>()
            .FirstOrDefault(c => c.Members.Any(m => ReferenceEquals(m, tab)));
        if (composite != null
            && TabsListBox.ItemContainerGenerator.ContainerFromItem(composite) is DependencyObject compositeContainer)
        {
            string? sideTag = ResolveCompositeSlotTag(composite, tab);
            Border? slotBorder = sideTag != null
                ? FindVisualDescendant<Border>(compositeContainer, b => b.Tag is string s && s == sideTag)
                : null;
            if (slotBorder != null)
            {
                slotBorder.Focus();
                return;
            }
        }

        TabsListBox.Focus();
    }

    internal static string? ResolveCompositeSlotTag(SplitCompositeViewModel composite, TabViewModel tab)
    {
        if (ReferenceEquals(composite.Left, tab))
            return "LEFT";
        if (ReferenceEquals(composite.Right, tab))
            return "RIGHT";
        if (ReferenceEquals(composite.Third, tab))
            return "SLOT2";
        if (ReferenceEquals(composite.Fourth, tab))
            return "SLOT3";
        return null;
    }

    private void TabsListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ScrollViewer? scrollViewer = FindVisualDescendant<ScrollViewer>(TabsListBox);
        if (scrollViewer == null || scrollViewer.ScrollableWidth <= 0)
            return;

        double targetOffset = Math.Clamp(
            scrollViewer.HorizontalOffset - e.Delta,
            0,
            scrollViewer.ScrollableWidth);
        scrollViewer.ScrollToHorizontalOffset(targetOffset);
        e.Handled = true;
    }

    private void TabOverflowButton_Click(object sender, RoutedEventArgs e)
    {
        TabOverflowContextMenu.Items.Clear();

        if (_viewModel.Tabs.Count == 0)
        {
            TabOverflowContextMenu.Items.Add(new MenuItem { Header = "No tabs", IsEnabled = false });
        }
        else
        {
            foreach (TabViewModel tab in _viewModel.Tabs)
            {
                TabViewModel captured = tab;
                string prefix = captured.IsPinned ? "[Pin] " : string.Empty;
                var item = new MenuItem
                {
                    Header = prefix + captured.Title,
                    IsCheckable = true,
                    IsChecked = ReferenceEquals(_viewModel.ActiveTab, captured),
                };
                item.Click += (_, _) =>
                {
                    if (IsSplitPresented && IsSplitMember(captured.Model))
                        FocusSplitMember(captured);
                    else
                        _viewModel.SetActiveTab(captured);

                    if (TabsListBox.Items.Contains(captured))
                        TabsListBox.ScrollIntoView(captured);
                };
                TabOverflowContextMenu.Items.Add(item);
            }
        }

        if (!IsLoaded || _containerHwnd == IntPtr.Zero || TabOverflowContextMenu.IsOpen)
            return;

        TabOverflowContextMenu.PlacementTarget = TabOverflowButton;
        TabOverflowContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsLoaded || _containerHwnd == IntPtr.Zero || TabOverflowContextMenu.IsOpen)
                return;
            BeginChromePopup();
            TabOverflowContextMenu.IsOpen = true;
            if (!TabOverflowContextMenu.IsOpen)
                EndChromePopup();
        }));
    }

    private void TabOverflowContextMenu_Closed(object? sender, RoutedEventArgs e) => EndChromePopup();

    private static bool TryGetDigitShortcutIndex(Key key, out int visibleIndex)
    {
        if (key >= Key.D1 && key <= Key.D9)
        {
            visibleIndex = key - Key.D1;
            return true;
        }
        if (key >= Key.NumPad1 && key <= Key.NumPad9)
        {
            visibleIndex = key - Key.NumPad1;
            return true;
        }
        visibleIndex = -1;
        return false;
    }

    internal bool ActivateVisibleTabAt(int visibleIndex)
    {
        if (visibleIndex < 0 || visibleIndex >= _viewModel.DisplayTabs.Count)
            return false;

        object displayItem = _viewModel.DisplayTabs[visibleIndex];
        TabViewModel? target = displayItem switch
        {
            TabViewModel tab => tab,
            SplitCompositeViewModel composite => composite.Left,
            _ => null,
        };
        if (target == null)
            return false;

        if (!_shepherd.IsCurrentCapturedWindow(target.Model))
            return false;

        if (IsSplitPresented && IsSplitMember(target.Model))
            FocusSplitMember(target);
        else
            _viewModel.SetActiveTab(target);

        return true;
    }

    internal void OpenQuickSwitcher()
    {
        if (QuickSwitcherOverlay.IsOpen)
        {
            QuickSwitcherControl.FocusSearchBox();
            return;
        }

        _preQuickSwitcherFocus = Keyboard.FocusedElement;
        var vm = new QuickSwitcherViewModel(
            getGroups: () => _manager.Groups.ToArray(),
            getCommands: BuildQuickSwitcherCommands,
            getCurrentGroup: () => Group,
            getMruTicks: () => _tabMruTicks);
        vm.ItemActivated += QuickSwitcher_ItemActivated;
        vm.Dismissed += QuickSwitcher_Dismissed;

        _quickSwitcherVm = vm;
        QuickSwitcherControl.DataContext = vm;

        BeginChromePopup();
        bool containerRaised = false;
        try
        {
            if (_containerHwnd != IntPtr.Zero)
            {
                _shepherd.RaiseContainerForChrome(_containerHwnd);
                containerRaised = true;
            }

            QuickSwitcherOverlay.IsOpen = true;
            if (!QuickSwitcherOverlay.IsOpen)
                CleanupFailedQuickSwitcherOpen(containerRaised);
        }
        catch
        {
            if (!QuickSwitcherOverlay.IsOpen)
                CleanupFailedQuickSwitcherOpen(containerRaised);
            else
                CloseQuickSwitcher(restoreFocus: false);
            throw;
        }
    }

    private void CleanupFailedQuickSwitcherOpen(bool containerRaised)
    {
        if (containerRaised && _containerHwnd != IntPtr.Zero)
            _shepherd.RestoreContainerFromChrome(_containerHwnd);
        EndChromePopup();
        DetachQuickSwitcherViewModel();
    }

    private IReadOnlyList<QuickSwitcherCommand> BuildQuickSwitcherCommands()
    {
        var commands = new List<QuickSwitcherCommand>
        {
            new("add-windows", "Add windows to workspace", OpenCapturePanel),
            new("new-workspace", "New workspace", () => NewGroupRequested?.Invoke(this, EventArgs.Empty)),
            new("settings", "Settings", () => SettingsRequested?.Invoke(this, EventArgs.Empty), "Ctrl+,"),
            new("rename-workspace", "Rename workspace", BeginRename, "F2"),
        };

        TabViewModel? active = _viewModel.ActiveTab;
        if (active != null)
        {
            commands.Add(new QuickSwitcherCommand(
                "rename-tab",
                $"Rename tab: {active.Title}",
                () => BeginTabRename(active),
                "F2"));
            commands.Add(new QuickSwitcherCommand(
                "toggle-pin",
                active.IsPinned ? $"Unpin tab: {active.Title}" : $"Pin tab: {active.Title}",
                () => _viewModel.SetTabPinned(active, !active.IsPinned)));
        }

        return commands;
    }

    private void QuickSwitcherOverlay_Opened(object? sender, EventArgs e)
    {
        if (_containerHwnd != IntPtr.Zero
            && PresentationSource.FromVisual(QuickSwitcherControl) is HwndSource popupSource
            && popupSource.Handle != IntPtr.Zero)
        {
            IntPtr popupHwnd = popupSource.Handle;
            if (IsSplitPresented && _splitController.PresentedMembers.Count > 0)
            {
                IReadOnlyList<CapturedWindow> ordered = GetOrderedPresentedSplitMembers();
                _shepherd.PairGuestsBelowPopup(_containerHwnd, popupHwnd, ordered);
            }
            else if (ShepherdActiveWindow is { } active && NativeMethods.IsWindowVisible(active.Hwnd))
            {
                _shepherd.PairGuestsBelowPopup(_containerHwnd, popupHwnd, active);
            }
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (QuickSwitcherOverlay.IsOpen)
                QuickSwitcherControl.FocusSearchBox();
        }));
    }

    private void QuickSwitcherOverlay_Closed(object? sender, EventArgs e)
    {
        DetachQuickSwitcherViewModel();
        if (_containerHwnd != IntPtr.Zero)
            _shepherd.RestoreContainerFromChrome(_containerHwnd);
        EndChromePopup();

        IInputElement? restoreTarget = _preQuickSwitcherFocus;
        _preQuickSwitcherFocus = null;
        if (restoreTarget is UIElement ui && ui.IsVisible && ui.Focusable)
            ui.Focus();
        else if (IsLoaded)
            TabsListBox.Focus();
    }

    private void QuickSwitcher_Dismissed(object? sender, EventArgs e)
    {
        CloseQuickSwitcher(restoreFocus: true);
    }

    private void QuickSwitcher_ItemActivated(object? sender, QuickSwitcherMatch match)
    {
        CloseQuickSwitcher(restoreFocus: false);

        switch (match.Kind)
        {
            case QuickSwitcherItemKind.Tab when match.Group != null && match.Tab != null:
                if (ReferenceEquals(match.Group, Group))
                    ActivateMemberFromExternal(match.Tab);
                else
                    TabActivationRequested?.Invoke(this, new TabActivationRequestedEventArgs(match.Group, match.Tab));
                break;

            case QuickSwitcherItemKind.Workspace when match.Group != null:
                GroupSelectedRequested?.Invoke(this, new GroupSelectionEventArgs(match.Group));
                break;

            case QuickSwitcherItemKind.Command when match.Command != null:
                match.Command.Execute();
                break;
        }
    }

    internal void CloseQuickSwitcher(bool restoreFocus = true)
    {
        if (!restoreFocus)
            _preQuickSwitcherFocus = null;
        if (QuickSwitcherOverlay.IsOpen)
            QuickSwitcherOverlay.IsOpen = false;
        else
            DetachQuickSwitcherViewModel();
    }

    private void DetachQuickSwitcherViewModel()
    {
        if (_quickSwitcherVm != null)
        {
            _quickSwitcherVm.ItemActivated -= QuickSwitcher_ItemActivated;
            _quickSwitcherVm.Dismissed -= QuickSwitcher_Dismissed;
            _quickSwitcherVm = null;
        }
        QuickSwitcherControl.DataContext = null;
    }

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        for (DependencyObject? cur = element; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, ancestor))
                return true;
        }
        return false;
    }

    private static T? FindVisualDescendant<T>(DependencyObject root, string? name = null) where T : DependencyObject
    {
        return FindVisualDescendant<T>(root, match => name == null || (match is FrameworkElement fe && fe.Name == name));
    }

    private static T? FindVisualDescendant<T>(DependencyObject root, Func<T, bool> predicate) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && predicate(match))
                return match;
            T? nested = FindVisualDescendant(child, predicate);
            if (nested != null)
                return nested;
        }
        return null;
    }
}

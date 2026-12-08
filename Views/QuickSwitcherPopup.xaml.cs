using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

public partial class QuickSwitcherPopup : UserControl
{
    public QuickSwitcherPopup()
    {
        InitializeComponent();
    }

    public QuickSwitcherViewModel? ViewModel => DataContext as QuickSwitcherViewModel;

    public void FocusSearchBox()
    {
        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        SearchBox.SelectAll();
    }

    private void QuickSwitcherPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        QuickSwitcherViewModel? vm = ViewModel;
        if (vm == null)
            return;

        if (e.Key == Key.Down)
        {
            vm.MoveSelection(1);
            ScrollSelectedIntoView(vm);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            vm.MoveSelection(-1);
            ScrollSelectedIntoView(vm);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            vm.ActivateSelected();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            vm.Cancel();
            e.Handled = true;
        }
    }

    private void ResultsList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        QuickSwitcherViewModel? vm = ViewModel;
        if (vm == null)
            return;

        if (ItemsControl.ContainerFromElement(ResultsList, e.OriginalSource as DependencyObject) is ListBoxItem item
            && item.DataContext is QuickSwitcherMatch match)
        {
            vm.SelectedItem = match;
            vm.ActivateSelected();
            e.Handled = true;
        }
    }

    private void ScrollSelectedIntoView(QuickSwitcherViewModel vm)
    {
        if (vm.SelectedItem != null)
            ResultsList.ScrollIntoView(vm.SelectedItem);
    }
}

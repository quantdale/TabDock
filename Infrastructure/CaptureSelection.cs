using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TabDock.ViewModels;

namespace TabDock.Infrastructure;

/// <summary>
/// Maps capture-row keyboard Space and full-row mouse clicks to checked state,
/// and double-clicks to immediate capture when allowed.
/// </summary>
public static class CaptureSelection
{
    public static readonly DependencyProperty EnableRowKeyboardProperty = DependencyProperty.RegisterAttached(
        "EnableRowKeyboard", typeof(bool), typeof(CaptureSelection), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnableRowKeyboard(DependencyObject element) => (bool)element.GetValue(EnableRowKeyboardProperty);
    public static void SetEnableRowKeyboard(DependencyObject element, bool value) => element.SetValue(EnableRowKeyboardProperty, value);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not ListBox list)
            return;
        list.PreviewKeyDown -= OnPreviewKeyDown;
        list.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
        if ((bool)e.NewValue)
        {
            list.PreviewKeyDown += OnPreviewKeyDown;
            list.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        }
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Only the navigation container needs forwarding. A focused checkbox
        // already owns native Space semantics; intercepting it would toggle twice.
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None
            || e.OriginalSource is not ListBoxItem item
            || !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), sender)
            || item.DataContext is not CapturePickerViewModel.WindowInfo candidate)
            return;

        if (!e.IsRepeat && candidate.IsCapturable)
            candidate.IsSelected = !candidate.IsSelected;
        e.Handled = true;
    }

    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject source)
            return;

        // Let CheckBox / Button handle their own click without double-toggling.
        ListBoxItem? item = null;
        for (DependencyObject? cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ToggleButton or Button)
                return;
            if (cur is ListBoxItem lbi)
            {
                item = lbi;
                break;
            }
        }

        if (item == null
            || !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), list)
            || item.DataContext is not CapturePickerViewModel.WindowInfo candidate)
        {
            return;
        }

        item.Focus();
        if (!candidate.IsCapturable)
        {
            e.Handled = true;
            return;
        }
        if (e.ClickCount >= 2)
        {
            candidate.IsSelected = true;
            if (list.DataContext is CapturePickerViewModel vm
                && vm.GroupSelectedCommand.CanExecute(null))
            {
                vm.GroupSelectedCommand.Execute(null);
            }
        }
        else
        {
            candidate.IsSelected = !candidate.IsSelected;
        }
        e.Handled = true;
    }
}

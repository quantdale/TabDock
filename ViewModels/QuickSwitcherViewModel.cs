using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

/// <summary>
/// Keyboard-first read-only ViewModel for the Ctrl+K Quick Switcher popup.
/// Filters captured tabs across all workspaces, workspaces themselves, and
/// common commands using <see cref="TabSearchPolicy"/> without mutating
/// <see cref="Group.Members"/>.
/// </summary>
public sealed class QuickSwitcherViewModel : ViewModelBase
{
    private readonly Func<IReadOnlyList<Group>> _getGroups;
    private readonly Func<IReadOnlyList<QuickSwitcherCommand>> _getCommands;
    private readonly Func<Group?> _getCurrentGroup;
    private readonly Func<IReadOnlyDictionary<CapturedWindow, long>?>? _getMruTicks;

    private string _query = string.Empty;
    private int _selectedIndex = -1;
    private QuickSwitcherMatch? _selectedItem;

    public QuickSwitcherViewModel(
        Func<IReadOnlyList<Group>> getGroups,
        Func<IReadOnlyList<QuickSwitcherCommand>>? getCommands = null,
        Func<Group?>? getCurrentGroup = null,
        Func<IReadOnlyDictionary<CapturedWindow, long>?>? getMruTicks = null)
    {
        _getGroups = getGroups ?? throw new ArgumentNullException(nameof(getGroups));
        _getCommands = getCommands ?? (() => Array.Empty<QuickSwitcherCommand>());
        _getCurrentGroup = getCurrentGroup ?? (() => null);
        _getMruTicks = getMruTicks;
        RefreshResults();
    }

    public ObservableCollection<QuickSwitcherMatch> Results { get; } = new();

    public string Query
    {
        get => _query;
        set
        {
            string normalized = value ?? string.Empty;
            if (SetProperty(ref _query, normalized))
                RefreshResults();
        }
    }

    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            int clamped = Results.Count == 0 ? -1 : Math.Clamp(value, 0, Results.Count - 1);
            if (SetProperty(ref _selectedIndex, clamped))
                SelectedItem = clamped >= 0 ? Results[clamped] : null;
        }
    }

    public QuickSwitcherMatch? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                int idx = value == null ? -1 : Results.IndexOf(value);
                if (idx != _selectedIndex)
                    SetProperty(ref _selectedIndex, idx, nameof(SelectedIndex));
            }
        }
    }

    public bool HasResults => Results.Count > 0;

    public string EmptyStateText => string.IsNullOrWhiteSpace(_query)
        ? "No tabs or commands"
        : "No matches";

    public event EventHandler<QuickSwitcherMatch>? ItemActivated;
    public event EventHandler? Dismissed;

    public void RefreshResults()
    {
        IReadOnlyList<Group> groups = _getGroups();
        IReadOnlyList<QuickSwitcherCommand> commands = _getCommands();
        Group? currentGroup = _getCurrentGroup();
        IReadOnlyDictionary<CapturedWindow, long>? mru = _getMruTicks?.Invoke();

        IReadOnlyList<QuickSwitcherMatch> ranked = TabSearchPolicy.Rank(
            _query,
            groups,
            commands,
            currentGroup,
            mru);

        Results.Clear();
        foreach (QuickSwitcherMatch match in ranked)
            Results.Add(match);

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(EmptyStateText));

        if (Results.Count > 0)
        {
            _selectedIndex = 0;
            _selectedItem = Results[0];
        }
        else
        {
            _selectedIndex = -1;
            _selectedItem = null;
        }
        OnPropertyChanged(nameof(SelectedIndex));
        OnPropertyChanged(nameof(SelectedItem));
    }

    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
            return;

        int next = _selectedIndex < 0
            ? (delta >= 0 ? 0 : Results.Count - 1)
            : (_selectedIndex + delta + Results.Count) % Results.Count;
        SelectedIndex = next;
    }

    public bool ActivateSelected()
    {
        QuickSwitcherMatch? target = _selectedItem ?? (Results.Count > 0 ? Results[0] : null);
        if (target == null)
            return false;

        ItemActivated?.Invoke(this, target);
        return true;
    }

    public void Cancel()
    {
        Dismissed?.Invoke(this, EventArgs.Empty);
    }
}

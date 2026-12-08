using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

/// <summary>
/// View-model for the application's main launcher window.
/// Exposes the list of groups and commands to create/capture/exit.
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    private readonly GroupManager _manager;
    private Group? _selectedGroup;
    private bool _globalHotkeyAvailable = true;
    private bool _globalTabNavigationHotkeysAvailable = true;
    private string _captureShortcutLabel = "Ctrl+Alt+G";
    private string _previousTabShortcutLabel = "Ctrl+Alt+PageUp";
    private string _nextTabShortcutLabel = "Ctrl+Alt+PageDown";
    private PendingRecoveryAttention _pendingRecoveryAttention;

    public ObservableCollection<Group> Groups => _manager.Groups;

    public Group? SelectedGroup
    {
        get => _selectedGroup;
        set => SetProperty(ref _selectedGroup, value);
    }

    public ICommand NewGroupCommand { get; }
    public ICommand CaptureCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand OpenSelectedGroupCommand { get; }

    /// <summary>
    /// Whether the global Ctrl+Alt+G hotkey registered successfully at
    /// startup. Set once by App before the launcher is shown; when false the
    /// Capture button must not advertise the shortcut (another process owns
    /// it). The button itself stays the always-available fallback.
    /// </summary>
    public bool GlobalHotkeyAvailable
    {
        get => _globalHotkeyAvailable;
        set
        {
            if (SetProperty(ref _globalHotkeyAvailable, value))
            {
                OnPropertyChanged(nameof(CaptureButtonText));
                OnPropertyChanged(nameof(CaptureButtonToolTip));
            }
        }
    }

    /// <summary>
    /// Whether both focus-independent previous/next registrations are
    /// available. This is intentionally separate from capture admission and
    /// from the Ctrl+Alt+G registration state.
    /// </summary>
    public bool GlobalTabNavigationHotkeysAvailable
    {
        get => _globalTabNavigationHotkeysAvailable;
        set
        {
            if (SetProperty(ref _globalTabNavigationHotkeysAvailable, value))
                OnPropertyChanged(nameof(TabNavigationAvailabilityText));
        }
    }

    public bool CaptureAllowed => _manager.CaptureAllowed;
    public string CaptureAdmissionReason => _manager.CaptureAdmissionReason;
    public bool CaptureAdmissionBlocked => !CaptureAllowed;

    public int PendingRecoveryCount => _pendingRecoveryAttention.PendingFileCount;
    public bool HasPendingRecoveryAttention => _pendingRecoveryAttention.HasAttention;
    public string PendingRecoveryBannerText => _pendingRecoveryAttention.SummaryText;

    public string CaptureButtonText
        => !CaptureAllowed
            ? "Capture unavailable"
            : GlobalHotkeyAvailable
                ? $"Capture windows ({_captureShortcutLabel})"
                : "Capture windows (shortcut unavailable)";

    public string CaptureButtonToolTip
        => !CaptureAllowed
            ? $"Capture is unavailable: {CaptureAdmissionReason}"
            : GlobalHotkeyAvailable
                ? $"Open the capture picker. The global shortcut is {_captureShortcutLabel}."
                : "The global capture shortcut is unavailable; use this button to capture windows.";

    public string TabNavigationAvailabilityText
        => GlobalTabNavigationHotkeysAvailable
            ? $"Global tab navigation: {_previousTabShortcutLabel} / {_nextTabShortcutLabel}"
            : "Global tab navigation is unavailable; local Ctrl+Tab remains available.";

    public void UpdateHotkeyBindings(IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results)
    {
        if (results.TryGetValue(HotkeyAction.CaptureWindow, out HotkeyBindingResult? capture)
            && capture.Status == HotkeyRegistrationStatus.Registered
            && capture.Gesture.HasValue)
        {
            _captureShortcutLabel = capture.Gesture.Value.ToCanonicalString();
        }
        if (results.TryGetValue(HotkeyAction.PreviousTab, out HotkeyBindingResult? prev)
            && prev.Status == HotkeyRegistrationStatus.Registered
            && prev.Gesture.HasValue)
        {
            _previousTabShortcutLabel = prev.Gesture.Value.ToCanonicalString();
        }
        if (results.TryGetValue(HotkeyAction.NextTab, out HotkeyBindingResult? next)
            && next.Status == HotkeyRegistrationStatus.Registered
            && next.Gesture.HasValue)
        {
            _nextTabShortcutLabel = next.Gesture.Value.ToCanonicalString();
        }

        GlobalHotkeyAvailable = results.TryGetValue(HotkeyAction.CaptureWindow, out HotkeyBindingResult? capRes)
            && capRes.Status == HotkeyRegistrationStatus.Registered;
        GlobalTabNavigationHotkeysAvailable = HotkeyRegistrationPolicy.IsTabNavigationPairAvailable(
            results.TryGetValue(HotkeyAction.PreviousTab, out HotkeyBindingResult? p) && p.Status == HotkeyRegistrationStatus.Registered,
            results.TryGetValue(HotkeyAction.NextTab, out HotkeyBindingResult? n) && n.Status == HotkeyRegistrationStatus.Registered);

        OnPropertyChanged(nameof(CaptureButtonText));
        OnPropertyChanged(nameof(CaptureButtonToolTip));
        OnPropertyChanged(nameof(TabNavigationAvailabilityText));
    }

    public event EventHandler? NewGroupRequested;
    public event EventHandler? CaptureRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler<Group>? OpenGroupRequested;

    public MainViewModel(GroupManager manager)
    {
        _manager = manager;
        Groups.CollectionChanged += Groups_CollectionChanged;
        _manager.CaptureAdmissionChanged += Manager_CaptureAdmissionChanged;

        NewGroupCommand = new RelayCommand(_ => NewGroupRequested?.Invoke(this, EventArgs.Empty));
        CaptureCommand = new RelayCommand(
            _ => CaptureRequested?.Invoke(this, EventArgs.Empty),
            _ => _manager.CaptureAllowed);
        ExitCommand = new RelayCommand(_ => ExitRequested?.Invoke(this, EventArgs.Empty));
        OpenSelectedGroupCommand = new RelayCommand(parameter =>
        {
            if (parameter is Group group)
                OpenGroupRequested?.Invoke(this, group);
            else if (SelectedGroup != null)
                OpenGroupRequested?.Invoke(this, SelectedGroup);
        });


    }

    /// <summary>
    /// WPF normally clears SelectedItem when its backing row disappears, but
    /// the launcher can also remove a group through a container window while
    /// it remains open. Keep the projection valid at the view-model boundary
    /// so a later Enter/Open command can never target a detached group.
    /// </summary>
    private void Groups_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_selectedGroup == null || Groups.Contains(_selectedGroup))
            return;

        if (Groups.Count == 0)
        {
            SelectedGroup = null;
            return;
        }

        int replacementIndex = e.Action == NotifyCollectionChangedAction.Remove
            ? Math.Min(Math.Max(e.OldStartingIndex, 0), Groups.Count - 1)
            : 0;
        SelectedGroup = Groups[replacementIndex];
    }

    /// <summary>Projects the startup read-only pending-recovery catalog into the launcher.</summary>
    internal void SetPendingRecoveryAttention(PendingRecoveryAttention attention)
    {
        if (_pendingRecoveryAttention == attention)
            return;
        _pendingRecoveryAttention = attention;
        OnPropertyChanged(nameof(PendingRecoveryCount));
        OnPropertyChanged(nameof(HasPendingRecoveryAttention));
        OnPropertyChanged(nameof(PendingRecoveryBannerText));
    }

    private void Manager_CaptureAdmissionChanged(object? sender, CaptureAdmissionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CaptureAllowed));
        OnPropertyChanged(nameof(CaptureAdmissionReason));
        OnPropertyChanged(nameof(CaptureAdmissionBlocked));
        OnPropertyChanged(nameof(CaptureButtonText));
        OnPropertyChanged(nameof(CaptureButtonToolTip));
        ((RelayCommand)CaptureCommand).RaiseCanExecuteChanged();
    }
}

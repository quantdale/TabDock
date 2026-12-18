using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

/// <summary>
/// View-model for the application's compact Workspaces &amp; Templates dashboard
/// (<see cref="Views.MainWindow"/>).
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    public const string PendingRecoveryInspectCommandText = "TabDock.exe --pending-recovery";

    private readonly GroupManager _manager;
    private readonly TemplatesService? _templatesService;
    private readonly Action<string> _copyToClipboard;
    private Group? _selectedGroup;
    private WorkspaceTemplate? _selectedTemplate;
    private bool _isTemplatesView;
    private bool _globalHotkeyAvailable = true;
    private bool _globalTabNavigationHotkeysAvailable = true;
    private string _captureShortcutLabel = "Ctrl+Alt+G";
    private string _previousTabShortcutLabel = "Ctrl+Alt+PageUp";
    private string _nextTabShortcutLabel = "Ctrl+Alt+PageDown";
    private PendingRecoveryAttention _pendingRecoveryAttention;
    private bool _recoveryCommandCopied;

    // Inline rename state (works for either a Group or a WorkspaceTemplate).
    private Group? _renamingGroup;
    private WorkspaceTemplate? _renamingTemplate;
    private string _renameDraft = string.Empty;

    // Optional workspace rule suggestion banner state (non-blocking, dismissible).
    private (WorkspaceRule Rule, WindowCaptureTarget Target, string WorkspaceName)? _pendingRuleSuggestion;

    public ObservableCollection<Group> Groups => _manager.Groups;
    public ObservableCollection<WorkspaceTemplate> Templates { get; } = new();

    public Group? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                ((RelayCommand)BeginRenameGroupCommand).RaiseCanExecuteChanged();
                ((RelayCommand)SaveGroupAsTemplateCommand).RaiseCanExecuteChanged();
                ((RelayCommand)RestoreGroupCommand).RaiseCanExecuteChanged();
                ((RelayCommand)DeleteGroupCommand).RaiseCanExecuteChanged();
            }
        }
    }

    public WorkspaceTemplate? SelectedTemplate
    {
        get => _selectedTemplate;
        set => SetProperty(ref _selectedTemplate, value);
    }

    public bool IsTemplatesView
    {
        get => _isTemplatesView;
        set
        {
            if (SetProperty(ref _isTemplatesView, value))
            {
                OnPropertyChanged(nameof(IsWorkspacesView));
                OnPropertyChanged(nameof(SectionHeading));
                OnPropertyChanged(nameof(SectionCountText));
            }
        }
    }

    public bool IsWorkspacesView => !IsTemplatesView;

    public string SectionHeading => IsTemplatesView ? "Templates" : "Workspaces";

    public string WorkspacesCountText
        => Groups.Count == 1 ? "1 workspace" : $"{Groups.Count} workspaces";

    public string TemplatesCountText
        => Templates.Count == 1 ? "1 template" : $"{Templates.Count} templates";

    public string SectionCountText => IsTemplatesView ? TemplatesCountText : WorkspacesCountText;

    public bool IsRenaming => _renamingGroup != null || _renamingTemplate != null;

    public string RenameDraft
    {
        get => _renameDraft;
        set => SetProperty(ref _renameDraft, value ?? string.Empty);
    }

    public ICommand NewGroupCommand { get; }
    public ICommand CaptureCommand { get; }
    public ICommand EmergencyReleaseAllCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand OpenSelectedGroupCommand { get; }
    public ICommand ShowWorkspacesCommand { get; }
    public ICommand ShowTemplatesCommand { get; }
    public ICommand BeginRenameGroupCommand { get; }
    public ICommand SaveGroupAsTemplateCommand { get; }
    public ICommand RestoreGroupCommand { get; }
    public ICommand DeleteGroupCommand { get; }
    public ICommand RestoreTemplateCommand { get; }
    public ICommand BeginRenameTemplateCommand { get; }
    public ICommand DeleteTemplateCommand { get; }
    public ICommand CommitRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }
    public ICommand CopyRecoveryCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand AcceptRuleSuggestionCommand { get; }
    public ICommand DismissRuleSuggestionCommand { get; }

    public bool HasRuleSuggestion => _pendingRuleSuggestion.HasValue;

    public string RuleSuggestionText => _pendingRuleSuggestion is { } s
        ? $"{(string.IsNullOrWhiteSpace(s.Target.Title) ? s.Target.ClassName : s.Target.Title.Trim())} → {s.WorkspaceName}"
        : string.Empty;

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

    public bool RecoveryCommandCopied
    {
        get => _recoveryCommandCopied;
        private set
        {
            if (SetProperty(ref _recoveryCommandCopied, value))
                OnPropertyChanged(nameof(CopyRecoveryButtonText));
        }
    }

    public string CopyRecoveryButtonText => RecoveryCommandCopied ? "Copied" : "Copy command";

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
    public event EventHandler? EmergencyReleaseAllRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler<Group>? OpenGroupRequested;
    public event EventHandler<Group>? RestoreGroupRequested;
    public event EventHandler<Group>? DeleteGroupRequested;
    public event EventHandler<WorkspaceTemplate>? RestoreTemplateRequested;
    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? RuleSuggestionAccepted;
    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? RuleSuggestionDismissed;

    public MainViewModel(GroupManager manager)
        : this(manager, templatesService: null, copyToClipboard: null)
    {
    }

    public MainViewModel(GroupManager manager, TemplatesService? templatesService)
        : this(manager, templatesService, copyToClipboard: null)
    {
    }

    internal MainViewModel(
        GroupManager manager,
        TemplatesService? templatesService,
        Action<string>? copyToClipboard)
    {
        _manager = manager;
        _templatesService = templatesService;
        _copyToClipboard = copyToClipboard ?? DefaultCopyToClipboard;

        Groups.CollectionChanged += Groups_CollectionChanged;
        _manager.CaptureAdmissionChanged += Manager_CaptureAdmissionChanged;
        if (_templatesService != null)
        {
            _templatesService.TemplatesChanged += (_, _) => RefreshTemplates();
            RefreshTemplates();
        }

        NewGroupCommand = new RelayCommand(_ => NewGroupRequested?.Invoke(this, EventArgs.Empty));
        CaptureCommand = new RelayCommand(
            _ => CaptureRequested?.Invoke(this, EventArgs.Empty),
            _ => _manager.CaptureAllowed);
        EmergencyReleaseAllCommand = new RelayCommand(_ => EmergencyReleaseAllRequested?.Invoke(this, EventArgs.Empty));
        ExitCommand = new RelayCommand(_ => ExitRequested?.Invoke(this, EventArgs.Empty));
        OpenSelectedGroupCommand = new RelayCommand(parameter =>
        {
            if (parameter is Group group)
                OpenGroupRequested?.Invoke(this, group);
            else if (SelectedGroup != null)
                OpenGroupRequested?.Invoke(this, SelectedGroup);
        });
        ShowWorkspacesCommand = new RelayCommand(_ => IsTemplatesView = false);
        ShowTemplatesCommand = new RelayCommand(_ => IsTemplatesView = true);
        BeginRenameGroupCommand = new RelayCommand(
            parameter =>
            {
                if ((parameter as Group ?? SelectedGroup) is Group group)
                    BeginRename(group);
            },
            parameter => (parameter as Group ?? SelectedGroup) != null);
        SaveGroupAsTemplateCommand = new RelayCommand(
            parameter =>
            {
                if ((parameter as Group ?? SelectedGroup) is Group group)
                    SaveGroupAsTemplate(group);
            },
            parameter => _templatesService != null && (parameter as Group ?? SelectedGroup) != null);
        RestoreGroupCommand = new RelayCommand(
            parameter =>
            {
                if ((parameter as Group ?? SelectedGroup) is Group group)
                    RestoreGroupRequested?.Invoke(this, group);
            },
            parameter => (parameter as Group ?? SelectedGroup) is Group g && g.HasSavedTabsToRestore);
        DeleteGroupCommand = new RelayCommand(
            parameter =>
            {
                if ((parameter as Group ?? SelectedGroup) is Group group)
                {
                    if (DeleteGroupRequested != null)
                        DeleteGroupRequested.Invoke(this, group);
                    else
                        _manager.RemoveGroup(group);
                }
            },
            parameter => (parameter as Group ?? SelectedGroup) != null);
        RestoreTemplateCommand = new RelayCommand(parameter =>
        {
            if (parameter is WorkspaceTemplate template)
                RestoreTemplateRequested?.Invoke(this, template);
            else if (SelectedTemplate != null)
                RestoreTemplateRequested?.Invoke(this, SelectedTemplate);
        });
        BeginRenameTemplateCommand = new RelayCommand(parameter =>
        {
            if (parameter is WorkspaceTemplate template)
                BeginRename(template);
        });
        DeleteTemplateCommand = new RelayCommand(
            parameter =>
            {
                if (parameter is WorkspaceTemplate template && _templatesService != null)
                    _templatesService.DeleteTemplate(template.Id);
            },
            _ => _templatesService != null);
        CommitRenameCommand = new RelayCommand(_ => CommitRename());
        CancelRenameCommand = new RelayCommand(_ => CancelRename());
        CopyRecoveryCommand = new RelayCommand(_ => CopyPendingRecoveryCommand());
        OpenSettingsCommand = new RelayCommand(_ => OpenSettingsRequested?.Invoke(this, EventArgs.Empty));
        AcceptRuleSuggestionCommand = new RelayCommand(_ => AcceptRuleSuggestion(), _ => HasRuleSuggestion);
        DismissRuleSuggestionCommand = new RelayCommand(_ => DismissRuleSuggestion(), _ => HasRuleSuggestion);
    }

    public void ShowRuleSuggestion(WorkspaceRule rule, WindowCaptureTarget target, string targetWorkspaceName)
    {
        if (rule == null || target == null)
            return;

        string workspace = string.IsNullOrWhiteSpace(targetWorkspaceName)
            ? (string.IsNullOrWhiteSpace(rule.Name) ? "Workspace" : rule.Name.Trim())
            : targetWorkspaceName.Trim();
        _pendingRuleSuggestion = (rule, target, workspace);
        OnPropertyChanged(nameof(HasRuleSuggestion));
        OnPropertyChanged(nameof(RuleSuggestionText));
        ((RelayCommand)AcceptRuleSuggestionCommand).RaiseCanExecuteChanged();
        ((RelayCommand)DismissRuleSuggestionCommand).RaiseCanExecuteChanged();
    }

    public void AcceptRuleSuggestion()
    {
        if (_pendingRuleSuggestion is not { } suggestion)
            return;
        ClearRuleSuggestion();
        RuleSuggestionAccepted?.Invoke(this, (suggestion.Rule, suggestion.Target));
    }

    public void DismissRuleSuggestion()
    {
        if (_pendingRuleSuggestion is not { } suggestion)
            return;
        ClearRuleSuggestion();
        RuleSuggestionDismissed?.Invoke(this, (suggestion.Rule, suggestion.Target));
    }

    public void ClearRuleSuggestion()
    {
        if (!_pendingRuleSuggestion.HasValue)
            return;
        _pendingRuleSuggestion = null;
        OnPropertyChanged(nameof(HasRuleSuggestion));
        OnPropertyChanged(nameof(RuleSuggestionText));
        ((RelayCommand)AcceptRuleSuggestionCommand).RaiseCanExecuteChanged();
        ((RelayCommand)DismissRuleSuggestionCommand).RaiseCanExecuteChanged();
    }

    public void RefreshTemplates()
    {
        if (_templatesService == null)
            return;

        Guid? selectedId = SelectedTemplate?.Id;
        Templates.Clear();
        foreach (WorkspaceTemplate template in _templatesService.GetTemplates())
            Templates.Add(template);

        SelectedTemplate = selectedId.HasValue
            ? Templates.FirstOrDefault(t => t.Id == selectedId.Value)
            : Templates.FirstOrDefault();

        OnPropertyChanged(nameof(TemplatesCountText));
        OnPropertyChanged(nameof(SectionCountText));
    }

    public WorkspaceTemplate? SaveGroupAsTemplate(Group group)
    {
        if (_templatesService == null || group == null)
            return null;

        WorkspaceTemplate? saved = _templatesService.SaveFromGroup(group);
        if (saved != null)
            RefreshTemplates();
        return saved;
    }

    public void BeginRename(Group group)
    {
        _renamingTemplate = null;
        _renamingGroup = group;
        RenameDraft = group.Name;
        OnPropertyChanged(nameof(IsRenaming));
    }

    public void BeginRename(WorkspaceTemplate template)
    {
        _renamingGroup = null;
        _renamingTemplate = template;
        RenameDraft = template.Name;
        OnPropertyChanged(nameof(IsRenaming));
    }

    public void CommitRename()
    {
        string trimmed = RenameDraft.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed))
        {
            if (_renamingGroup != null)
            {
                _renamingGroup.Name = trimmed;
                _manager.RequestDurableSave("group-renamed");
            }
            else if (_renamingTemplate != null && _templatesService != null)
            {
                _templatesService.RenameTemplate(_renamingTemplate.Id, trimmed);
            }
        }
        CancelRename();
    }

    public void CancelRename()
    {
        _renamingGroup = null;
        _renamingTemplate = null;
        RenameDraft = string.Empty;
        OnPropertyChanged(nameof(IsRenaming));
    }

    public void CopyPendingRecoveryCommand()
    {
        try
        {
            _copyToClipboard(PendingRecoveryInspectCommandText);
            RecoveryCommandCopied = true;
        }
        catch (Exception)
        {
            RecoveryCommandCopied = false;
        }
    }

    private static void DefaultCopyToClipboard(string text)
    {
        Clipboard.SetText(text);
    }

    private void Groups_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(WorkspacesCountText));
        OnPropertyChanged(nameof(SectionCountText));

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

    internal void SetPendingRecoveryAttention(PendingRecoveryAttention attention)
    {
        if (_pendingRecoveryAttention == attention)
            return;
        _pendingRecoveryAttention = attention;
        RecoveryCommandCopied = false;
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

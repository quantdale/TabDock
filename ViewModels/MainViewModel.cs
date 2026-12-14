using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using TabDock.Models;
using TabDock.Services;
using ThemeMode = TabDock.Models.ThemeMode;

namespace TabDock.ViewModels;

public enum StudioSection
{
    Workspaces,
    Desktop,
    Templates,
    Rules,
}

public sealed class AccentSwatchOption : ViewModelBase
{
    private bool _isSelected;

    public AccentSwatchOption(string hex, string name)
    {
        Hex = hex;
        Name = name;
    }

    public string Hex { get; }
    public string Name { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class InspectorMemberItem : ViewModelBase
{
    private ImageSource? _icon;
    private string _title;
    private bool _isPinned;

    public InspectorMemberItem(Group group, CapturedWindow member, bool isActive)
    {
        Group = group;
        Member = member;
        IsActive = isActive;
        _title = member.DisplayLabel;
        ExeName = string.IsNullOrWhiteSpace(member.ExePath)
            ? member.OriginalClassName
            : Path.GetFileName(member.ExePath);
        ExePath = member.ExePath;
        _isPinned = member.IsPinned;
    }

    public Group Group { get; }
    public CapturedWindow Member { get; }
    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }
    public string ExeName { get; }
    public string ExePath { get; }
    public bool IsPinned
    {
        get => _isPinned;
        private set => SetProperty(ref _isPinned, value);
    }
    public bool IsActive { get; }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public void RefreshFromMember()
    {
        Title = Member.DisplayLabel;
        IsPinned = Member.IsPinned;
    }
}

public sealed record DockDesktopTargetsRequest(
    IReadOnlyList<WindowCaptureTarget> Targets,
    Guid TargetGroupId,
    bool DockAsSplit);

/// <summary>
/// View-model for the TabDock Studio Command Center (<see cref="Views.MainWindow"/>).
/// </summary>
public sealed class MainViewModel : ViewModelBase
{
    public const string PendingRecoveryInspectCommandText = "TabDock.exe --pending-recovery";

    public static IReadOnlyList<(string Hex, string Name)> CuratedAccentSwatches { get; } = new[]
    {
        ("#C98A4B", "Signal Brass"),
        ("#3E8E7E", "Verdigris"),
        ("#4B7EC2", "Drafting Cobalt"),
        ("#B85A4B", "Terracotta"),
        ("#7E6BB8", "Slate Violet"),
        ("#5E8C61", "Moss"),
        ("#B57C9E", "Dusty Rose"),
        ("#6E7D87", "Graphite"),
    };

    private readonly GroupManager _manager;
    private readonly TemplatesService? _templatesService;
    private readonly SettingsService? _settingsService;
    private readonly IconService? _iconService;
    private readonly LoggingService? _log;
    private readonly Action<string> _copyToClipboard;
    private readonly HashSet<Group> _observedGroups = new();

    private Group? _selectedGroup;
    private WorkspaceTemplate? _selectedTemplate;
    private StudioSection _activeSection = StudioSection.Workspaces;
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

    // Console filter empty-state projections.
    private bool _isFilteredGroupsEmpty;
    private bool _isFilteredTemplatesEmpty;
    private bool _isFilteredRulesEmpty;

    // Embedded Live Desktop Window Radar state.
    private CapturePickerViewModel? _desktopRadar;
    private bool _dockAsSplit;

    // Rule composer draft state.
    private string _ruleNameDraft = string.Empty;
    private string _ruleExeDraft = string.Empty;
    private string _ruleTitleDraft = string.Empty;
    private Group? _ruleTargetGroup;
    private bool _ruleModeIsAuto;

    // Optional workspace rule suggestion banner state (non-blocking, dismissible).
    private (WorkspaceRule Rule, WindowCaptureTarget Target, string WorkspaceName)? _pendingRuleSuggestion;

    public ObservableCollection<Group> Groups => _manager.Groups;
    public ObservableCollection<WorkspaceTemplate> Templates { get; } = new();
    public ObservableCollection<WorkspaceRule> Rules { get; } = new();
    public ObservableCollection<InspectorMemberItem> SelectedGroupMembers { get; } = new();
    public IReadOnlyList<AccentSwatchOption> AccentSwatches { get; }

    public bool IsFilteredGroupsEmpty
    {
        get => _isFilteredGroupsEmpty;
        private set => SetProperty(ref _isFilteredGroupsEmpty, value);
    }

    public bool IsFilteredTemplatesEmpty
    {
        get => _isFilteredTemplatesEmpty;
        private set => SetProperty(ref _isFilteredTemplatesEmpty, value);
    }

    public bool IsFilteredRulesEmpty
    {
        get => _isFilteredRulesEmpty;
        private set => SetProperty(ref _isFilteredRulesEmpty, value);
    }

    public void UpdateFilterEmptyStates(bool groupsEmpty, bool templatesEmpty, bool rulesEmpty)
    {
        IsFilteredGroupsEmpty = groupsEmpty && Groups.Count > 0;
        IsFilteredTemplatesEmpty = templatesEmpty && Templates.Count > 0;
        IsFilteredRulesEmpty = rulesEmpty && Rules.Count > 0;
    }

    public Group? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (SetProperty(ref _selectedGroup, value))
            {
                RebuildSelectedGroupMembers();
                UpdateAccentSwatchSelection();
                OnPropertyChanged(nameof(SelectedGroupSavedTabs));
                OnPropertyChanged(nameof(HasSelectedGroupLiveMembers));
                OnPropertyChanged(nameof(HasSelectedGroupSavedTabs));
                ((RelayCommand?)BeginRenameGroupCommand)?.RaiseCanExecuteChanged();
                ((RelayCommand?)SaveGroupAsTemplateCommand)?.RaiseCanExecuteChanged();
                ((RelayCommand?)RestoreGroupCommand)?.RaiseCanExecuteChanged();
                ((RelayCommand?)DeleteGroupCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public IReadOnlyList<PersistedTabMetadata> SelectedGroupSavedTabs
        => _selectedGroup?.PersistedTabs ?? (IReadOnlyList<PersistedTabMetadata>)Array.Empty<PersistedTabMetadata>();

    public bool HasSelectedGroupLiveMembers => SelectedGroupMembers.Count > 0;
    public bool HasSelectedGroupSavedTabs => _selectedGroup is { PersistedTabs.Count: > 0 };

    public WorkspaceTemplate? SelectedTemplate
    {
        get => _selectedTemplate;
        set => SetProperty(ref _selectedTemplate, value);
    }

    public StudioSection ActiveSection
    {
        get => _activeSection;
        set
        {
            if (SetProperty(ref _activeSection, value))
            {
                if (IsRenaming)
                    CancelRename();

                OnPropertyChanged(nameof(IsWorkspacesView));
                OnPropertyChanged(nameof(IsDesktopView));
                OnPropertyChanged(nameof(IsTemplatesView));
                OnPropertyChanged(nameof(IsRulesView));
                OnPropertyChanged(nameof(SectionEyebrow));
                OnPropertyChanged(nameof(SectionHeading));
                OnPropertyChanged(nameof(SectionCountText));

                if (value == StudioSection.Desktop)
                    EnsureDesktopRadarLoaded(refresh: true);
                else if (value == StudioSection.Rules && RuleTargetGroup == null && Groups.Count > 0)
                    RuleTargetGroup = Groups[0];
            }
        }
    }

    public bool IsWorkspacesView => _activeSection == StudioSection.Workspaces;
    public bool IsDesktopView => _activeSection == StudioSection.Desktop;
    public bool IsTemplatesView
    {
        get => _activeSection == StudioSection.Templates;
        set => ActiveSection = value ? StudioSection.Templates : StudioSection.Workspaces;
    }
    public bool IsRulesView => _activeSection == StudioSection.Rules;

    public string SectionEyebrow => _activeSection switch
    {
        StudioSection.Workspaces => "01 // WORKSPACE REGISTER",
        StudioSection.Desktop => "02 // LIVE DESKTOP RADAR",
        StudioSection.Templates => "03 // BLUEPRINT LIBRARY",
        StudioSection.Rules => "04 // AUTOMATION RULES",
        _ => "WORKSPACE REGISTER",
    };

    public string SectionHeading => _activeSection switch
    {
        StudioSection.Workspaces => "Workspaces",
        StudioSection.Desktop => "Live Desktop",
        StudioSection.Templates => "Templates",
        StudioSection.Rules => "Rules",
        _ => "Workspaces",
    };

    public string WorkspacesCountText
        => Groups.Count == 1 ? "1 workspace" : $"{Groups.Count} workspaces";

    public string TemplatesCountText
        => Templates.Count == 1 ? "1 template" : $"{Templates.Count} templates";

    public string RulesCountText
        => Rules.Count == 1 ? "1 rule" : $"{Rules.Count} rules";

    public string SectionCountText => _activeSection switch
    {
        StudioSection.Workspaces => WorkspacesCountText,
        StudioSection.Desktop => DesktopRadar?.SelectionSummary ?? "Live windows",
        StudioSection.Templates => TemplatesCountText,
        StudioSection.Rules => RulesCountText,
        _ => WorkspacesCountText,
    };

    public string RailMetricsText
    {
        get
        {
            int liveCount = Groups.Sum(g => g.Members.Count);
            return $"{Groups.Count} SPACES · {liveCount} LIVE";
        }
    }

    public string ActiveThemeLabel
    {
        get
        {
            ThemeMode mode = _settingsService?.Current.Appearance.ThemeMode ?? ThemeMode.System;
            return mode switch
            {
                ThemeMode.Dark => "Theme: Dark",
                ThemeMode.Light => "Theme: Light",
                _ => "Theme: System",
            };
        }
    }

    public CapturePickerViewModel? DesktopRadar
    {
        get => _desktopRadar;
        private set
        {
            if (SetProperty(ref _desktopRadar, value))
                OnPropertyChanged(nameof(SectionCountText));
        }
    }

    public bool DockAsSplit
    {
        get => _dockAsSplit;
        set => SetProperty(ref _dockAsSplit, value);
    }

    public bool EnableAutoGroupRules
    {
        get => _settingsService?.Current.Intelligence.EnableAutoGroupRules ?? false;
        set
        {
            if (_settingsService == null)
                return;
            if (_settingsService.Current.Intelligence.EnableAutoGroupRules == value)
                return;
            _settingsService.Update(s => s.Intelligence.EnableAutoGroupRules = value);
            OnPropertyChanged();
        }
    }

    public string RuleNameDraft
    {
        get => _ruleNameDraft;
        set
        {
            if (SetProperty(ref _ruleNameDraft, value ?? string.Empty))
                ((RelayCommand)AddRuleCommand).RaiseCanExecuteChanged();
        }
    }

    public string RuleExeDraft
    {
        get => _ruleExeDraft;
        set
        {
            if (SetProperty(ref _ruleExeDraft, value ?? string.Empty))
                ((RelayCommand)AddRuleCommand).RaiseCanExecuteChanged();
        }
    }

    public string RuleTitleDraft
    {
        get => _ruleTitleDraft;
        set
        {
            if (SetProperty(ref _ruleTitleDraft, value ?? string.Empty))
                ((RelayCommand)AddRuleCommand).RaiseCanExecuteChanged();
        }
    }

    public Group? RuleTargetGroup
    {
        get => _ruleTargetGroup;
        set
        {
            if (SetProperty(ref _ruleTargetGroup, value))
                ((RelayCommand?)AddRuleCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool RuleModeIsAuto
    {
        get => _ruleModeIsAuto;
        set => SetProperty(ref _ruleModeIsAuto, value);
    }

    public bool IsRenaming => _renamingGroup != null || _renamingTemplate != null;

    public string RenameDraft
    {
        get => _renameDraft;
        set => SetProperty(ref _renameDraft, value ?? string.Empty);
    }

    public ICommand NewGroupCommand { get; }
    public ICommand CaptureCommand { get; }
    public ICommand ExitCommand { get; }
    public ICommand OpenSelectedGroupCommand { get; }
    public ICommand ShowWorkspacesCommand { get; }
    public ICommand ShowDesktopCommand { get; }
    public ICommand ShowTemplatesCommand { get; }
    public ICommand ShowRulesCommand { get; }
    public ICommand CycleThemeCommand { get; }
    public ICommand SetGroupAccentCommand { get; }
    public ICommand FocusMemberCommand { get; }
    public ICommand PopOutMemberCommand { get; }
    public ICommand DockDesktopSelectedCommand { get; }
    public ICommand RefreshDesktopRadarCommand { get; }
    public ICommand AddRuleCommand { get; }
    public ICommand ToggleRuleEnabledCommand { get; }
    public ICommand DeleteRuleCommand { get; }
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
                ? $"Open the capture picker. Global shortcut: {_captureShortcutLabel}."
                : "Global capture shortcut is unavailable; click to capture windows.";

    public string CaptureShortcutLabel => _captureShortcutLabel;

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
        OnPropertyChanged(nameof(CaptureShortcutLabel));
        OnPropertyChanged(nameof(TabNavigationAvailabilityText));
    }

    public event EventHandler? NewGroupRequested;
    public event EventHandler? CaptureRequested;
    public event EventHandler? ExitRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler<Group>? OpenGroupRequested;
    public event EventHandler<Group>? RestoreGroupRequested;
    public event EventHandler<Group>? DeleteGroupRequested;
    public event EventHandler<WorkspaceTemplate>? RestoreTemplateRequested;
    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? RuleSuggestionAccepted;
    public event EventHandler<(WorkspaceRule Rule, WindowCaptureTarget Target)>? RuleSuggestionDismissed;
    public event EventHandler<(Group Group, CapturedWindow Member)>? FocusMemberRequested;
    public event EventHandler<(Group Group, CapturedWindow Member)>? PopOutMemberRequested;
    public event EventHandler<DockDesktopTargetsRequest>? DockDesktopTargetsRequested;

    public MainViewModel(GroupManager manager)
        : this(manager, templatesService: null, settingsService: null, iconService: null, log: null, copyToClipboard: null)
    {
    }

    public MainViewModel(GroupManager manager, TemplatesService? templatesService)
        : this(manager, templatesService, settingsService: null, iconService: null, log: null, copyToClipboard: null)
    {
    }

    internal MainViewModel(
        GroupManager manager,
        TemplatesService? templatesService,
        Action<string>? copyToClipboard)
        : this(manager, templatesService, settingsService: null, iconService: null, log: null, copyToClipboard: copyToClipboard)
    {
    }

    public MainViewModel(
        GroupManager manager,
        TemplatesService? templatesService,
        SettingsService? settingsService,
        IconService? iconService,
        LoggingService? log)
        : this(manager, templatesService, settingsService, iconService, log, copyToClipboard: null)
    {
    }

    internal MainViewModel(
        GroupManager manager,
        TemplatesService? templatesService,
        SettingsService? settingsService,
        IconService? iconService,
        LoggingService? log,
        Action<string>? copyToClipboard)
    {
        _manager = manager;
        _templatesService = templatesService;
        _settingsService = settingsService;
        _iconService = iconService;
        _log = log;
        _copyToClipboard = copyToClipboard ?? DefaultCopyToClipboard;
        AccentSwatches = CuratedAccentSwatches.Select(s => new AccentSwatchOption(s.Hex, s.Name)).ToList();

        Groups.CollectionChanged += Groups_CollectionChanged;
        foreach (Group group in Groups)
            ObserveGroup(group);
        _manager.CaptureAdmissionChanged += Manager_CaptureAdmissionChanged;
        _manager.TabCustomLabelChanged += Manager_TabMetadataChanged;
        _manager.TabPinnedChanged += Manager_TabMetadataChanged;
        if (_templatesService != null)
        {
            _templatesService.TemplatesChanged += (_, _) =>
            {
                RefreshTemplates();
                RefreshRules();
            };
            RefreshTemplates();
            RefreshRules();
        }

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
        ShowWorkspacesCommand = new RelayCommand(_ => ActiveSection = StudioSection.Workspaces);
        ShowDesktopCommand = new RelayCommand(_ => ActiveSection = StudioSection.Desktop);
        ShowTemplatesCommand = new RelayCommand(_ => ActiveSection = StudioSection.Templates);
        ShowRulesCommand = new RelayCommand(_ => ActiveSection = StudioSection.Rules);
        CycleThemeCommand = new RelayCommand(_ => CycleTheme());
        SetGroupAccentCommand = new RelayCommand(parameter =>
        {
            string? hex = parameter switch
            {
                AccentSwatchOption swatch => swatch.Hex,
                string raw => raw,
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(hex) && SelectedGroup != null)
            {
                SelectedGroup.AccentColor = hex;
                UpdateAccentSwatchSelection();
                _manager.RequestDurableSave("group-accent-changed");
            }
        });
        FocusMemberCommand = new RelayCommand(parameter =>
        {
            if (parameter is InspectorMemberItem item)
                FocusMemberRequested?.Invoke(this, (item.Group, item.Member));
        });
        PopOutMemberCommand = new RelayCommand(parameter =>
        {
            if (parameter is InspectorMemberItem item)
                PopOutMemberRequested?.Invoke(this, (item.Group, item.Member));
        });
        DockDesktopSelectedCommand = new RelayCommand(
            _ => ExecuteDockDesktopSelected(),
            _ => _manager.CaptureAllowed && DesktopRadar != null && DesktopRadar.HasSelection);
        RefreshDesktopRadarCommand = new RelayCommand(_ => EnsureDesktopRadarLoaded(refresh: true));
        AddRuleCommand = new RelayCommand(
            _ => AddRuleFromDraft(),
            _ => _templatesService != null
                && RuleTargetGroup != null
                && (!string.IsNullOrWhiteSpace(RuleExeDraft) || !string.IsNullOrWhiteSpace(RuleTitleDraft)));
        ToggleRuleEnabledCommand = new RelayCommand(parameter =>
        {
            if (parameter is WorkspaceRule rule && _templatesService != null)
                _templatesService.SetRuleEnabled(rule.Id, !rule.Enabled);
        });
        DeleteRuleCommand = new RelayCommand(parameter =>
        {
            if (parameter is WorkspaceRule rule && _templatesService != null)
                _templatesService.DeleteRule(rule.Id);
        });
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

        if (Groups.Count > 0)
        {
            SelectedGroup = Groups[0];
            RuleTargetGroup = Groups[0];
        }
        UpdateAccentSwatchSelection();
    }

    public void RefreshSettingsProjection()
    {
        OnPropertyChanged(nameof(ActiveThemeLabel));
        OnPropertyChanged(nameof(EnableAutoGroupRules));
    }

    private void Manager_TabMetadataChanged(object? sender, EventArgs e)
    {
        RefreshSelectedGroupMemberTitles();
    }

    public void RefreshSelectedGroupMemberTitles()
    {
        foreach (InspectorMemberItem item in SelectedGroupMembers)
            item.RefreshFromMember();
    }

    private void UpdateAccentSwatchSelection()
    {
        string? current = _selectedGroup?.AccentColor;
        foreach (AccentSwatchOption swatch in AccentSwatches)
            swatch.IsSelected = string.Equals(swatch.Hex, current, StringComparison.OrdinalIgnoreCase);
    }

    public void EnsureDesktopRadarLoaded(bool refresh)
    {
        if (_iconService == null || _log == null)
            return;

        if (DesktopRadar == null)
        {
            var radar = new CapturePickerViewModel(_manager, _iconService, _log);
            radar.PropertyChanged += DesktopRadar_PropertyChanged;
            DesktopRadar = radar;
        }
        else if (refresh)
        {
            DesktopRadar.RefreshCommand.Execute(null);
        }

        if (SelectedGroup != null && DesktopRadar != null)
        {
            CapturePickerViewModel.GroupOption? match =
                DesktopRadar.Groups.FirstOrDefault(o => o.Id == SelectedGroup.Id);
            if (match != null)
                DesktopRadar.SelectedGroupOption = match;
        }
        ((RelayCommand)DockDesktopSelectedCommand).RaiseCanExecuteChanged();
    }

    private void DesktopRadar_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CapturePickerViewModel.HasSelection)
            or nameof(CapturePickerViewModel.SelectionSummary)
            or nameof(CapturePickerViewModel.CaptureAllowed))
        {
            OnPropertyChanged(nameof(SectionCountText));
            ((RelayCommand)DockDesktopSelectedCommand).RaiseCanExecuteChanged();
        }
    }

    public void DisposeDesktopRadar()
    {
        foreach (Group group in _observedGroups.ToList())
            UnobserveGroup(group);
        _observedGroups.Clear();
        Groups.CollectionChanged -= Groups_CollectionChanged;
        _manager.CaptureAdmissionChanged -= Manager_CaptureAdmissionChanged;
        _manager.TabCustomLabelChanged -= Manager_TabMetadataChanged;
        _manager.TabPinnedChanged -= Manager_TabMetadataChanged;

        if (_desktopRadar != null)
        {
            _desktopRadar.PropertyChanged -= DesktopRadar_PropertyChanged;
            _desktopRadar.Dispose();
            DesktopRadar = null;
        }
    }

    private void ExecuteDockDesktopSelected()
    {
        if (DesktopRadar == null || !_manager.CaptureAllowed)
            return;

        List<WindowCaptureTarget> selected = DesktopRadar.Windows
            .Where(w => w.IsSelected)
            .Select(w => w.ToCaptureTarget())
            .ToList();
        if (selected.Count == 0)
            return;

        Guid targetGroupId = DesktopRadar.SelectedGroupOption?.Id ?? Guid.Empty;
        bool split = DockAsSplit && selected.Count >= 2;
        DockDesktopTargetsRequested?.Invoke(this, new DockDesktopTargetsRequest(selected, targetGroupId, split));
        DesktopRadar.RefreshCommand.Execute(null);
    }

    private void CycleTheme()
    {
        if (_settingsService == null)
            return;
        ThemeMode current = _settingsService.Current.Appearance.ThemeMode;
        ThemeMode next = current switch
        {
            ThemeMode.Dark => ThemeMode.Light,
            ThemeMode.Light => ThemeMode.System,
            _ => ThemeMode.Dark,
        };
        _settingsService.Update(s => s.Appearance.ThemeMode = next);
        OnPropertyChanged(nameof(ActiveThemeLabel));
    }

    private void AddRuleFromDraft()
    {
        if (_templatesService == null)
            return;
        if (string.IsNullOrWhiteSpace(RuleExeDraft) && string.IsNullOrWhiteSpace(RuleTitleDraft))
            return;

        string name = string.IsNullOrWhiteSpace(RuleNameDraft)
            ? (!string.IsNullOrWhiteSpace(RuleExeDraft) ? RuleExeDraft.Trim() : RuleTitleDraft.Trim())
            : RuleNameDraft.Trim();

        var rule = new WorkspaceRule
        {
            Name = name,
            ExePath = RuleExeDraft.Trim(),
            TitleContains = RuleTitleDraft.Trim(),
            TargetGroupId = RuleTargetGroup?.Id,
            Mode = RuleModeIsAuto ? WorkspaceRuleMode.AutoGroup : WorkspaceRuleMode.Suggest,
            Enabled = true,
        };
        _templatesService.AddOrUpdateRule(rule);

        RuleNameDraft = string.Empty;
        RuleExeDraft = string.Empty;
        RuleTitleDraft = string.Empty;
    }

    public void RefreshRules()
    {
        if (_templatesService == null)
            return;

        Rules.Clear();
        foreach (WorkspaceRule rule in _templatesService.GetRules())
            Rules.Add(rule);

        OnPropertyChanged(nameof(RulesCountText));
        OnPropertyChanged(nameof(SectionCountText));
    }

    private void ObserveGroup(Group group)
    {
        if (_observedGroups.Add(group))
        {
            group.Members.CollectionChanged += AnyGroupMembers_CollectionChanged;
            group.PropertyChanged += AnyGroup_PropertyChanged;
        }
    }

    private void UnobserveGroup(Group group)
    {
        if (_observedGroups.Remove(group))
        {
            group.Members.CollectionChanged -= AnyGroupMembers_CollectionChanged;
            group.PropertyChanged -= AnyGroup_PropertyChanged;
        }
    }

    private void AnyGroup_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _selectedGroup) && e.PropertyName == nameof(Group.AccentColor))
            UpdateAccentSwatchSelection();
    }

    private void AnyGroupMembers_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(RailMetricsText));
        if (_selectedGroup != null && ReferenceEquals(sender, _selectedGroup.Members))
        {
            RebuildSelectedGroupMembers();
            OnPropertyChanged(nameof(SelectedGroupSavedTabs));
            OnPropertyChanged(nameof(HasSelectedGroupSavedTabs));
            ((RelayCommand)RestoreGroupCommand).RaiseCanExecuteChanged();
        }
    }

    public void RebuildSelectedGroupMembers()
    {
        SelectedGroupMembers.Clear();
        Group? group = _selectedGroup;
        if (group == null)
        {
            OnPropertyChanged(nameof(HasSelectedGroupLiveMembers));
            return;
        }

        for (int i = 0; i < group.Members.Count; i++)
        {
            CapturedWindow member = group.Members[i];
            var item = new InspectorMemberItem(group, member, isActive: i == group.ActiveIndex);
            SelectedGroupMembers.Add(item);

            if (_iconService != null && !string.IsNullOrWhiteSpace(member.ExePath))
            {
                string exePath = member.ExePath;
                _ = _iconService.GetFileIconAsync(exePath).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result != null
                        && Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
                    {
                        dispatcher.BeginInvoke(() => item.Icon = t.Result);
                    }
                }, TaskScheduler.Default);
            }
        }

        OnPropertyChanged(nameof(HasSelectedGroupLiveMembers));
        OnPropertyChanged(nameof(RailMetricsText));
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
        if (e.OldItems != null)
        {
            foreach (object? item in e.OldItems)
                if (item is Group oldGroup)
                    UnobserveGroup(oldGroup);
        }
        if (e.NewItems != null)
        {
            foreach (object? item in e.NewItems)
                if (item is Group newGroup)
                    ObserveGroup(newGroup);
        }
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (Group existing in _observedGroups.ToList())
                UnobserveGroup(existing);
            foreach (Group current in Groups)
                ObserveGroup(current);
        }

        OnPropertyChanged(nameof(WorkspacesCountText));
        OnPropertyChanged(nameof(SectionCountText));
        OnPropertyChanged(nameof(RailMetricsText));

        if (_ruleTargetGroup == null || !Groups.Contains(_ruleTargetGroup))
            RuleTargetGroup = Groups.FirstOrDefault();

        if (_desktopRadar != null && IsDesktopView)
            _desktopRadar.RefreshCommand.Execute(null);

        if (_selectedGroup == null && Groups.Count > 0)
        {
            SelectedGroup = Groups[0];
            return;
        }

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
        ((RelayCommand)DockDesktopSelectedCommand).RaiseCanExecuteChanged();
    }
}

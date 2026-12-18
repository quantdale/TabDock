using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

public enum SettingsSection
{
    Appearance,
    Shortcuts,
    TabsAndLayouts,
    WorkspacesAndAutomation,
    Diagnostics,
}

public sealed class ShortcutBindingRowViewModel : ViewModelBase
{
    private string _gestureText;
    private HotkeyRegistrationStatus _status;
    private string? _statusDetail;

    public ShortcutBindingRowViewModel(
        HotkeyAction action,
        string displayName,
        string? gestureText,
        HotkeyRegistrationStatus status,
        string? statusDetail)
    {
        Action = action;
        DisplayName = displayName;
        _gestureText = gestureText ?? string.Empty;
        _status = status;
        _statusDetail = statusDetail;
    }

    public HotkeyAction Action { get; }
    public string ActionKey => Action.ToString();
    public string DisplayName { get; }

    public string GestureText
    {
        get => _gestureText;
        set => SetProperty(ref _gestureText, value ?? string.Empty);
    }

    public HotkeyRegistrationStatus Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(HasConflict));
                OnPropertyChanged(nameof(IsRegistered));
            }
        }
    }

    public string? StatusDetail
    {
        get => _statusDetail;
        private set => SetProperty(ref _statusDetail, value);
    }

    public bool IsRegistered => Status == HotkeyRegistrationStatus.Registered;

    public bool HasConflict => Status is HotkeyRegistrationStatus.ExternalConflict
        or HotkeyRegistrationStatus.InternalConflict
        or HotkeyRegistrationStatus.InvalidGesture
        or HotkeyRegistrationStatus.Win32Error;

    public string StatusLabel => Status switch
    {
        HotkeyRegistrationStatus.Registered => "Active",
        HotkeyRegistrationStatus.Disabled => "Disabled",
        HotkeyRegistrationStatus.ExternalConflict => "External conflict",
        HotkeyRegistrationStatus.InternalConflict => "Duplicate shortcut",
        HotkeyRegistrationStatus.InvalidGesture => "Invalid",
        HotkeyRegistrationStatus.Win32Error => "Unavailable",
        _ => Status.ToString(),
    };

    public void UpdateResult(HotkeyBindingResult result)
    {
        Status = result.Status;
        StatusDetail = result.Detail;
        if (result.Status == HotkeyRegistrationStatus.Registered && result.Gesture.HasValue)
            GestureText = result.Gesture.Value.ToCanonicalString();
    }
}

/// <summary>
/// View-model for the dedicated Settings window (<see cref="Views.SettingsWindow"/>).
/// All mutations persist immediately via <see cref="SettingsService"/> and apply
/// live across open windows without restarting TabDock.
/// </summary>
public sealed class SettingsViewModel : ViewModelBase
{
    private readonly SettingsService _settings;
    private readonly HotkeyService? _hotkeys;
    private readonly StartupRegistrationService? _startup;
    private readonly Func<Task<string>>? _exportDiagnosticsAsync;
    private readonly Action? _openLogsAction;
    private readonly List<ShortcutBindingRowViewModel> _allShortcuts = new();

    private SettingsSection _selectedSection = SettingsSection.Appearance;
    private ThemeMode _themeMode;
    private DensityMode _densityMode;
    private ReduceMotionMode _reduceMotionMode;
    private MiddleClickTabAction _middleClickAction;
    private SplitOrientationPreference _defaultSplitOrientation;
    private bool _flushDivider;
    private bool _allowTemplateAppLaunch;
    private bool _enableAutoGroupRules;
    private bool _runAtStartup;
    private string _shortcutSearch = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _isLoading;

    public SettingsViewModel(
        SettingsService settings,
        HotkeyService? hotkeys = null,
        StartupRegistrationService? startup = null,
        Func<Task<string>>? exportDiagnosticsAsync = null,
        Action? openLogsAction = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _hotkeys = hotkeys;
        _startup = startup;
        _exportDiagnosticsAsync = exportDiagnosticsAsync;
        _openLogsAction = openLogsAction;

        SelectSectionCommand = new RelayCommand(param =>
        {
            if (param is SettingsSection section)
                SelectedSection = section;
            else if (param is string s && Enum.TryParse(s, out SettingsSection parsed))
                SelectedSection = parsed;
        });

        ApplyShortcutCommand = new RelayCommand(param =>
        {
            if (param is ShortcutBindingRowViewModel row)
                ApplyShortcutRow(row);
        });

        ClearShortcutCommand = new RelayCommand(param =>
        {
            if (param is ShortcutBindingRowViewModel row)
            {
                row.GestureText = string.Empty;
                ApplyShortcutRow(row);
            }
        });

        RestoreDefaultShortcutsCommand = new RelayCommand(_ => RestoreDefaultShortcuts());
        ExportDiagnosticsCommand = new RelayCommand(_ => _ = ExportDiagnosticsAsync());
        OpenLogsCommand = new RelayCommand(_ => OpenLogs());

        LoadFromCurrentSettings();
    }

    public IReadOnlyList<ThemeMode> ThemeModes { get; } = new[] { ThemeMode.System, ThemeMode.Dark, ThemeMode.Light };
    public IReadOnlyList<DensityMode> DensityModes { get; } = new[] { DensityMode.Comfortable, DensityMode.Compact };
    public IReadOnlyList<ReduceMotionMode> ReduceMotionModes { get; } = new[] { ReduceMotionMode.System, ReduceMotionMode.On };
    public IReadOnlyList<MiddleClickTabAction> MiddleClickActions { get; } = new[] { MiddleClickTabAction.Detach, MiddleClickTabAction.Close, MiddleClickTabAction.None };
    public IReadOnlyList<SplitOrientationPreference> SplitOrientations { get; } = new[] { SplitOrientationPreference.Vertical, SplitOrientationPreference.Horizontal };
    public IReadOnlyList<string> DividerModes { get; } = new[] { "4px gutter", "0px flush" };

    public ObservableCollection<ShortcutBindingRowViewModel> FilteredShortcuts { get; } = new();

    public ICommand SelectSectionCommand { get; }
    public ICommand ApplyShortcutCommand { get; }
    public ICommand ClearShortcutCommand { get; }
    public ICommand RestoreDefaultShortcutsCommand { get; }
    public ICommand ExportDiagnosticsCommand { get; }
    public ICommand OpenLogsCommand { get; }

    public SettingsSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                OnPropertyChanged(nameof(IsAppearanceSection));
                OnPropertyChanged(nameof(IsShortcutsSection));
                OnPropertyChanged(nameof(IsTabsAndLayoutsSection));
                OnPropertyChanged(nameof(IsWorkspacesAndAutomationSection));
                OnPropertyChanged(nameof(IsDiagnosticsSection));
            }
        }
    }

    public bool IsAppearanceSection => SelectedSection == SettingsSection.Appearance;
    public bool IsShortcutsSection => SelectedSection == SettingsSection.Shortcuts;
    public bool IsTabsAndLayoutsSection => SelectedSection == SettingsSection.TabsAndLayouts;
    public bool IsWorkspacesAndAutomationSection => SelectedSection == SettingsSection.WorkspacesAndAutomation;
    public bool IsDiagnosticsSection => SelectedSection == SettingsSection.Diagnostics;

    public ThemeMode ThemeMode
    {
        get => _themeMode;
        set
        {
            if (SetProperty(ref _themeMode, value) && !_isLoading)
                _settings.Update(s => s.Appearance.ThemeMode = value);
        }
    }

    public DensityMode DensityMode
    {
        get => _densityMode;
        set
        {
            if (SetProperty(ref _densityMode, value) && !_isLoading)
                _settings.Update(s => s.Appearance.DensityMode = value);
        }
    }

    public ReduceMotionMode ReduceMotionMode
    {
        get => _reduceMotionMode;
        set
        {
            if (SetProperty(ref _reduceMotionMode, value) && !_isLoading)
                _settings.Update(s => s.Appearance.ReduceMotionOverride = value);
        }
    }

    public MiddleClickTabAction MiddleClickAction
    {
        get => _middleClickAction;
        set
        {
            if (SetProperty(ref _middleClickAction, value) && !_isLoading)
                _settings.Update(s => s.TabBehavior.MiddleClickAction = value);
        }
    }

    public SplitOrientationPreference DefaultSplitOrientation
    {
        get => _defaultSplitOrientation;
        set
        {
            if (SetProperty(ref _defaultSplitOrientation, value) && !_isLoading)
                _settings.Update(s => s.Layout.DefaultSplitOrientation = value);
        }
    }

    public string SelectedDividerMode
    {
        get => _flushDivider ? "0px flush" : "4px gutter";
        set
        {
            bool flush = string.Equals(value, "0px flush", StringComparison.Ordinal);
            if (SetProperty(ref _flushDivider, flush))
            {
                OnPropertyChanged(nameof(SelectedDividerMode));
                if (!_isLoading)
                    _settings.Update(s => s.Layout.DividerThicknessDip = flush ? 0 : 4);
            }
        }
    }

    public bool AllowTemplateAppLaunch
    {
        get => _allowTemplateAppLaunch;
        set
        {
            if (SetProperty(ref _allowTemplateAppLaunch, value) && !_isLoading)
                _settings.Update(s => s.Intelligence.AllowTemplateAppLaunch = value);
        }
    }

    public bool EnableAutoGroupRules
    {
        get => _enableAutoGroupRules;
        set
        {
            if (SetProperty(ref _enableAutoGroupRules, value) && !_isLoading)
                _settings.Update(s => s.Intelligence.EnableAutoGroupRules = value);
        }
    }

    public bool CanToggleStartupRegistration => _startup != null && !_startup.IsBlockedByValidationRoot;

    public bool RunAtStartup
    {
        get => _runAtStartup;
        set
        {
            if (_isLoading)
            {
                SetProperty(ref _runAtStartup, value);
                return;
            }
            if (_startup == null || _startup.IsBlockedByValidationRoot)
                return;

            if (_startup.SetRegistered(value, startMinimizedToTray: true, out string? error))
            {
                SetProperty(ref _runAtStartup, value);
                StatusMessage = string.Empty;
            }
            else
            {
                StatusMessage = error ?? "Could not update Windows startup registration.";
                OnPropertyChanged(nameof(RunAtStartup));
            }
        }
    }

    public string ShortcutSearch
    {
        get => _shortcutSearch;
        set
        {
            if (SetProperty(ref _shortcutSearch, value ?? string.Empty))
                RefreshFilteredShortcuts();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
                OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public void LoadFromCurrentSettings()
    {
        _isLoading = true;
        try
        {
            UserSettings current = _settings.Current;
            ThemeMode = current.Appearance.ThemeMode;
            DensityMode = current.Appearance.DensityMode;
            ReduceMotionMode = current.Appearance.ReduceMotionOverride;
            MiddleClickAction = current.TabBehavior.MiddleClickAction;
            DefaultSplitOrientation = current.Layout.DefaultSplitOrientation;
            _flushDivider = current.Layout.DividerThicknessDip == 0;
            OnPropertyChanged(nameof(SelectedDividerMode));
            AllowTemplateAppLaunch = current.Intelligence.AllowTemplateAppLaunch;
            EnableAutoGroupRules = current.Intelligence.EnableAutoGroupRules;
            RunAtStartup = _startup?.IsRegistered() ?? false;

            RebuildShortcutRows(current.Shortcuts);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void RebuildShortcutRows(ShortcutPreferences preferences)
    {
        _allShortcuts.Clear();
        IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult>? liveResults = _hotkeys?.BindingResults;

        foreach (HotkeyAction action in HotkeyRegistrationPolicy.AllActions)
        {
            string key = action.ToString();
            preferences.Bindings.TryGetValue(key, out string? configured);

            HotkeyRegistrationStatus status = string.IsNullOrWhiteSpace(configured)
                ? HotkeyRegistrationStatus.Disabled
                : HotkeyRegistrationStatus.Registered;
            string? detail = null;

            if (liveResults != null && liveResults.TryGetValue(action, out HotkeyBindingResult? live))
            {
                status = live.Status;
                detail = live.Detail;
            }

            _allShortcuts.Add(new ShortcutBindingRowViewModel(
                action,
                FormatActionLabel(action),
                configured,
                status,
                detail));
        }

        RefreshFilteredShortcuts();
    }

    private void RefreshFilteredShortcuts()
    {
        FilteredShortcuts.Clear();
        string query = _shortcutSearch.Trim();
        foreach (ShortcutBindingRowViewModel row in _allShortcuts)
        {
            if (string.IsNullOrEmpty(query)
                || row.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.ActionKey.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.GestureText.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredShortcuts.Add(row);
            }
        }
    }

    private void ApplyShortcutRow(ShortcutBindingRowViewModel changedRow)
    {
        var candidate = new ShortcutPreferences { Bindings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) };
        foreach (ShortcutBindingRowViewModel row in _allShortcuts)
            candidate.Bindings[row.ActionKey] = string.IsNullOrWhiteSpace(row.GestureText) ? null : row.GestureText.Trim();

        Dictionary<HotkeyAction, HotkeyGesture?> parsed = HotkeyRegistrationPolicy.FromPreferences(
            candidate,
            out Dictionary<HotkeyAction, string> parseErrors);
        Dictionary<HotkeyAction, HotkeyBindingResult> precheck = HotkeyRegistrationPolicy.ValidateBindings(
            parsed,
            out bool hasInternalConflict);

        foreach ((HotkeyAction action, string error) in parseErrors)
            precheck[action] = new HotkeyBindingResult(action, null, HotkeyRegistrationStatus.InvalidGesture, error);

        if (hasInternalConflict || parseErrors.Count > 0)
        {
            foreach (ShortcutBindingRowViewModel row in _allShortcuts)
            {
                if (precheck.TryGetValue(row.Action, out HotkeyBindingResult? pre))
                    row.UpdateResult(pre);
            }
            StatusMessage = hasInternalConflict
                ? "Duplicate shortcut detected; resolve the conflict to save."
                : precheck.TryGetValue(changedRow.Action, out HotkeyBindingResult? err) && !string.IsNullOrWhiteSpace(err.Detail)
                    ? err.Detail!
                    : "Invalid shortcut gesture.";
            return;
        }

        _settings.Update(s => s.Shortcuts = candidate);
        if (_hotkeys != null)
        {
            IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results = _hotkeys.ApplyBindings(candidate);
            ApplyResultsToRows(results);
        }
        else
        {
            foreach (ShortcutBindingRowViewModel row in _allShortcuts)
            {
                HotkeyRegistrationStatus status = string.IsNullOrWhiteSpace(row.GestureText)
                    ? HotkeyRegistrationStatus.Disabled
                    : HotkeyRegistrationStatus.Registered;
                row.UpdateResult(new HotkeyBindingResult(row.Action, parsed[row.Action], status));
            }
        }

        StatusMessage = string.Empty;
    }

    public void RestoreDefaultShortcuts()
    {
        var defaults = new ShortcutPreferences { Bindings = ShortcutPreferences.CreateDefaultBindings() };
        foreach (ShortcutBindingRowViewModel row in _allShortcuts)
        {
            defaults.Bindings.TryGetValue(row.ActionKey, out string? gesture);
            row.GestureText = gesture ?? string.Empty;
        }

        _settings.Update(s => s.Shortcuts = defaults);
        if (_hotkeys != null)
        {
            IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results = _hotkeys.ApplyBindings(defaults);
            ApplyResultsToRows(results);
        }
        else
        {
            RebuildShortcutRows(defaults);
        }
        StatusMessage = string.Empty;
    }

    private void ApplyResultsToRows(IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results)
    {
        foreach (ShortcutBindingRowViewModel row in _allShortcuts)
        {
            if (results.TryGetValue(row.Action, out HotkeyBindingResult? result))
                row.UpdateResult(result);
        }
    }

    private async Task ExportDiagnosticsAsync()
    {
        if (_exportDiagnosticsAsync == null)
            return;

        try
        {
            string output = await _exportDiagnosticsAsync().ConfigureAwait(true);
            StatusMessage = $"Exported: {DiagnosticEnvironmentService.RedactPath(output)}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Export failed: {ex.Message}";
        }
    }

    private void OpenLogs()
    {
        try
        {
            _openLogsAction?.Invoke();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open logs: {ex.Message}";
        }
    }

    private static string FormatActionLabel(HotkeyAction action) => action switch
    {
        HotkeyAction.CaptureWindow => "Capture window",
        HotkeyAction.DockActiveWindow => "Dock active window",
        HotkeyAction.QuickSwitcher => "Quick switcher",
        HotkeyAction.DiagnosticExport => "Export diagnostics",
        HotkeyAction.PreviousTab => "Previous tab",
        HotkeyAction.NextTab => "Next tab",
        HotkeyAction.SplitShrink => "Shrink split pane",
        HotkeyAction.SplitGrow => "Grow split pane",
        HotkeyAction.EmergencyReleaseAll => "Emergency undock all windows",
        _ => action.ToString(),
    };
}

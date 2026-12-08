using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

public sealed class WorkspaceRestoreCandidateOption
{
    public WindowCaptureTarget Target { get; }
    public string DisplayText { get; }

    public WorkspaceRestoreCandidateOption(WindowCaptureTarget target)
    {
        Target = target;
        string title = string.IsNullOrWhiteSpace(target.Title) ? target.ClassName : target.Title.Trim();
        DisplayText = title;
    }

    public override string ToString() => DisplayText;
}

public sealed class WorkspaceRestoreItemViewModel : ViewModelBase
{
    private bool _isSelected;
    private bool _launchIfMissing;
    private WorkspaceRestoreCandidateOption? _selectedCandidate;
    private RestoreItemOutcome _outcome;
    private string _statusDetail;

    public WorkspaceTemplateSlot Slot { get; }
    public WorkspaceMatchTier InitialTier { get; }
    public bool CanLaunch { get; }
    public ObservableCollection<WorkspaceRestoreCandidateOption> CandidateOptions { get; } = new();

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Slot.CustomLabel))
                return Slot.CustomLabel;
            if (!string.IsNullOrWhiteSpace(Slot.TitleHint))
                return Slot.TitleHint;
            return ExeFileName;
        }
    }

    public string ExeFileName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Slot.ExePath))
                return "Unknown app";
            string name = Path.GetFileName(Slot.ExePath);
            return string.IsNullOrWhiteSpace(name) ? Slot.ExePath : name;
        }
    }

    public bool IsAmbiguous => InitialTier == WorkspaceMatchTier.Ambiguous;
    public bool IsMissing => InitialTier == WorkspaceMatchTier.Missing;
    public bool IsMatched => InitialTier is WorkspaceMatchTier.Tier1Exact or WorkspaceMatchTier.Tier2UniqueExeClass;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
                OnPropertyChanged(nameof(IsActionable));
        }
    }

    public bool LaunchIfMissing
    {
        get => _launchIfMissing;
        set
        {
            bool effective = CanLaunch && value;
            if (SetProperty(ref _launchIfMissing, effective))
            {
                if (effective)
                    IsSelected = true;
                OnPropertyChanged(nameof(IsActionable));
            }
        }
    }

    public WorkspaceRestoreCandidateOption? SelectedCandidate
    {
        get => _selectedCandidate;
        set
        {
            if (SetProperty(ref _selectedCandidate, value))
            {
                if (value != null)
                    IsSelected = true;
                OnPropertyChanged(nameof(IsActionable));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public RestoreItemOutcome Outcome
    {
        get => _outcome;
        private set
        {
            if (SetProperty(ref _outcome, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusDetail
    {
        get => _statusDetail;
        private set => SetProperty(ref _statusDetail, value);
    }

    public bool IsActionable
        => IsSelected && (SelectedCandidate != null || (CanLaunch && LaunchIfMissing));

    public string StatusText => Outcome switch
    {
        RestoreItemOutcome.Attached => "Attached",
        RestoreItemOutcome.Refused => "Refused",
        RestoreItemOutcome.Failed => "Failed",
        RestoreItemOutcome.Skipped => "Skipped",
        RestoreItemOutcome.Ambiguous => "Pick window",
        RestoreItemOutcome.Missing => "Missing",
        _ => InitialTier switch
        {
            WorkspaceMatchTier.Tier1Exact => "Matched",
            WorkspaceMatchTier.Tier2UniqueExeClass => "Matched",
            WorkspaceMatchTier.Ambiguous => SelectedCandidate != null ? "Selected" : "Pick window",
            WorkspaceMatchTier.Missing => CanLaunch && LaunchIfMissing ? "Launch" : "Missing",
            _ => "Pending",
        },
    };

    public WorkspaceRestoreItemViewModel(WorkspaceSlotMatch match, bool globalAllowTemplateAppLaunch)
    {
        Slot = match.Slot;
        InitialTier = match.Tier;
        CanLaunch = match.Tier == WorkspaceMatchTier.Missing && globalAllowTemplateAppLaunch && match.Slot.AllowLaunch;
        _outcome = RestoreItemOutcome.Pending;
        _statusDetail = string.Empty;

        if (match.MatchedTarget != null)
        {
            var option = new WorkspaceRestoreCandidateOption(match.MatchedTarget);
            CandidateOptions.Add(option);
            _selectedCandidate = option;
            _isSelected = true;
            _statusDetail = match.Tier == WorkspaceMatchTier.Tier1Exact
                ? "Exact executable, class, and title match"
                : "Unique executable and class match";
        }
        else if (match.Tier == WorkspaceMatchTier.Ambiguous)
        {
            foreach (WindowCaptureTarget candidate in match.AmbiguousCandidates)
                CandidateOptions.Add(new WorkspaceRestoreCandidateOption(candidate));
            _isSelected = false;
            _statusDetail = $"{match.AmbiguousCandidates.Count} matching windows";
        }
        else
        {
            _isSelected = false;
            _statusDetail = CanLaunch ? "Not running (launch allowed)" : "Not running";
        }
    }

    public RestoreItemRequest ToRequest()
        => new(
            Slot: Slot,
            SelectedTarget: SelectedCandidate?.Target,
            IsSelected: IsSelected,
            LaunchIfMissing: CanLaunch && LaunchIfMissing,
            InitialTier: InitialTier);

    public void ApplyResult(RestoreItemResult result)
    {
        Outcome = result.Outcome;
        StatusDetail = result.Detail;
    }
}

/// <summary>
/// View-model for the non-blocking inline Restore Workspace sheet shown inside
/// ContainerWindow (for restored groups with saved metadata or template
/// launches). Pre-checks Tier 1/2 matches, requires explicit candidate
/// selection for Ambiguous rows, and surfaces honest per-item outcomes.
/// </summary>
public sealed class WorkspaceRestoreViewModel : ViewModelBase, IDisposable
{
    private readonly WorkspaceRestorationService _restoration;
    private readonly Func<bool> _getAllowTemplateAppLaunch;
    private readonly Func<WorkspaceTemplateSlot, WindowCaptureTarget, (bool Success, string? Error)> _captureTarget;
    private readonly IReadOnlyList<WorkspaceTemplateSlot> _sourceSlots;
    private CancellationTokenSource? _restoreCts;
    private bool _isRestoring;
    private bool _hasCompleted;
    private string _summaryText = string.Empty;
    private bool _disposed;

    public string WorkspaceName { get; }
    public string Heading => $"Restore {WorkspaceName}";
    public ObservableCollection<WorkspaceRestoreItemViewModel> Items { get; } = new();

    public bool IsRestoring
    {
        get => _isRestoring;
        private set
        {
            if (SetProperty(ref _isRestoring, value))
                RaiseCommandStates();
        }
    }

    public bool HasCompleted
    {
        get => _hasCompleted;
        private set
        {
            if (SetProperty(ref _hasCompleted, value))
                RaiseCommandStates();
        }
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public bool CanRestore => !IsRestoring && Items.Any(i => i.IsActionable);
    public bool CanRetry => !IsRestoring && HasCompleted && Items.Any(i => i.Outcome != RestoreItemOutcome.Attached);

    public ICommand RefreshCommand { get; }
    public ICommand RestoreCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand CloseCommand { get; }

    public event EventHandler? CloseRequested;
    public event EventHandler<RestoreBatchResult>? RestoreCompleted;

    public WorkspaceRestoreViewModel(
        string workspaceName,
        IReadOnlyList<WorkspaceTemplateSlot> slots,
        WorkspaceRestorationService restoration,
        Func<bool> getAllowTemplateAppLaunch,
        Func<WindowCaptureTarget, (bool Success, string? Error)> captureTarget)
        : this(
            workspaceName,
            slots,
            restoration,
            getAllowTemplateAppLaunch,
            captureTarget != null
                ? (_, target) => captureTarget(target)
                : throw new ArgumentNullException(nameof(captureTarget)))
    {
    }

    public WorkspaceRestoreViewModel(
        string workspaceName,
        IReadOnlyList<WorkspaceTemplateSlot> slots,
        WorkspaceRestorationService restoration,
        Func<bool> getAllowTemplateAppLaunch,
        Func<WorkspaceTemplateSlot, WindowCaptureTarget, (bool Success, string? Error)> captureTarget)
    {
        WorkspaceName = string.IsNullOrWhiteSpace(workspaceName) ? "Workspace" : workspaceName.Trim();
        _sourceSlots = slots ?? throw new ArgumentNullException(nameof(slots));
        _restoration = restoration ?? throw new ArgumentNullException(nameof(restoration));
        _getAllowTemplateAppLaunch = getAllowTemplateAppLaunch ?? throw new ArgumentNullException(nameof(getAllowTemplateAppLaunch));
        _captureTarget = captureTarget ?? throw new ArgumentNullException(nameof(captureTarget));

        RefreshCommand = new RelayCommand(_ => Refresh(), _ => !IsRestoring);
        RestoreCommand = new RelayCommand(_ => _ = ExecuteRestoreAsync(), _ => CanRestore);
        RetryCommand = new RelayCommand(_ => Retry(), _ => CanRetry);
        CancelCommand = new RelayCommand(_ => CancelRestore(), _ => IsRestoring);
        CloseCommand = new RelayCommand(_ =>
        {
            CancelRestore();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        });

        Refresh();
    }

    public void Refresh()
    {
        if (_disposed || IsRestoring)
            return;

        DetachItemHandlers();
        Items.Clear();
        HasCompleted = false;

        bool allowLaunch = _getAllowTemplateAppLaunch();
        IReadOnlyList<WorkspaceSlotMatch> matches = _restoration.BuildMatchPlan(_sourceSlots);
        foreach (WorkspaceSlotMatch match in matches)
        {
            var item = new WorkspaceRestoreItemViewModel(match, allowLaunch);
            item.PropertyChanged += Item_PropertyChanged;
            Items.Add(item);
        }

        UpdatePreviewSummary();
        RaiseCommandStates();
    }

    public void Retry()
    {
        if (_disposed || IsRestoring)
            return;

        var remainingSlots = Items
            .Where(i => i.Outcome != RestoreItemOutcome.Attached)
            .Select(i => i.Slot)
            .ToList();

        if (remainingSlots.Count == 0)
            return;

        DetachItemHandlers();
        Items.Clear();
        HasCompleted = false;

        bool allowLaunch = _getAllowTemplateAppLaunch();
        IReadOnlyList<WorkspaceSlotMatch> matches = _restoration.BuildMatchPlan(remainingSlots);
        foreach (WorkspaceSlotMatch match in matches)
        {
            var item = new WorkspaceRestoreItemViewModel(match, allowLaunch);
            item.PropertyChanged += Item_PropertyChanged;
            Items.Add(item);
        }

        UpdatePreviewSummary();
        RaiseCommandStates();
    }

    public async Task<RestoreBatchResult?> ExecuteRestoreAsync()
    {
        if (_disposed || IsRestoring)
            return null;

        IsRestoring = true;
        HasCompleted = false;
        SummaryText = "Restoring…";
        _restoreCts?.Dispose();
        _restoreCts = new CancellationTokenSource();

        try
        {
            var requests = Items.Select(i => i.ToRequest()).ToList();
            RestoreBatchResult result = await _restoration.ExecuteRestoreAsync(
                requests,
                _getAllowTemplateAppLaunch(),
                _captureTarget,
                _restoreCts.Token);

            for (int i = 0; i < Math.Min(Items.Count, result.Items.Count); i++)
                Items[i].ApplyResult(result.Items[i]);

            HasCompleted = true;
            SummaryText = FormatOutcomeSummary(result);
            RestoreCompleted?.Invoke(this, result);
            return result;
        }
        finally
        {
            IsRestoring = false;
            RaiseCommandStates();
        }
    }

    public void CancelRestore()
    {
        try
        {
            _restoreCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceRestoreItemViewModel.IsSelected)
            or nameof(WorkspaceRestoreItemViewModel.SelectedCandidate)
            or nameof(WorkspaceRestoreItemViewModel.LaunchIfMissing)
            or nameof(WorkspaceRestoreItemViewModel.IsActionable))
        {
            if (!HasCompleted && !IsRestoring)
                UpdatePreviewSummary();
            RaiseCommandStates();
        }
    }

    private void UpdatePreviewSummary()
    {
        int matched = Items.Count(i => i.IsMatched);
        int ambiguous = Items.Count(i => i.IsAmbiguous);
        int missing = Items.Count(i => i.IsMissing);
        var parts = new List<string>(3);
        if (matched > 0) parts.Add($"{matched} matched");
        if (ambiguous > 0) parts.Add($"{ambiguous} ambiguous");
        if (missing > 0) parts.Add($"{missing} missing");
        SummaryText = parts.Count == 0 ? "No saved windows" : string.Join(" · ", parts);
    }

    private static string FormatOutcomeSummary(RestoreBatchResult result)
    {
        var parts = new List<string>(5);
        if (result.AttachedCount > 0) parts.Add($"{result.AttachedCount} attached");
        if (result.AmbiguousCount > 0) parts.Add($"{result.AmbiguousCount} ambiguous");
        if (result.MissingCount > 0) parts.Add($"{result.MissingCount} missing");
        if (result.RefusedCount > 0) parts.Add($"{result.RefusedCount} refused");
        if (result.FailedCount > 0) parts.Add($"{result.FailedCount} failed");
        if (result.SkippedCount > 0) parts.Add($"{result.SkippedCount} skipped");
        string summary = parts.Count == 0 ? "Nothing restored" : string.Join(" · ", parts);
        return result.WasCanceled ? summary + " (canceled)" : summary;
    }

    private void RaiseCommandStates()
    {
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanRetry));
        ((RelayCommand)RefreshCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RestoreCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RetryCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CancelCommand).RaiseCanExecuteChanged();
    }

    private void DetachItemHandlers()
    {
        foreach (WorkspaceRestoreItemViewModel item in Items)
            item.PropertyChanged -= Item_PropertyChanged;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DetachItemHandlers();
        CancelRestore();
        _restoreCts?.Dispose();
        _restoreCts = null;
    }
}

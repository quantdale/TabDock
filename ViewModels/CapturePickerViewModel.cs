using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

/// <summary>
/// View-model for the capture-picker dialog and inline container picker.
/// Lists top-level windows, keeps valid selections stable across refreshes,
/// and exposes a lightweight client-side filter so large desktops remain usable.
/// </summary>
public sealed class CapturePickerViewModel : ViewModelBase, IDisposable
{
    private readonly GroupManager _manager;
    private readonly IconService _icons;
    private readonly LoggingService _log;
    private readonly Dispatcher? _dispatcher;
    private readonly Func<IEnumerable<WindowInfo>>? _testCandidateSource;
    private readonly BatchingObservableCollection<WindowInfo> _filteredWindows = new();
    private readonly HashSet<WindowInfo> _currentWindowSet = new();
    private GroupOption? _selectedGroupOption;
    private CancellationTokenSource? _iconLoadCancellation;
    private int _refreshGeneration;
    private bool _disposed;
    private Task _iconResolutionCompletion = Task.CompletedTask;
    private string _searchText = string.Empty;
    private int _selectionNotificationBatchDepth;
    private bool _selectionNotificationPending;
    private readonly Action<int>? _testIconBatchObserver;

    private const int IconDispatchBatchSize = 32;

    public ObservableCollection<WindowInfo> Windows { get; } = new();
    public ReadOnlyObservableCollection<WindowInfo> FilteredWindows { get; }
    public ObservableCollection<GroupOption> Groups { get; } = new();

    public GroupOption? SelectedGroupOption
    {
        get => _selectedGroupOption;
        set => SetProperty(ref _selectedGroupOption, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty))
                return;
            ApplyFilter();
        }
    }

    public bool HasSelection
    {
        get
        {
            foreach (var w in Windows)
                if (w.IsSelected)
                    return true;
            return false;
        }
    }

    public int SelectedCount => Windows.Count(w => w.IsSelected);

    /// <summary>Checked targets remain authoritative even when search hides their rows.</summary>
    public int HiddenSelectedCount => SelectedCount - _filteredWindows.Count(w => w.IsSelected);

    public string SelectionSummary
    {
        get
        {
            int count = SelectedCount;
            int hidden = HiddenSelectedCount;
            if (hidden > 0)
                return $"{count} selected · {hidden} hidden";
            return count switch
            {
                0 => "Select one or more windows",
                1 => "1 window selected",
                _ => $"{count} windows selected",
            };
        }
    }

    private static readonly HashSet<string> s_shellHostClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
    };

    private int _elevatedSkippedCount;

    public int ElevatedSkippedCount
    {
        get => _elevatedSkippedCount;
        private set
        {
            if (SetProperty(ref _elevatedSkippedCount, value))
            {
                OnPropertyChanged(nameof(HasElevatedSkipped));
                OnPropertyChanged(nameof(ElevatedSkippedHintText));
            }
        }
    }

    public bool HasElevatedSkipped => _elevatedSkippedCount > 0;

    public string ElevatedSkippedHintText => _elevatedSkippedCount switch
    {
        0 => string.Empty,
        1 => "1 admin window hidden — run TabDock as administrator to capture",
        _ => $"{_elevatedSkippedCount} admin windows hidden — run TabDock as administrator to capture",
    };

    public bool HasFilteredWindows => _filteredWindows.Count > 0;

    public string EmptyFilterHeading => Windows.Count == 0
        ? "No windows available"
        : "No matching windows";

    public string EmptyFilterText => Windows.Count == 0
        ? "Open a window, then refresh."
        : "Try another title, app, or window class.";

    public bool CaptureAllowed => _manager.CaptureAllowed;
    public string CaptureAdmissionReason => _manager.CaptureAdmissionReason;
    public bool CaptureAdmissionBlocked => !CaptureAllowed;

    /// <summary>
    /// Explains the primary capture action's current state for assistive
    /// technology and for the disabled-hover tooltip: admission first, then
    /// whether a selection exists.
    /// </summary>
    public string GroupSelectedHelpText
        => !CaptureAllowed
            ? $"Capture is unavailable: {CaptureAdmissionReason}"
            : HiddenSelectedCount > 0
                ? $"Add all selected windows, including {HiddenSelectedCount} hidden by search, to the destination workspace."
                : HasSelection
                    ? "Add the selected windows to the destination workspace."
                    : "Select at least one window first.";

    public ICommand RefreshCommand { get; }
    public ICommand GroupSelectedCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SelectAllVisibleCommand { get; }
    public ICommand ClearSelectionCommand { get; }

    public event EventHandler? GroupingRequested;
    public event EventHandler? Canceled;

    /// <summary>
    /// Completes when the current refresh has finished its bounded background
    /// icon extraction. Row updates are still marshalled to the UI dispatcher;
    /// this task is primarily useful for diagnostics/performance measurement.
    /// </summary>
    public Task IconResolutionCompletion => _iconResolutionCompletion;

    public CapturePickerViewModel(GroupManager manager, IconService icons, LoggingService log)
        : this(manager, icons, log, testCandidateSource: null)
    {
    }

    internal CapturePickerViewModel(
        GroupManager manager,
        IconService icons,
        LoggingService log,
        Func<IEnumerable<WindowInfo>>? testCandidateSource,
        Dispatcher? testDispatcher = null,
        Action<int>? testIconBatchObserver = null)
    {
        _manager = manager;
        _icons = icons;
        _log = log;
        // Production resolves the WPF application dispatcher; headless tests
        // inject their own so row-icon marshalling stays observable.
        _dispatcher = testDispatcher ?? Application.Current?.Dispatcher;
        _testCandidateSource = testCandidateSource;
        _testIconBatchObserver = testIconBatchObserver;
        FilteredWindows = new ReadOnlyObservableCollection<WindowInfo>(_filteredWindows);

        RefreshCommand = new RelayCommand(_ => Refresh());
        GroupSelectedCommand = new RelayCommand(
            _ => GroupingRequested?.Invoke(this, EventArgs.Empty),
            _ => HasSelection && _manager.CaptureAllowed);
        CancelCommand = new RelayCommand(_ => Canceled?.Invoke(this, EventArgs.Empty));
        SelectAllVisibleCommand = new RelayCommand(
            _ => SelectAllVisible(),
            _ => _filteredWindows.Any(w => w.IsCapturable && !w.IsSelected));
        ClearSelectionCommand = new RelayCommand(
            _ => ClearSelection(),
            _ => HasSelection);

        _manager.CaptureAdmissionChanged += Manager_CaptureAdmissionChanged;

        Refresh();
    }

    public void Refresh()
    {
        if (_disposed)
            return;

        // Refresh used to clear every checkbox even when the same native window
        // was still present. Preserve only a strong UI identity: HWND + PID +
        // GUI thread + process-start token + stable class + executable path.
        // A recycled handle or reused PID alone is never enough.
        HashSet<WindowSelectionKey> previouslySelected = Windows
            .Where(w => w.IsSelected)
            .Select(WindowSelectionKey.From)
            .ToHashSet();

        CancelIconResolution();
        int refreshGeneration = unchecked(++_refreshGeneration);
        Stopwatch stopwatch = Stopwatch.StartNew();
        int windowsSeen = 0;
        int candidates = 0;
        var uncachedIcons = new List<IconWorkItem>();
        var processImagePathCache = new Dictionary<uint, string?>();
        var processStartCache = new Dictionary<uint, long>();
        Guid? previouslySelectedGroupId = SelectedGroupOption?.Id;
        DetachRowHandlers();
        Windows.Clear();
        _currentWindowSet.Clear();
        Groups.Clear();

        Groups.Add(new GroupOption(Guid.Empty, "<New workspace>"));
        foreach (var g in _manager.Groups)
        {
            Groups.Add(new GroupOption(g.Id, g.Name));
        }
        // Refreshing the expensive desktop enumeration must not silently
        // change the destination selected by the user. Resetting to
        // <New group> here caused a refresh from an existing container to
        // create an unintended empty group when the subsequent capture was
        // cancelled or failed.
        SelectedGroupOption = SelectGroupAfterRefresh(Groups, previouslySelectedGroupId);

        // The filters below run for every top-level window on the desktop
        // (typically a few hundred, of which a handful are real candidates), so
        // they are ordered cheapest-first: two style/text reads eliminate the
        // vast majority before the enumeration spends anything on a cross-process
        // DWM query or on opening a process handle (PERF25-04). The set of
        // windows offered is unchanged — every filter is independent of the
        // others, so only the order in which they reject differs.
        if (_testCandidateSource != null)
        {
            foreach (WindowInfo info in _testCandidateSource())
            {
                // The deterministic source is a seam after the native
                // visibility/title/process probes, but it must retain the
                // same duplicate-capture admission filter as production so
                // tests can exercise a target becoming captured elsewhere.
                if (_manager.IsCapturedWindow(info.Hwnd))
                    continue;
                AddCandidate(info, previouslySelected, uncachedIcons, ref candidates);
            }
        }
        else
        {
            int elevatedSkipped = 0;
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                windowsSeen++;
                try
                {
                    if (!NativeMethods.IsWindowVisible(hwnd))
                        return true;

                    nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
                    if (((long)exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
                        return true;

                    string? title = NativeMethods.GetWindowTextString(hwnd);
                    if (string.IsNullOrWhiteSpace(title))
                        return true;

                    string? className = NativeMethods.GetClassNameString(hwnd);
                    if (string.IsNullOrEmpty(className) || s_shellHostClasses.Contains(className))
                        return true;

                    if (_manager.IsOwnWindow(hwnd))
                        return true;

                    if (_manager.IsCapturedWindow(hwnd))
                        return true;

                    if (NativeMethods.IsWindowCloaked(hwnd))
                        return true;

                    uint threadId = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pid == 0 || threadId == 0)
                        return true;

                    if (!processImagePathCache.TryGetValue(pid, out string? exe))
                    {
                        exe = _icons.GetProcessImagePath(pid);
                        processImagePathCache[pid] = exe;
                    }

                    if (NativeMethods.IsPhantomApplicationFrameHost(hwnd, className, exe))
                        return true;

                    bool isElevatedBlocked = NativeMethods.IsHigherIntegrityThanCurrentProcess(pid);

                    if (!isElevatedBlocked && string.IsNullOrWhiteSpace(exe))
                    {
                        isElevatedBlocked = true;
                    }

                    // Shepherd requires a process-instance identity before it
                    // can durably admit a guest. Elevated/UIPI windows stay
                    // visible in the list with an explicit "Admin (Elevated)"
                    // badge and disabled checkbox rather than failing mid-capture.
                    if (!processStartCache.TryGetValue(pid, out long processStart))
                    {
                        processStart = NativeMethods.GetProcessStartTimeUtcTicks(pid);
                        processStartCache[pid] = processStart;
                    }
                    if (!isElevatedBlocked && processStart == 0)
                    {
                        isElevatedBlocked = true;
                    }

                    if (isElevatedBlocked)
                        elevatedSkipped++;

                    var info = new WindowInfo(
                        hwnd,
                        pid,
                        className,
                        title,
                        exe ?? string.Empty,
                        threadId,
                        processStart,
                        isElevatedBlocked);
                    AddCandidate(info, previouslySelected, uncachedIcons, ref candidates);
                    return true;
                }
                catch (Exception ex)
                {
                    // One window/process probe throwing (a process exiting
                    // between enumeration and handle open, an injected failure)
                    // must not crash the whole picker; skip that window.
                    _log.LogException($"PICKER[refresh] probe failed for 0x{hwnd.ToInt64():X}", ex);
                    return true;
                }
            }, IntPtr.Zero);
            ElevatedSkippedCount = elevatedSkipped;
        }

        ApplyFilter();
        NotifySelectionState();
        QueueIconResolution(refreshGeneration, uncachedIcons);

        stopwatch.Stop();
        _log.Log($"PICKER[refresh] windowsSeen={windowsSeen} candidates={candidates} elapsedMs={stopwatch.ElapsedMilliseconds}");
    }

    private void AddCandidate(
        WindowInfo info,
        IReadOnlySet<WindowSelectionKey> previouslySelected,
        List<IconWorkItem> uncachedIcons,
        ref int candidates)
    {
        // Resolve only completed cache entries on the UI thread. A miss is
        // queued for the one bounded worker so rows become visible promptly.
        if (_icons.TryGetCachedFileIcon(info.ExePath, out ImageSource? cachedIcon))
        {
            info.Icon = cachedIcon;
        }
        else if (!string.IsNullOrEmpty(info.ExePath))
        {
            uncachedIcons.Add(new IconWorkItem(info, info.ExePath));
        }

        info.IsSelected = previouslySelected.Contains(WindowSelectionKey.From(info));

        // Only selection changes affect command state. Raising the global
        // requery for every icon assignment turned each refresh into an
        // O(rows^2) CommandManager storm.
        info.PropertyChanged += Row_PropertyChanged;
        Windows.Add(info);
        _currentWindowSet.Add(info);
        candidates++;
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed && sender is WindowInfo row && _currentWindowSet.Contains(row)
            && string.Equals(e.PropertyName, nameof(WindowInfo.IsSelected), StringComparison.Ordinal))
            NotifySelectionState();
    }

    private void DetachRowHandlers()
    {
        foreach (WindowInfo row in _currentWindowSet)
            row.PropertyChanged -= Row_PropertyChanged;
    }

    private void ApplyFilter()
    {
        string query = SearchText.Trim();
        _filteredWindows.ReplaceRange(Windows.Where(row => query.Length == 0
            || row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.ExePath.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase)));

        OnPropertyChanged(nameof(HasFilteredWindows));
        OnPropertyChanged(nameof(EmptyFilterHeading));
        OnPropertyChanged(nameof(EmptyFilterText));
        OnPropertyChanged(nameof(HiddenSelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(GroupSelectedHelpText));
        ((RelayCommand)SelectAllVisibleCommand).RaiseCanExecuteChanged();
    }

    private void SelectAllVisible()
    {
        BeginSelectionNotificationBatch();
        try
        {
            foreach (WindowInfo row in _filteredWindows)
            {
                if (row.IsCapturable)
                    row.IsSelected = true;
            }
        }
        finally
        {
            EndSelectionNotificationBatch();
        }
    }

    private void ClearSelection()
    {
        BeginSelectionNotificationBatch();
        try
        {
            foreach (WindowInfo row in Windows)
                row.IsSelected = false;
        }
        finally
        {
            EndSelectionNotificationBatch();
        }
    }

    private void NotifySelectionState()
    {
        if (_selectionNotificationBatchDepth > 0)
        {
            _selectionNotificationPending = true;
            return;
        }

        NotifySelectionStateCore();
    }

    private void NotifySelectionStateCore()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HiddenSelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(GroupSelectedHelpText));
        ((RelayCommand)GroupSelectedCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SelectAllVisibleCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ClearSelectionCommand).RaiseCanExecuteChanged();
    }

    private void BeginSelectionNotificationBatch() => _selectionNotificationBatchDepth++;

    private void EndSelectionNotificationBatch()
    {
        if (_selectionNotificationBatchDepth == 0)
            return;

        _selectionNotificationBatchDepth--;
        if (_selectionNotificationBatchDepth == 0 && _selectionNotificationPending)
        {
            _selectionNotificationPending = false;
            NotifySelectionStateCore();
        }
    }

    private void QueueIconResolution(int refreshGeneration, IReadOnlyList<IconWorkItem> requests)
    {
        _iconResolutionCompletion = Task.CompletedTask;
        if (requests.Count == 0)
            return;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _iconResolutionCompletion = completion.Task;
        var cancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = cancellation.Token;
        _iconLoadCancellation = cancellation;
        _ = Task.Run(() => ResolveIconsOnWorker(
            refreshGeneration,
            requests,
            cancellationToken,
            cancellation,
            completion));
    }

    private async Task ResolveIconsOnWorker(
        int refreshGeneration,
        IReadOnlyList<IconWorkItem> requests,
        CancellationToken cancellationToken,
        CancellationTokenSource cancellation,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            var pendingResults = new List<IconResult>(IconDispatchBatchSize);
            foreach (IconWorkItem request in requests)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                ImageSource? icon = null;
                try
                {
                    icon = await _icons.GetWindowOrFileIconAsync(request.Row.Hwnd, request.ExePath, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // One cosmetic icon failure must not abort the remaining
                    // candidates. IconService normally converts extraction
                    // failures to a cached null; this protects the worker from
                    // an injected or future resolver failure as well.
                    _log.LogException("Capture picker icon resolution", ex);
                }

                if (cancellationToken.IsCancellationRequested)
                    return;

                pendingResults.Add(new IconResult(request.Row, icon));
                if (pendingResults.Count >= IconDispatchBatchSize)
                {
                    PostIconResults(refreshGeneration, pendingResults);
                    pendingResults.Clear();
                }
            }

            if (pendingResults.Count > 0)
                PostIconResults(refreshGeneration, pendingResults);
            completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            _log.LogException("Capture picker icon worker", ex);
            completion.TrySetException(ex);
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
                completion.TrySetCanceled(cancellationToken);

            // Either the worker or the UI-side cancellation path owns disposal,
            // never both. The token is safe for the worker to inspect even when
            // the UI wins the exchange and disposes the source concurrently.
            if (ReferenceEquals(Interlocked.CompareExchange(
                    ref _iconLoadCancellation,
                    null,
                    cancellation),
                cancellation))
            {
                cancellation.Dispose();
            }
        }
    }

    private void PostIconResults(
        int refreshGeneration,
        IReadOnlyList<IconResult> results)
    {
        if (_dispatcher == null || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        IconResult[] batch = results.ToArray();
        _testIconBatchObserver?.Invoke(batch.Length);
        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                if (_disposed || refreshGeneration != _refreshGeneration)
                    return;

                foreach (IconResult result in batch)
                {
                    if (_currentWindowSet.Contains(result.Row))
                        result.Row.Icon = result.Icon;
                }
            }));
        }
        catch (InvalidOperationException)
        {
            // The picker can close while the worker is between extraction and
            // dispatch. Closing invalidates the generation and cancellation;
            // a dispatcher shutdown is a benign final race.
        }
    }

    private void CancelIconResolution()
    {
        CancellationTokenSource? cancellation = Interlocked.Exchange(
            ref _iconLoadCancellation,
            null);
        if (cancellation == null)
            return;

        cancellation.Cancel();
        cancellation.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DetachRowHandlers();
        _manager.CaptureAdmissionChanged -= Manager_CaptureAdmissionChanged;
        unchecked { _refreshGeneration++; }
        CancelIconResolution();
    }

    private void Manager_CaptureAdmissionChanged(object? sender, CaptureAdmissionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(CaptureAllowed));
        OnPropertyChanged(nameof(CaptureAdmissionReason));
        OnPropertyChanged(nameof(CaptureAdmissionBlocked));
        OnPropertyChanged(nameof(GroupSelectedHelpText));
        ((RelayCommand)GroupSelectedCommand).RaiseCanExecuteChanged();
    }

    private sealed record IconWorkItem(WindowInfo Row, string ExePath);

    private sealed record IconResult(WindowInfo Row, ImageSource? Icon);

    private readonly record struct WindowSelectionKey(
        IntPtr Hwnd,
        uint ProcessId,
        uint WindowThreadId,
        long ProcessStartTimeUtcTicks,
        string ClassName,
        string ExePath)
    {
        public static WindowSelectionKey From(WindowInfo row)
            => new(
                row.Hwnd,
                row.ProcessId,
                row.WindowThreadId,
                row.ProcessStartTimeUtcTicks,
                row.ClassName,
                row.ExePath);

        public bool Equals(WindowSelectionKey other)
            => Hwnd == other.Hwnd
                && ProcessId == other.ProcessId
                && WindowThreadId == other.WindowThreadId
                && ProcessStartTimeUtcTicks == other.ProcessStartTimeUtcTicks
                && string.Equals(ClassName, other.ClassName, StringComparison.Ordinal)
                // QueryFullProcessImageName returns a Windows path. The
                // identity comparer must not make a casing-only refresh look
                // like a new executable, while display text remains original.
                && string.Equals(ExePath, other.ExePath, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode()
            => HashCode.Combine(
                Hwnd,
                ProcessId,
                WindowThreadId,
                ProcessStartTimeUtcTicks,
                StringComparer.Ordinal.GetHashCode(ClassName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(ExePath));
    }

    internal static GroupOption? SelectGroupAfterRefresh(
        IEnumerable<GroupOption> options,
        Guid? previouslySelectedGroupId)
        => options.FirstOrDefault(option => option.Id == previouslySelectedGroupId)
            ?? options.FirstOrDefault();

    /// <summary>
    /// Replaces the filtered projection with one Reset notification. Search
    /// changes and Refresh can otherwise emit one collection event per row,
    /// causing WPF virtualization and command requery to process O(rows)
    /// dispatcher work for every candidate. The authoritative Windows
    /// collection remains unchanged.
    /// </summary>
    private sealed class BatchingObservableCollection<T> : ObservableCollection<T>
    {
        public void ReplaceRange(IEnumerable<T> values)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (T value in values)
                Items.Add(value);

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    public sealed class WindowInfo : ViewModelBase
    {
        private bool _isSelected;
        private ImageSource? _icon;

        public IntPtr Hwnd { get; }
        public uint ProcessId { get; }
        public uint WindowThreadId { get; }
        public long ProcessStartTimeUtcTicks { get; }
        public string ClassName { get; }
        public string Title { get; }
        public string ExePath { get; }
        public string ProcessDisplayName { get; }
        public bool IsElevatedBlocked { get; }
        public bool IsCapturable => !IsElevatedBlocked;
        public string ElevatedBadgeText => IsElevatedBlocked ? "Admin (Elevated)" : string.Empty;
        public string CaptureRowToolTip => IsElevatedBlocked
            ? "Running as Administrator — run TabDock as administrator to capture this window"
            : Title;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (IsElevatedBlocked && value)
                    return;
                SetProperty(ref _isSelected, value);
            }
        }

        public ImageSource? Icon
        {
            get => _icon;
            set => SetProperty(ref _icon, value);
        }

        public WindowInfo(
            IntPtr hwnd,
            uint processId,
            string className,
            string title,
            string? exePath,
            uint windowThreadId = 0,
            long processStartTimeUtcTicks = 0,
            bool isElevatedBlocked = false)
        {
            Hwnd = hwnd;
            ProcessId = processId;
            WindowThreadId = windowThreadId;
            ProcessStartTimeUtcTicks = processStartTimeUtcTicks;
            ClassName = className;
            Title = title;
            ExePath = exePath ?? string.Empty;
            IsElevatedBlocked = isElevatedBlocked;
            string fileName = string.IsNullOrWhiteSpace(ExePath)
                ? string.Empty
                : System.IO.Path.GetFileName(ExePath);
            ProcessDisplayName = string.IsNullOrWhiteSpace(fileName)
                ? (isElevatedBlocked ? "Elevated process" : ExePath)
                : fileName;
        }

        public WindowCaptureTarget ToCaptureTarget()
            => new WindowCaptureTarget(Hwnd, ProcessId, ClassName, Title, ExePath)
            {
                WindowThreadId = WindowThreadId,
                ProcessStartTimeUtcTicks = ProcessStartTimeUtcTicks,
            };
    }

    public sealed class GroupOption
    {
        public Guid Id { get; }
        public string Name { get; }

        public GroupOption(Guid id, string name)
        {
            Id = id;
            Name = name;
        }

        public override string ToString() => Name;
    }
}

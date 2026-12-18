using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace TabDock.Services;

/// <summary>
/// Bounded summary of sub-millisecond latency samples in milliseconds.
/// Contains only numeric aggregates (no PII, paths, or window titles).
/// </summary>
public readonly record struct LatencySummary(
    int Count,
    double MedianMs,
    double P95Ms,
    double P99Ms,
    double MaxMs);

/// <summary>
/// Privacy-safe runtime telemetry snapshot exported by --doctor and
/// --support-bundle. Contains only numeric timings and native-call counters.
/// </summary>
public sealed class RuntimeTelemetrySnapshot
{
    public bool Enabled { get; init; }
    public double? FirstPaintMs { get; init; }
    public double? StartupCompleteMs { get; init; }
    public LatencySummary TabSwitch { get; init; }
    public LatencySummary WorkspaceSwitch { get; init; }
    public LatencySummary LayoutAdjust { get; init; }
    public long ShowWindowCount { get; init; }
    public long SetWindowPosCount { get; init; }
    public long DeferBatchCount { get; init; }
    public long SetForegroundCount { get; init; }
    public long JournalCommitCount { get; init; }
    public long StateJsonCommitCount { get; init; }
    public long RequestRelayoutCount { get; init; }
    public long RelayoutGuestsCount { get; init; }

    [JsonIgnore]
    public bool HasData =>
        FirstPaintMs.HasValue
        || StartupCompleteMs.HasValue
        || TabSwitch.Count > 0
        || WorkspaceSwitch.Count > 0
        || LayoutAdjust.Count > 0
        || ShowWindowCount > 0
        || SetWindowPosCount > 0
        || DeferBatchCount > 0
        || SetForegroundCount > 0
        || JournalCommitCount > 0
        || StateJsonCommitCount > 0
        || RequestRelayoutCount > 0
        || RelayoutGuestsCount > 0;
}

/// <summary>
/// Low-overhead, opt-in telemetry for the real TabDock presentation path.
///
/// Everything on hot paths is a zero-allocation no-op while <see cref="Enabled"/>
/// is false. When enabled (via TABDOCK_RUNTIME_TELEMETRY=1 or <see cref="Enabled"/>),
/// records sub-millisecond <see cref="double"/> timings in bounded 256-sample
/// ring buffers across TabSwitch, WorkspaceSwitch, and LayoutAdjust plus startup
/// milestones and native-operation counters.
/// </summary>
public sealed class RuntimeTelemetry
{
    public static RuntimeTelemetry Instance { get; } = new();

    /// <summary>
    /// Master switch. Defaults to false (zero hot-path allocations). Enable
    /// explicitly via the TABDOCK_RUNTIME_TELEMETRY=1 environment variable or
    /// by setting this property before the transitions/counters you want to observe.
    /// </summary>
    public static bool Enabled { get; set; } = string.Equals(
        Environment.GetEnvironmentVariable("TABDOCK_RUNTIME_TELEMETRY"),
        "1",
        StringComparison.Ordinal);

    /// <summary>Upper bound on in-flight transition records.</summary>
    private const int MaxInFlightTransitions = 256;

    /// <summary>Per-metric bounded sample ring capacity.</summary>
    public const int RingCapacity = 256;

    /// <summary>Filename for the persisted privacy-safe telemetry snapshot in ProductStorage logs.</summary>
    public const string SnapshotFileName = "runtime-telemetry.json";

    /// <summary>
    /// Opt-in flag set by the running GUI App after acquiring the single-instance
    /// lease so hot-path sample recording triggers throttled background snapshot
    /// writes without affecting unit tests or CLI processes.
    /// </summary>
    internal bool AutoPersistEnabled { get; set; }
    internal TimeSpan PersistThrottleInterval { get; set; } = TimeSpan.FromSeconds(5);

    private readonly object _persistGate = new();
    private long _lastPersistTimestamp;
    private int _persistQueued;
    private int _trailingFlushScheduled;

    public enum TransitionStage
    {
        InputDown,
        Classified,
        JournalGateComplete,
        OldHides,
        TargetGeometry,
        TargetVisible,
        ForegroundRequested,
        ForegroundObserved,
        Stable,
    }

    private readonly ConcurrentDictionary<int, TransitionRecord> _transitions = new();
    private readonly LatencyRingBuffer _transitionLatencies = new(RingCapacity);
    private readonly LatencyRingBuffer _tabSwitchLatencies = new(RingCapacity);
    private readonly LatencyRingBuffer _workspaceSwitchLatencies = new(RingCapacity);
    private readonly LatencyRingBuffer _layoutAdjustLatencies = new(RingCapacity);
    private int _nextId = 1;

    private readonly object _startupGate = new();
    private double? _firstPaintMs;
    private double? _startupCompleteMs;

    private long _showWindow;
    private long _setWindowPos;
    private long _deferBatch;
    private long _setForeground;
    private long _journalCommit;
    private long _stateJsonCommit;
    private long _requestRelayout;
    private long _relayoutGuests;

    private sealed class TransitionRecord
    {
        public long InputDown = Stopwatch.GetTimestamp();
        public long Classified;
        public long JournalGateComplete;
        public long OldHides;
        public long TargetGeometry;
        public long TargetVisible;
        public long ForegroundRequested;
        public long ForegroundObserved;
        public long Stable;
    }

    private sealed class LatencyRingBuffer
    {
        private readonly double[] _buffer;
        private readonly object _gate = new();
        private int _next;
        private int _count;

        public LatencyRingBuffer(int capacity)
            => _buffer = new double[capacity];

        public int Count
        {
            get
            {
                lock (_gate)
                    return _count;
            }
        }

        public void Add(double valueMs)
        {
            if (double.IsNaN(valueMs) || double.IsInfinity(valueMs) || valueMs < 0)
                return;
            lock (_gate)
            {
                _buffer[_next] = valueMs;
                _next = (_next + 1) % _buffer.Length;
                if (_count < _buffer.Length)
                    _count++;
            }
        }

        public LatencySummary Summarize()
        {
            double[] copy;
            lock (_gate)
            {
                if (_count == 0)
                    return default;
                copy = new double[_count];
                Array.Copy(_buffer, copy, _count);
            }
            Array.Sort(copy);
            return new LatencySummary(
                copy.Length,
                Percentile(copy, 50),
                Percentile(copy, 95),
                Percentile(copy, 99),
                copy[^1]);
        }

        public void Clear()
        {
            lock (_gate)
            {
                _next = 0;
                _count = 0;
            }
        }
    }

    /// <summary>Begins a transition; returns its id, or -1 when telemetry is disabled.</summary>
    public int BeginTransition()
    {
        if (!Enabled)
            return -1;
        while (_transitions.Count >= MaxInFlightTransitions)
        {
            int oldest = int.MaxValue;
            foreach (int key in _transitions.Keys)
                if (key < oldest) oldest = key;
            if (oldest == int.MaxValue || !_transitions.TryRemove(oldest, out _))
                break;
        }
        int id = Interlocked.Increment(ref _nextId);
        _transitions[id] = new TransitionRecord();
        return id;
    }

    public void Mark(int id, TransitionStage stage)
    {
        if (!Enabled || id < 0)
            return;
        if (!_transitions.TryGetValue(id, out TransitionRecord? rec))
            return;
        long ts = Stopwatch.GetTimestamp();
        switch (stage)
        {
            case TransitionStage.InputDown: rec.InputDown = ts; break;
            case TransitionStage.Classified: rec.Classified = ts; break;
            case TransitionStage.JournalGateComplete: rec.JournalGateComplete = ts; break;
            case TransitionStage.OldHides: rec.OldHides = ts; break;
            case TransitionStage.TargetGeometry: rec.TargetGeometry = ts; break;
            case TransitionStage.TargetVisible: rec.TargetVisible = ts; break;
            case TransitionStage.ForegroundRequested: rec.ForegroundRequested = ts; break;
            case TransitionStage.ForegroundObserved: rec.ForegroundObserved = ts; break;
            case TransitionStage.Stable: rec.Stable = ts; break;
        }
    }

    /// <summary>Closes a transition, recording its sub-millisecond end-to-end latency (InputDown -> Stable).</summary>
    public void CompleteTransition(int id)
    {
        if (!Enabled || id < 0)
            return;
        if (_transitions.TryRemove(id, out TransitionRecord? rec) && rec.Stable != 0 && rec.Stable >= rec.InputDown)
        {
            double ms = Stopwatch.GetElapsedTime(rec.InputDown, rec.Stable).TotalMilliseconds;
            _transitionLatencies.Add(ms);
            _tabSwitchLatencies.Add(ms);
            MaybeScheduleThrottledPersist();
        }
    }

    /// <summary>Records one-shot startup milestones (always stored, zero hot-path overhead).</summary>
    public void RecordStartup(double? firstPaintMs, double? startupCompleteMs)
    {
        lock (_startupGate)
        {
            if (firstPaintMs.HasValue && firstPaintMs.Value >= 0 && !double.IsNaN(firstPaintMs.Value) && !double.IsInfinity(firstPaintMs.Value))
                _firstPaintMs = firstPaintMs.Value;
            if (startupCompleteMs.HasValue && startupCompleteMs.Value >= 0 && !double.IsNaN(startupCompleteMs.Value) && !double.IsInfinity(startupCompleteMs.Value))
                _startupCompleteMs = startupCompleteMs.Value;
        }
    }

    public void RecordTabSwitch(double elapsedMs)
    {
        if (Enabled)
        {
            _tabSwitchLatencies.Add(elapsedMs);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordTabSwitchFrom(long startTimestamp)
    {
        if (Enabled && startTimestamp > 0)
        {
            _tabSwitchLatencies.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordWorkspaceSwitch(double elapsedMs)
    {
        if (Enabled)
        {
            _workspaceSwitchLatencies.Add(elapsedMs);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordWorkspaceSwitchFrom(long startTimestamp)
    {
        if (Enabled && startTimestamp > 0)
        {
            _workspaceSwitchLatencies.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordLayoutAdjust(double elapsedMs)
    {
        if (Enabled)
        {
            _layoutAdjustLatencies.Add(elapsedMs);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordLayoutAdjustFrom(long startTimestamp)
    {
        if (Enabled && startTimestamp > 0)
        {
            _layoutAdjustLatencies.Add(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
            MaybeScheduleThrottledPersist();
        }
    }

    public void RecordShowWindow() { if (Enabled) Interlocked.Increment(ref _showWindow); }
    public void RecordSetWindowPos() { if (Enabled) Interlocked.Increment(ref _setWindowPos); }
    public void RecordDeferBatch() { if (Enabled) Interlocked.Increment(ref _deferBatch); }
    public void RecordSetForeground() { if (Enabled) Interlocked.Increment(ref _setForeground); }
    public void RecordJournalCommit() { if (Enabled) Interlocked.Increment(ref _journalCommit); }
    public void RecordStateJsonCommit() { if (Enabled) Interlocked.Increment(ref _stateJsonCommit); }
    public void RecordRequestRelayout() { if (Enabled) Interlocked.Increment(ref _requestRelayout); }
    public void RecordRelayoutGuests() { if (Enabled) Interlocked.Increment(ref _relayoutGuests); }

    public long ShowWindowCount => Volatile.Read(ref _showWindow);
    public long SetWindowPosCount => Volatile.Read(ref _setWindowPos);
    public long DeferBatchCount => Volatile.Read(ref _deferBatch);
    public long SetForegroundCount => Volatile.Read(ref _setForeground);
    public long JournalCommitCount => Volatile.Read(ref _journalCommit);
    public long StateJsonCommitCount => Volatile.Read(ref _stateJsonCommit);
    public long RequestRelayoutCount => Volatile.Read(ref _requestRelayout);
    public long RelayoutGuestsCount => Volatile.Read(ref _relayoutGuests);

    /// <summary>Returns p50/p95/p99 latency in milliseconds over collected transition samples (0 when none).</summary>
    public (double p50, double p95, double p99) LatencyPercentiles()
    {
        LatencySummary summary = _transitionLatencies.Summarize();
        return (summary.MedianMs, summary.P95Ms, summary.P99Ms);
    }

    public int SampleCount => _transitionLatencies.Count;

    public LatencySummary TabSwitchSummary() => _tabSwitchLatencies.Summarize();
    public LatencySummary WorkspaceSwitchSummary() => _workspaceSwitchLatencies.Summarize();
    public LatencySummary LayoutAdjustSummary() => _layoutAdjustLatencies.Summarize();

    public RuntimeTelemetrySnapshot GetSnapshot()
    {
        double? firstPaint;
        double? startupComplete;
        lock (_startupGate)
        {
            firstPaint = _firstPaintMs;
            startupComplete = _startupCompleteMs;
        }

        return new RuntimeTelemetrySnapshot
        {
            Enabled = Enabled,
            FirstPaintMs = firstPaint,
            StartupCompleteMs = startupComplete,
            TabSwitch = _tabSwitchLatencies.Summarize(),
            WorkspaceSwitch = _workspaceSwitchLatencies.Summarize(),
            LayoutAdjust = _layoutAdjustLatencies.Summarize(),
            ShowWindowCount = ShowWindowCount,
            SetWindowPosCount = SetWindowPosCount,
            DeferBatchCount = DeferBatchCount,
            SetForegroundCount = SetForegroundCount,
            JournalCommitCount = JournalCommitCount,
            StateJsonCommitCount = StateJsonCommitCount,
            RequestRelayoutCount = RequestRelayoutCount,
            RelayoutGuestsCount = RelayoutGuestsCount,
        };
    }

    /// <summary>
    /// Returns the in-process snapshot when this process has recorded startup
    /// milestones, latency samples, or native-call counters; otherwise falls
    /// back to the persisted GUI telemetry snapshot in ProductStorage logs so
    /// CLI --doctor and --support-bundle report actual GUI telemetry.
    /// </summary>
    public RuntimeTelemetrySnapshot GetEffectiveSnapshot()
    {
        RuntimeTelemetrySnapshot inProcess = GetSnapshot();
        if (inProcess.HasData)
            return inProcess;

        RuntimeTelemetrySnapshot? persisted = TryReadPersistedSnapshot();
        if (persisted != null && persisted.HasData)
            return persisted;

        return inProcess;
    }

    public static string? TryGetSnapshotPath()
    {
        ProductStorage storage = ProductStorage.Current;
        return storage.IsUsable
            ? Path.Combine(storage.LogsDirectory, SnapshotFileName)
            : null;
    }

    /// <summary>
    /// Writes the current privacy-safe numeric telemetry snapshot atomically to
    /// ProductStorage logs. Best-effort: never throws or blocks callers on IO errors.
    /// </summary>
    public bool PersistSnapshot(string? explicitPath = null)
    {
        if (string.IsNullOrWhiteSpace(explicitPath) && !Enabled)
            return false;
        string? path = string.IsNullOrWhiteSpace(explicitPath)
            ? TryGetSnapshotPath()
            : Path.GetFullPath(explicitPath);
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string tempPath = path + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N") + ".tmp";

        lock (_persistGate)
        {
            try
            {
                RuntimeTelemetrySnapshot snapshot = GetSnapshot();
                string json = JsonSerializer.Serialize(snapshot, RuntimeTelemetryJsonContext.Default.RuntimeTelemetrySnapshot);
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, path, overwrite: true);
                Volatile.Write(ref _lastPersistTimestamp, Stopwatch.GetTimestamp());
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    /// <summary>Queues a best-effort background snapshot flush without blocking the UI thread.</summary>
    public void PersistSnapshotInBackground()
    {
        if (!Enabled || !ProductStorage.Current.IsUsable)
            return;
        ThreadPool.QueueUserWorkItem(static state =>
        {
            ((RuntimeTelemetry)state!).PersistSnapshot();
        }, this);
    }

    /// <summary>
    /// Reads the last persisted privacy-safe telemetry snapshot from ProductStorage logs.
    /// Returns null if missing, unreadable, or storage is unusable.
    /// </summary>
    public static RuntimeTelemetrySnapshot? TryReadPersistedSnapshot(string? explicitPath = null)
    {
        string? path = string.IsNullOrWhiteSpace(explicitPath)
            ? TryGetSnapshotPath()
            : Path.GetFullPath(explicitPath);
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string json = reader.ReadToEnd();
            return JsonSerializer.Deserialize(json, RuntimeTelemetryJsonContext.Default.RuntimeTelemetrySnapshot);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void MaybeScheduleThrottledPersist()
    {
        if (!AutoPersistEnabled || !Enabled)
            return;
        long now = Stopwatch.GetTimestamp();
        long last = Volatile.Read(ref _lastPersistTimestamp);
        TimeSpan throttle = PersistThrottleInterval;
        TimeSpan elapsed = last != 0 ? Stopwatch.GetElapsedTime(last, now) : throttle;
        if (last != 0 && elapsed < throttle)
        {
            ScheduleTrailingPersist(throttle - elapsed);
            return;
        }
        if (Interlocked.CompareExchange(ref _persistQueued, 1, 0) != 0)
        {
            ScheduleTrailingPersist(throttle);
            return;
        }
        Volatile.Write(ref _lastPersistTimestamp, now);
        ThreadPool.QueueUserWorkItem(static state =>
        {
            var self = (RuntimeTelemetry)state!;
            try
            {
                self.PersistSnapshot();
            }
            finally
            {
                Volatile.Write(ref self._persistQueued, 0);
            }
        }, this);
    }

    private void ScheduleTrailingPersist(TimeSpan remaining)
    {
        if (!AutoPersistEnabled || !Enabled)
            return;
        if (Interlocked.CompareExchange(ref _trailingFlushScheduled, 1, 0) != 0)
            return;

        int delayMs = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
        _ = Task.Delay(delayMs).ContinueWith(static (_, state) =>
        {
            var self = (RuntimeTelemetry)state!;
            Volatile.Write(ref self._trailingFlushScheduled, 0);
            if (!self.AutoPersistEnabled || !RuntimeTelemetry.Enabled)
                return;
            Volatile.Write(ref self._lastPersistTimestamp, Stopwatch.GetTimestamp());
            self.PersistSnapshot();
        }, this, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    public static string FormatMetricLine(string name, LatencySummary summary)
    {
        if (summary.Count == 0)
            return $"{name}=count=0";
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}=count={1} medianMs={2:F3} p95Ms={3:F3} p99Ms={4:F3} maxMs={5:F3}",
            name,
            summary.Count,
            summary.MedianMs,
            summary.P95Ms,
            summary.P99Ms,
            summary.MaxMs);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
            return 0;
        double rank = (p / 100.0) * (sorted.Length - 1);
        int lo = (int)Math.Floor(rank);
        int hi = (int)Math.Ceiling(rank);
        if (lo == hi)
            return sorted[lo];
        double frac = rank - lo;
        return sorted[lo] * (1 - frac) + sorted[hi] * frac;
    }

    public void Reset()
    {
        _transitions.Clear();
        _transitionLatencies.Clear();
        _tabSwitchLatencies.Clear();
        _workspaceSwitchLatencies.Clear();
        _layoutAdjustLatencies.Clear();
        lock (_startupGate)
        {
            _firstPaintMs = null;
            _startupCompleteMs = null;
        }
        _showWindow = _setWindowPos = _deferBatch = _setForeground = 0;
        _journalCommit = _stateJsonCommit = _requestRelayout = _relayoutGuests = 0;
        Volatile.Write(ref _lastPersistTimestamp, 0);
        Volatile.Write(ref _persistQueued, 0);
        Volatile.Write(ref _trailingFlushScheduled, 0);
    }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(RuntimeTelemetrySnapshot))]
[JsonSerializable(typeof(LatencySummary))]
internal partial class RuntimeTelemetryJsonContext : JsonSerializerContext
{
}

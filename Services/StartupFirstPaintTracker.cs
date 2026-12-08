using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;

namespace TabDock.Services;

/// <summary>
/// Tracks genuine startup first paint across all windows shown during startup
/// (both the launcher <see cref="Views.MainWindow"/> and any restored
/// <see cref="Views.ContainerWindow"/>).
///
/// Guarantees:
/// 1. First paint is recorded ONLY when a real <see cref="Window.ContentRendered"/>
///    event occurs on a startup-observed window — never fabricated from
///    <see cref="StartupMetrics.StartupCompleteMs"/>.
/// 2. As soon as the first startup window renders, every remaining startup
///    observer is unsubscribed immediately so later windows cannot overwrite
///    or re-log first paint.
/// 3. If a startup window (such as MainWindow when restored containers open)
///    is hidden before rendering, calling <see cref="UnobserveWindow"/> detaches
///    its handler so showing it much later never records a bogus late timestamp.
/// </summary>
internal sealed class StartupFirstPaintTracker
{
    private readonly RuntimeTelemetry _telemetry;
    private readonly Action<string>? _log;
    private readonly Action? _onMilestonesUpdated;
    private readonly List<ObserverEntry> _observers = new();
    private bool _firstPaintRecorded;
    private bool _startupCompleteRecorded;
    private bool _perfLogged;

    private sealed class ObserverEntry
    {
        public required object Key { get; init; }
        public required Action Unsubscribe { get; init; }
    }

    public StartupFirstPaintTracker(
        RuntimeTelemetry telemetry,
        Action<string>? log = null,
        Action? onMilestonesUpdated = null)
    {
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _log = log;
        _onMilestonesUpdated = onMilestonesUpdated;
    }

    public bool HasRecordedFirstPaint => _firstPaintRecorded;

    public int ActiveObserverCount => _observers.Count;

    public void ObserveWindow(Window window)
    {
        if (window == null || _firstPaintRecorded)
            return;

        if (ContainsKey(window))
            return;

        EventHandler? renderedHandler = null;
        EventHandler? closedHandler = null;

        renderedHandler = (_, _) => RecordFirstPaint();
        closedHandler = (_, _) => UnobserveKey(window);

        window.ContentRendered += renderedHandler;
        window.Closed += closedHandler;

        _observers.Add(new ObserverEntry
        {
            Key = window,
            Unsubscribe = () =>
            {
                window.ContentRendered -= renderedHandler;
                window.Closed -= closedHandler;
            },
        });
    }

    /// <summary>
    /// Testable observation hook for non-WPF unit tests: registers an arbitrary
    /// window key with an explicit unsubscribe action and returns the callback
    /// that simulates that window's <c>ContentRendered</c> event.
    /// </summary>
    internal Action ObserveCustom(object key, Action unsubscribe)
    {
        if (_firstPaintRecorded)
            return static () => { };

        if (ContainsKey(key))
            return () => HandleCustomRendered(key);

        _observers.Add(new ObserverEntry
        {
            Key = key,
            Unsubscribe = unsubscribe,
        });
        return () => HandleCustomRendered(key);
    }

    public void UnobserveWindow(Window? window)
    {
        if (window != null)
            UnobserveKey(window);
    }

    internal void UnobserveKey(object key)
    {
        for (int i = _observers.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_observers[i].Key, key))
            {
                ObserverEntry entry = _observers[i];
                _observers.RemoveAt(i);
                entry.Unsubscribe();
            }
        }
    }

    public double MarkStartupComplete()
    {
        double completeMs = StartupMetrics.MarkStartupComplete();
        _startupCompleteRecorded = true;
        // Never fabricate firstPaintMs from startupCompleteMs: pass the real
        // StartupMetrics.FirstPaintMs (null if no window has painted yet).
        _telemetry.RecordStartup(StartupMetrics.FirstPaintMs, completeMs);
        TryLogStartupPerf();
        _onMilestonesUpdated?.Invoke();
        return completeMs;
    }

    public void RecordFirstPaint()
    {
        if (_firstPaintRecorded)
            return;
        _firstPaintRecorded = true;
        DetachAll();

        double firstPaintMs = StartupMetrics.MarkFirstPaint();
        _telemetry.RecordStartup(firstPaintMs, StartupMetrics.StartupCompleteMs);
        TryLogStartupPerf();
        _onMilestonesUpdated?.Invoke();
    }

    public void DetachAll()
    {
        if (_observers.Count == 0)
            return;
        ObserverEntry[] snapshot = _observers.ToArray();
        _observers.Clear();
        foreach (ObserverEntry entry in snapshot)
            entry.Unsubscribe();
    }

    private void HandleCustomRendered(object key)
    {
        if (_firstPaintRecorded || !ContainsKey(key))
            return;
        RecordFirstPaint();
    }

    private bool ContainsKey(object key)
    {
        for (int i = 0; i < _observers.Count; i++)
        {
            if (ReferenceEquals(_observers[i].Key, key))
                return true;
        }
        return false;
    }

    private void TryLogStartupPerf()
    {
        if (_perfLogged || !_firstPaintRecorded || !_startupCompleteRecorded)
            return;
        double? firstPaintMs = StartupMetrics.FirstPaintMs;
        double? completeMs = StartupMetrics.StartupCompleteMs;
        if (!firstPaintMs.HasValue || !completeMs.HasValue)
            return;
        _perfLogged = true;
        _log?.Invoke(string.Format(
            CultureInfo.InvariantCulture,
            "PERF[startup] firstPaintMs={0:F2} startupCompleteMs={1:F2}",
            firstPaintMs.Value,
            completeMs.Value));
    }
}

using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Single authority for "this hide was issued by TabDock" provenance.
///
/// Every intentional guest hide (tab switch, split suspension, split
/// replacement, container minimize, release-hide) funnels through
/// <see cref="WindowShepherdService"/>, which registers an expected-hide
/// operation here immediately after a visible-to-hidden native SW_HIDE is
/// issued. When the matching EVENT_OBJECT_HIDE is later dispatched to the UI
/// thread, <see cref="TryConsumeExpectedHide"/> proves the event belongs to
/// that TabDock operation and consumes it one-shot from a bounded per-HWND
/// FIFO queue. Only a hide with no matching expectation may be classified as
/// guest-initiated.
///
/// Expectations bind to the capture generation (the per-capture identity
/// token), never to the raw HWND alone: a recycled HWND resolves to a new
/// captured object with a new token, so neither the old window's stale
/// expectation nor the new window's genuine self-hide can be confused.
/// Timestamps correlate delivery but never establish identity by themselves;
/// an unreadable timestamp fails closed (the expectation is not consumed).
///
/// All methods must be called on the UI thread, like every other consumer of
/// WinEvent-derived state in this application.
/// </summary>
public sealed class GuestHideProvenance
{
    /// <summary>
    /// Delivery tolerance for a posted hide event relative to its
    /// registration. Generous by design — a coalesced dispatcher under load
    /// can delay delivery — but bounded so an expectation whose event was
    /// lost cannot suppress a much later genuine self-hide.
    /// </summary>
    public const int DefaultToleranceMilliseconds = 15_000;

    /// <summary>Bounded per-HWND FIFO capacity to prevent unbounded growth.</summary>
    public const int MaxQueuedPerHwnd = 16;

    private readonly Dictionary<IntPtr, Queue<ExpectedHide>> _expectedHides = new();
    private readonly int _toleranceMilliseconds;

    public GuestHideProvenance(int toleranceMilliseconds = DefaultToleranceMilliseconds)
    {
        _toleranceMilliseconds = toleranceMilliseconds > 0
            ? toleranceMilliseconds
            : DefaultToleranceMilliseconds;
    }

    private readonly record struct ExpectedHide(long CaptureToken, uint RegisteredAtEventTime, string Operation);

    /// <summary>
    /// Records that TabDock has just natively hidden this exact captured
    /// instance. Rapid sequential hides enqueue FIFO per HWND (bounded by
    /// <see cref="MaxQueuedPerHwnd"/>) while purging stale capture tokens and
    /// expired entries.
    /// </summary>
    public void RegisterExpectedHide(CapturedWindow window, string operation, uint eventTime)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.WindowIdentityToken == 0)
            return; // Nothing to bind the expectation to; fail closed at consumption.
        if (string.IsNullOrEmpty(operation))
            operation = "presentation-operation";

        if (!_expectedHides.TryGetValue(window.Hwnd, out Queue<ExpectedHide>? queue))
        {
            queue = new Queue<ExpectedHide>(4);
            _expectedHides[window.Hwnd] = queue;
        }
        else
        {
            PruneQueueForRegister(queue, window.WindowIdentityToken, eventTime);
        }

        while (queue.Count >= MaxQueuedPerHwnd)
            queue.Dequeue();

        queue.Enqueue(new ExpectedHide(window.WindowIdentityToken, eventTime, operation));
    }

    /// <summary>
    /// Consumes the oldest valid expected hide for <paramref name="hwnd"/> when
    /// it provably belongs to <paramref name="member"/>'s capture generation
    /// and arrived within the delivery tolerance. One-shot: each consumed
    /// expectation authorizes at most one hide classification.
    /// </summary>
    public bool TryConsumeExpectedHide(IntPtr hwnd, CapturedWindow member, uint eventTime, out string operation)
    {
        ArgumentNullException.ThrowIfNull(member);
        operation = string.Empty;
        if (eventTime == 0)
            return false;

        if (!_expectedHides.TryGetValue(hwnd, out Queue<ExpectedHide>? queue))
            return false;

        if (member.WindowIdentityToken == 0)
        {
            _expectedHides.Remove(hwnd);
            return false;
        }

        while (queue.Count > 0)
        {
            ExpectedHide expected = queue.Dequeue();
            if (expected.CaptureToken != member.WindowIdentityToken)
                continue;

            if (!IsWithinTolerance(expected.RegisteredAtEventTime, eventTime))
                continue;

            if (queue.Count == 0)
                _expectedHides.Remove(hwnd);

            operation = expected.Operation;
            return true;
        }

        _expectedHides.Remove(hwnd);
        return false;
    }

    /// <summary>
    /// Checks whether an event belongs to the current captured generation
    /// without consuming the expectation. The minimize lifecycle may arrive
    /// before the corresponding hide event; that event still needs the
    /// one-shot expectation so it can be classified and consumed normally.
    /// </summary>
    public bool MatchesExpectedHide(IntPtr hwnd, CapturedWindow member, uint eventTime)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.WindowIdentityToken == 0 || !_expectedHides.TryGetValue(hwnd, out Queue<ExpectedHide>? queue))
            return false;

        foreach (ExpectedHide expected in queue)
        {
            if (expected.CaptureToken == member.WindowIdentityToken
                && IsWithinTolerance(expected.RegisteredAtEventTime, eventTime))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True while at least one unconsumed expectation exists for this HWND.</summary>
    public bool HasExpectedHide(IntPtr hwnd)
        => _expectedHides.TryGetValue(hwnd, out Queue<ExpectedHide>? queue) && queue.Count > 0;

    /// <summary>Drops any expectation for this HWND (release/destroy hygiene).</summary>
    public void ForgetWindow(IntPtr hwnd) => _expectedHides.Remove(hwnd);

    /// <summary>Drops all expectations (container teardown).</summary>
    public void Clear() => _expectedHides.Clear();

    private void PruneQueueForRegister(Queue<ExpectedHide> queue, long currentToken, uint nowEventTime)
    {
        int count = queue.Count;
        for (int i = 0; i < count; i++)
        {
            ExpectedHide entry = queue.Dequeue();
            if (entry.CaptureToken != currentToken)
                continue;
            if (nowEventTime != 0 && entry.RegisteredAtEventTime != 0
                && !IsWithinTolerance(entry.RegisteredAtEventTime, nowEventTime))
                continue;
            queue.Enqueue(entry);
        }
    }

    private bool IsWithinTolerance(uint registeredAtEventTime, uint eventTime)
    {
        // USER32 supplies dwmsEventTime for real callbacks and both clocks are
        // system-uptime milliseconds, but a missing timestamp cannot prove
        // provenance: fail closed and let normal classification decide.
        if (eventTime == 0 || registeredAtEventTime == 0)
            return false;
        int delta = unchecked((int)(eventTime - registeredAtEventTime));
        return delta >= -_toleranceMilliseconds && delta <= _toleranceMilliseconds;
    }
}

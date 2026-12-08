using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Migrated from the former WinEventMonitorSelfTest (Wave 4): hook-install
/// failure unwinds every installed hook and fails closed, and the desktop
/// REORDER path drops uncaptured/stale dispatches while preserving the
/// callback/dispatch trace for captured members.
/// </summary>
public class WinEventMonitorTests
{
    [Fact]
    public void FailedHookInstall_UnwindsAllHooksAndFailsClosed()
    {
        string root = CreateRoot("TabDock-winevent-test-");
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            var api = new FakeApi(failOnHookInAttempt: 4);
            using var log = new LoggingService(root);
            using var monitor = new WinEventMonitor(_ => null, log, api);

            bool started = monitor.Start();

            Assert.False(started);
            Assert.False(monitor.IsRunning);
            Assert.True(api.SetCount >= 7, $"expected bounded retry attempts, set={api.SetCount}");
            Assert.True(api.UnhookCount >= 3, "every installed hook must be unhooked on unwind");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            DeleteRoot(root);
        }
    }

    [Fact]
    public void DesktopReorder_DropsUncapturedAndRejectsStaleDispatch()
    {
        string root = CreateRoot("TabDock-winevent-reorder-test-");
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            var context = new RecordingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var api = new EventApi();
            IntPtr desktop = new(0xD); // test-only sentinel, not a native HWND
            IntPtr foreground = new(0x9999);
            var members = new Dictionary<IntPtr, CapturedWindow?>();
            var memberA = new CapturedWindow { Hwnd = foreground };
            var memberB = new CapturedWindow { Hwnd = foreground };

            using var log = new LoggingService(root);
            using var monitor = new WinEventMonitor(
                hwnd => members.TryGetValue(hwnd, out CapturedWindow? member) ? member : null,
                log,
                api,
                () => desktop,
                () => foreground);

            int dispatched = 0;
            monitor.WindowZOrderChanged += (_, _) => dispatched++;
            Assert.True(monitor.Start());

            int callbackTraceCount = CountReorderTrace("callback", foreground);

            // Uncaptured: nothing is posted or traced.
            api.Raise(desktop, NativeMethods.EVENT_OBJECT_REORDER, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);
            bool uncapturedDropped = context.PostCount == 0
                && CountReorderTrace("callback", foreground) == callbackTraceCount;
            Assert.True(uncapturedDropped, "an uncaptured desktop reorder must produce no dispatch");

            // Captured: one post, one dispatch.
            members[foreground] = memberA;
            api.Raise(desktop, NativeMethods.EVENT_OBJECT_REORDER, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);
            Assert.Equal(1, context.PostCount);
            context.DispatchNext();
            Assert.Equal(1, dispatched);

            // Release the captured object before the queued UI hop.
            api.Raise(desktop, NativeMethods.EVENT_OBJECT_REORDER, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);
            members.Remove(foreground);
            context.DispatchNext();
            Assert.Equal(1, dispatched);

            // Recycle the same numeric HWND to a different CapturedWindow.
            members[foreground] = memberA;
            api.Raise(desktop, NativeMethods.EVENT_OBJECT_REORDER, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);
            members[foreground] = memberB;
            context.DispatchNext();
            Assert.Equal(1, dispatched);

            // The original object still resolves and dispatches normally.
            members[foreground] = memberA;
            api.Raise(desktop, NativeMethods.EVENT_OBJECT_REORDER, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);
            context.DispatchNext();

            bool relevantTracePreserved = CountReorderTrace("callback", foreground) >= callbackTraceCount + 3
                && CountReorderTrace("dispatch", foreground) >= 2;
            Assert.True(relevantTracePreserved, "callback/dispatch trace for the captured member must be retained");
            Assert.Equal(2, dispatched);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            DeleteRoot(root);
        }
    }

    [Fact]
    public void NonReorderChildEvent_FastRejectsBeforeGetDesktopWindow()
    {
        string root = CreateRoot("TabDock-winevent-fastreject-test-");
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            var context = new RecordingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var api = new EventApi();
            int desktopWindowCalls = 0;

            using var log = new LoggingService(root);
            using var monitor = new WinEventMonitor(
                _ => null,
                log,
                api,
                () => { desktopWindowCalls++; return new IntPtr(0xD); },
                () => IntPtr.Zero);

            Assert.True(monitor.Start());

            api.Raise(new IntPtr(0x1234), NativeMethods.EVENT_OBJECT_NAMECHANGE, idObject: -4, idChild: 1);
            api.Raise(new IntPtr(0x1234), NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, idObject: 0, idChild: 2);

            Assert.Equal(0, desktopWindowCalls);
            Assert.Equal(0, context.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            DeleteRoot(root);
        }
    }

    [Fact]
    public void RepresentativeStorm_MeasuresAdmissionAndDispatchRevalidationSeparately()
    {
        string root = CreateRoot("TabDock-winevent-metrics-test-");
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            var context = new RecordingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var api = new EventApi();
            IntPtr desktop = new(0xD);
            IntPtr foreground = new(0x9999);
            var member = new CapturedWindow { Hwnd = foreground };
            var members = new Dictionary<IntPtr, CapturedWindow?> { [foreground] = member };

            using var log = new LoggingService(root);
            using var monitor = new WinEventMonitor(
                hwnd => members.TryGetValue(hwnd, out CapturedWindow? value) ? value : null,
                log,
                api,
                () => desktop,
                () => foreground);
            Assert.True(monitor.Start());

            for (int i = 0; i < 20; i++)
                api.Raise(foreground, NativeMethods.EVENT_SYSTEM_FOREGROUND, 0, 0);
            for (int i = 0; i < 20; i++)
                context.DispatchNext();

            // Child-object notifications are rejected before a membership
            // probe: they are irrelevant to the top-level lifecycle policy.
            for (int i = 0; i < 10; i++)
                api.Raise(foreground, NativeMethods.EVENT_OBJECT_NAMECHANGE, NativeMethods.OBJID_CLIENT, NativeMethods.CHILDID_SELF);

            WinEventMetrics metrics = monitor.Metrics;
            Assert.Equal(30, metrics.CallbacksReceived);
            Assert.Equal(20, metrics.MembershipProbes);
            Assert.Equal(20, metrics.DispatchMembershipProbes);
            Assert.Equal(20, metrics.Posts);
            Assert.Equal(20, metrics.LifecycleCallbacks);
            Assert.True(metrics.IrrelevantRejected >= 10);
            Assert.Equal(0, metrics.StaleDispatches);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData(NativeMethods.EVENT_OBJECT_DESTROY)]
    [InlineData(NativeMethods.EVENT_OBJECT_NAMECHANGE)]
    [InlineData(NativeMethods.EVENT_SYSTEM_FOREGROUND)]
    public void Restart_RejectsQueuedEventsFromTheStoppedHookLifetime(uint eventType)
    {
        string root = CreateRoot("TabDock-winevent-restart-");
        SynchronizationContext? previous = SynchronizationContext.Current;
        try
        {
            var context = new RecordingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            var api = new EventApi();
            var member = new CapturedWindow { Hwnd = new IntPtr(0x9999) };
            using var log = new LoggingService(root);
            using var monitor = new WinEventMonitor(_ => member, log, api, () => new IntPtr(0xD), () => member.Hwnd);
            int dispatched = 0;
            monitor.WindowDestroyed += (_, _) => dispatched++;
            monitor.WindowNameChanged += (_, _) => dispatched++;
            monitor.WindowForegroundChanged += (_, _) => dispatched++;
            Assert.True(monitor.Start());
            api.Raise(member.Hwnd, eventType, 0, 0);
            monitor.Stop();
            Assert.True(monitor.Start());
            context.DispatchNext();
            Assert.Equal(0, dispatched);

            api.Raise(member.Hwnd, eventType, 0, 0);
            context.DispatchNext();
            Assert.Equal(1, dispatched);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            DeleteRoot(root);
        }
    }

    private static string CreateRoot(string prefix)
    {
        string root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch { }
    }

    private static int CountReorderTrace(string phase, IntPtr hwnd)
        => DiagnosticRuntime.Trace.Snapshot().Count(eventRecord =>
            eventRecord.Kind == "EVENT_OBJECT_REORDER." + phase
            && eventRecord.GuestHwnd == hwnd.ToInt64());

    private sealed class RecordingContext : SynchronizationContext
    {
        private readonly Queue<Action> _pending = new();

        public int PostCount { get; private set; }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            PostCount++;
            _pending.Enqueue(() => callback(state));
        }

        public void DispatchNext()
        {
            if (_pending.Count == 0)
                throw new InvalidOperationException("Expected a posted WinEvent dispatch.");
            _pending.Dequeue()();
        }
    }

    private sealed class EventApi : IWinEventHookApi
    {
        private NativeMethods.WinEventProc? _callback;
        private int _nextHook;

        public IntPtr Set(uint eventMin, uint eventMax, NativeMethods.WinEventProc callback, uint flags)
        {
            _callback = callback;
            return new IntPtr(++_nextHook);
        }

        public bool Unhook(IntPtr hook) => true;

        public void Raise(IntPtr hwnd, uint eventType, int idObject, int idChild)
            => _callback?.Invoke(IntPtr.Zero, eventType, hwnd, idObject, idChild, 0, 1);
    }

    private sealed class FakeApi : IWinEventHookApi
    {
        private readonly int _failOnHookInAttempt;
        private int _hookInAttempt;

        public FakeApi(int failOnHookInAttempt)
        {
            _failOnHookInAttempt = failOnHookInAttempt;
        }

        public int SetCount { get; private set; }
        public int UnhookCount { get; private set; }

        public IntPtr Set(uint eventMin, uint eventMax, NativeMethods.WinEventProc callback, uint flags)
        {
            SetCount++;
            _hookInAttempt++;
            if (_hookInAttempt == 8)
                _hookInAttempt = 0;
            return _hookInAttempt == _failOnHookInAttempt
                ? IntPtr.Zero
                : new IntPtr(SetCount);
        }

        public bool Unhook(IntPtr hook)
        {
            UnhookCount++;
            return true;
        }
    }
}





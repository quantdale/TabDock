using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using TabDock.Models;
using TabDock.Services;
using Xunit;
using Xunit.Abstractions;

namespace TabDock.UnitTests;

public sealed class CrashWatchdogTests
{
    private const string GuestWindowClassName = "TabDockWatchdogTestGuestClass";
    private static readonly TimeSpan InfrastructureTimeout = TimeSpan.FromSeconds(30);
    private static readonly object s_windowClassLock = new();
    private static bool s_windowClassRegistered;
    private static readonly NativeMethods.WndProc s_guestWndProc = GuestWndProc;
    private static readonly ConcurrentDictionary<IntPtr, Action<IntPtr>> s_showWindowHandlers = new();

    private readonly ITestOutputHelper _output;

    public CrashWatchdogTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static void EnsureGuestWindowClassRegistered(IntPtr hInstance)
    {
        lock (s_windowClassLock)
        {
            if (s_windowClassRegistered)
                return;

            var wc = new NativeMethods.WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_guestWndProc),
                hInstance = hInstance,
                lpszClassName = GuestWindowClassName,
            };

            ushort atom = NativeMethods.RegisterClassEx(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != NativeMethods.ERROR_CLASS_ALREADY_EXISTS)
                    throw new InvalidOperationException($"RegisterClassEx failed: {NativeMethods.FormatLastError()}");
            }

            s_windowClassRegistered = true;
        }
    }

    private static IntPtr GuestWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
    {
        if (uMsg == NativeMethods.WM_SHOWWINDOW
            && s_showWindowHandlers.TryGetValue(hWnd, out Action<IntPtr>? handler))
        {
            handler(wParam);
        }

        return NativeMethods.DefWindowProc(hWnd, uMsg, wParam, lParam);
    }
    [Fact]
    public void DiagnosticCommandLine_ParsesWatchdogArgumentsAndStartTicks()
    {
        bool parsed = DiagnosticCommandLine.TryParse(
            ["--watchdog", "12345", @"C:\temp\hidden-windows.json", "639000000000000000"],
            out DiagnosticCommandRequest request,
            out string? error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.Equal(DiagnosticCommandKind.Watchdog, request.Kind);
        Assert.Equal(12345u, request.WatchdogHostPid);
        Assert.Equal(@"C:\temp\hidden-windows.json", request.WatchdogJournalPath);
        Assert.Equal(639000000000000000L, request.WatchdogHostStartTicks);
    }

    [Theory]
    [InlineData("--watchdog")]
    [InlineData("--watchdog", "0", @"C:\temp\hidden-windows.json")]
    [InlineData("--watchdog", "notapid", @"C:\temp\hidden-windows.json")]
    [InlineData("--watchdog", "123", "")]
    public void DiagnosticCommandLine_RejectsMalformedWatchdogArguments(params string[] args)
    {
        bool parsed = DiagnosticCommandLine.TryParse(args, out _, out string? error);
        Assert.True(parsed);
        Assert.NotNull(error);
    }

    [Fact]
    public void Watchdog_CleanExitEmptyJournal_ExitsZeroWithoutCreatingLogs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock-watchdog-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string journalPath = Path.Combine(tempDir, "hidden-windows.json");
            var cleanJournal = new HiddenWindowJournalFile
            {
                Version = HiddenWindowJournalFile.CurrentVersion,
                Entries = new List<HiddenWindowEntry>(),
                SourceInstanceId = Guid.NewGuid().ToString("N"),
            };
            File.WriteAllText(journalPath, JsonSerializer.Serialize(cleanJournal, TabDockJsonContext.Default.HiddenWindowJournalFile));

            // Use a non-existent PID so WaitForHostExit returns immediately.
            int rc = CrashWatchdogService.RunWatchdog(
                hostPid: uint.MaxValue - 1,
                journalPath: journalPath,
                expectedHostStartTicks: 0,
                acquireMutationLease: false);

            Assert.Equal(0, rc);
            Assert.False(Directory.Exists(Path.Combine(tempDir, "logs")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<(bool Completed, T? Value)> TryAwaitAsync<T>(Task<T> task, TimeSpan timeout)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (ReferenceEquals(completed, task))
            return (true, await task.ConfigureAwait(false));
        return (false, default);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Watchdog_KilledHostProcess_RestoresHiddenNativeWindowUnder500Ms()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock-watchdog-kill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        // Spawn a real dummy host process (ping.exe directly, no shell wrapper)
        // that stays alive until we force-kill it (simulating taskkill /F).
        using var dummyHost = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;

        long captureToken = 0x5150_7777;
        var readyTcs = new TaskCompletionSource<(Dispatcher Dispatcher, DispatcherFrame Frame)?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pumpStartedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchdogDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        string phase = "thread-start";
        Exception? staError = null;
        Exception? watchdogError = null;
        Dispatcher? capturedDispatcher = null;
        DispatcherFrame? capturedFrame = null;
        int watchdogRc = -1;
        bool visibleAfterRescue = false;
        long killStartTimestamp = 0;
        long showWindowMs = -1;
        long totalWatchdogMs = -1;

        try
        {
            uint hostPid = (uint)dummyHost.Id;
            long hostStartTicks = NativeMethods.GetProcessStartTimeUtcTicks(hostPid);
            string journalPath = Path.Combine(tempDir, "hidden-windows.json");

            // Create and hide a real Win32 top-level window on a background STA thread
            // (raw CreateWindowEx avoids cold WPF HwndSource/MIL init under parallel load)
            // and enter the Dispatcher message pump BEFORE killing the host so
            // SetWindowPlacement and ShowWindowAsync are serviced immediately.
            var staThread = new Thread(() =>
            {
                IntPtr guestHwnd = IntPtr.Zero;
                Dispatcher? staDispatcher = null;
                try
                {
                    Volatile.Write(ref phase, "hwnd-create");
                    IntPtr hInstance = NativeMethods.GetModuleHandle(null);
                    EnsureGuestWindowClassRegistered(hInstance);

                    guestHwnd = NativeMethods.CreateWindowEx(
                        0,
                        GuestWindowClassName,
                        "TabDockWatchdogTestGuest",
                        NativeMethods.WS_OVERLAPPEDWINDOW,
                        -3200,
                        -3200,
                        220,
                        140,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        hInstance,
                        IntPtr.Zero);
                    if (guestHwnd == IntPtr.Zero)
                        throw new InvalidOperationException($"CreateWindowEx failed: {NativeMethods.FormatLastError()}");

                    s_showWindowHandlers[guestHwnd] = wParam =>
                    {
                        if (wParam == IntPtr.Zero)
                            return;
                        long startTs = Volatile.Read(ref killStartTimestamp);
                        if (startTs == 0)
                            return;
                        long ms = (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds;
                        Interlocked.CompareExchange(ref showWindowMs, ms, -1);
                    };

                    uint guestTid = NativeMethods.GetWindowThreadProcessId(guestHwnd, out uint guestPid);
                    string className = NativeMethods.GetClassNameString(guestHwnd) ?? string.Empty;
                    string exePath = NativeMethods.GetProcessImagePath(guestPid) ?? Environment.ProcessPath ?? string.Empty;
                    long processStartTicks = NativeMethods.GetProcessStartTimeUtcTicks(guestPid);

                    Assert.True(NativeMethods.SetProp(guestHwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName, new IntPtr(captureToken)));
                    NativeMethods.ShowWindow(guestHwnd, NativeMethods.SW_HIDE);
                    Assert.False(NativeMethods.IsWindowVisible(guestHwnd));

                    Volatile.Write(ref phase, "journal-write");
                    var placement = new NativeMethods.WINDOWPLACEMENT
                    {
                        length = (uint)Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
                        showCmd = NativeMethods.SW_SHOWNOACTIVATE,
                        rcNormalPosition = new NativeMethods.RECT { left = -3200, top = -3200, right = -2980, bottom = -3060 },
                    };

                    var journal = new HiddenWindowJournalFile
                    {
                        Version = HiddenWindowJournalFile.CurrentVersion,
                        SourceInstanceId = Guid.NewGuid().ToString("N"),
                        Entries = new List<HiddenWindowEntry>
                        {
                            new()
                            {
                                Hwnd = guestHwnd.ToInt64(),
                                Pid = guestPid,
                                WindowThreadId = guestTid,
                                WindowIdentityToken = captureToken,
                                ExePath = exePath,
                                ClassName = className,
                                ProcessStartTimeUtcTicks = processStartTicks,
                                OriginallyVisible = true,
                                HasOriginalPlacement = true,
                                OriginalShowCommand = NativeMethods.SW_SHOWNOACTIVATE,
                                OriginalNormalLeft = placement.rcNormalPosition.left,
                                OriginalNormalTop = placement.rcNormalPosition.top,
                                OriginalNormalRight = placement.rcNormalPosition.right,
                                OriginalNormalBottom = placement.rcNormalPosition.bottom,
                            },
                        },
                    };
                    File.WriteAllText(journalPath, JsonSerializer.Serialize(journal, TabDockJsonContext.Default.HiddenWindowJournalFile));

                    staDispatcher = Dispatcher.CurrentDispatcher;
                    var staFrame = new DispatcherFrame();
                    Volatile.Write(ref capturedDispatcher, staDispatcher);
                    Volatile.Write(ref capturedFrame, staFrame);
                    Volatile.Write(ref phase, "pump-start");
                    readyTcs.TrySetResult((staDispatcher, staFrame));

                    // Signal pumpStartedTcs from inside the live Dispatcher frame so the
                    // test thread never kills the host before the message loop is pumping.
                    _ = staDispatcher.BeginInvoke(
                        DispatcherPriority.Send,
                        () => pumpStartedTcs.TrySetResult(true));

                    Dispatcher.PushFrame(staFrame);

                    visibleAfterRescue = NativeMethods.IsWindowVisible(guestHwnd);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref staError, ex);
                    readyTcs.TrySetResult(null);
                    pumpStartedTcs.TrySetResult(false);
                }
                finally
                {
                    if (guestHwnd != IntPtr.Zero)
                    {
                        s_showWindowHandlers.TryRemove(guestHwnd, out _);
                        NativeMethods.RemoveProp(guestHwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName);
                        NativeMethods.ShowWindow(guestHwnd, NativeMethods.SW_HIDE);
                        NativeMethods.DestroyWindow(guestHwnd);
                    }

                    if (staDispatcher != null && !staDispatcher.HasShutdownStarted)
                    {
                        try { staDispatcher.InvokeShutdown(); } catch { }
                    }

                    doneTcs.TrySetResult(true);
                }
            })
            {
                IsBackground = true,
                Name = "TabDock-WatchdogTestGuest",
            };
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            (bool readyCompleted, (Dispatcher Dispatcher, DispatcherFrame Frame)? staContext) = await TryAwaitAsync(readyTcs.Task, InfrastructureTimeout);
            Assert.True(
                readyCompleted,
                $"STA guest setup timed out after {InfrastructureTimeout.TotalSeconds:0}s (phase='{Volatile.Read(ref phase)}', staError={Volatile.Read(ref staError)}).");
            Assert.Null(Volatile.Read(ref staError));
            Assert.NotNull(staContext);
            Dispatcher staDispatcher = staContext.Value.Dispatcher;
            DispatcherFrame frame = staContext.Value.Frame;

            (bool pumpCompleted, bool pumpStarted) = await TryAwaitAsync(pumpStartedTcs.Task, InfrastructureTimeout);
            Assert.True(
                pumpCompleted && pumpStarted,
                $"STA message pump failed to start after {InfrastructureTimeout.TotalSeconds:0}s (phase='{Volatile.Read(ref phase)}', staError={Volatile.Read(ref staError)}).");

            // Warm up JSON deserializer before arming/timing so cold JIT under parallel
            // xUnit doesn't mask true WaitForSingleObject -> ShowWindowAsync latency.
            _ = CrashWatchdogService.HasPendingJournalWork(journalPath);

            Volatile.Write(ref phase, "watchdog-arm");
            var watchdogThread = new Thread(() =>
            {
                try
                {
                    watchdogRc = CrashWatchdogService.RunWatchdog(
                        hostPid,
                        journalPath,
                        hostStartTicks,
                        acquireMutationLease: false,
                        onArmed: () => armedTcs.TrySetResult(true));
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref watchdogError, ex);
                    armedTcs.TrySetResult(false);
                }
                finally
                {
                    long startTs = Volatile.Read(ref killStartTimestamp);
                    if (startTs != 0)
                        Volatile.Write(ref totalWatchdogMs, (long)Stopwatch.GetElapsedTime(startTs).TotalMilliseconds);

                    try
                    {
                        if (!staDispatcher.HasShutdownStarted)
                            _ = staDispatcher.BeginInvoke(DispatcherPriority.Send, () => frame.Continue = false);
                    }
                    catch
                    {
                    }

                    watchdogDoneTcs.TrySetResult(true);
                }
            })
            {
                IsBackground = true,
                Name = "TabDock-WatchdogTest",
            };
            watchdogThread.Start();

            (bool armedCompleted, bool armed) = await TryAwaitAsync(armedTcs.Task, InfrastructureTimeout);
            Assert.True(
                armedCompleted && armed,
                $"Watchdog failed to arm WaitForSingleObject after {InfrastructureTimeout.TotalSeconds:0}s (phase='{Volatile.Read(ref phase)}', watchdogError={Volatile.Read(ref watchdogError)}).");

            Volatile.Write(ref phase, "host-kill");
            Assert.False(dummyHost.HasExited, "Dummy host should still be alive before kill");
            Volatile.Write(ref killStartTimestamp, Stopwatch.GetTimestamp());
            dummyHost.Kill();

            Volatile.Write(ref phase, "pump");
            (bool watchdogExited, _) = await TryAwaitAsync(watchdogDoneTcs.Task, InfrastructureTimeout);
            Assert.True(
                watchdogExited,
                $"Watchdog thread did not exit after {InfrastructureTimeout.TotalSeconds:0}s (phase='{Volatile.Read(ref phase)}', watchdogError={Volatile.Read(ref watchdogError)}, staError={Volatile.Read(ref staError)}).");
            (bool staExited, _) = await TryAwaitAsync(doneTcs.Task, InfrastructureTimeout);
            Assert.True(
                staExited,
                $"STA guest teardown timed out after {InfrastructureTimeout.TotalSeconds:0}s (phase='{Volatile.Read(ref phase)}', staError={Volatile.Read(ref staError)}).");

            Assert.Null(Volatile.Read(ref watchdogError));
            Assert.Null(Volatile.Read(ref staError));
            Assert.Equal(0, watchdogRc);

            long measuredShowMs = Volatile.Read(ref showWindowMs);
            long measuredTotalMs = Volatile.Read(ref totalWatchdogMs);
            long elapsedMs = measuredShowMs >= 0 ? measuredShowMs : measuredTotalMs;
            _output.WriteLine($"CrashWatchdog recovery: showWindowMs={measuredShowMs}, totalWatchdogMs={measuredTotalMs}, elapsedMs={elapsedMs}");

            Assert.True(visibleAfterRescue, "Hidden guest window was not restored by watchdog after host kill");
            Assert.True(elapsedMs >= 0 && elapsedMs < 500, $"Watchdog recovery took {elapsedMs} ms (showWindowMs={measuredShowMs}, totalWatchdogMs={measuredTotalMs}; expected < 500 ms)");
            Assert.False(File.Exists(journalPath), "Journal should be cleared after rescuing all entries");
        }
        finally
        {
            try
            {
                Dispatcher? dispatcher = Volatile.Read(ref capturedDispatcher);
                DispatcherFrame? staFrame = Volatile.Read(ref capturedFrame);
                if (dispatcher != null && staFrame != null && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(DispatcherPriority.Send, () => staFrame.Continue = false);
            }
            catch { }
            try { if (!dummyHost.HasExited) dummyHost.Kill(entireProcessTree: true); } catch { }
            try { _ = await TryAwaitAsync(doneTcs.Task, TimeSpan.FromSeconds(5)); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}

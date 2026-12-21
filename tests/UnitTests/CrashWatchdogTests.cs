using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class CrashWatchdogTests
{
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

    [Fact]
    [Trait("Category", "Slow")]
    public void Watchdog_KilledHostProcess_RestoresHiddenNativeWindowUnder500Ms()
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

        IntPtr guestHwnd = IntPtr.Zero;
        HwndSource? guestSource = null;
        long captureToken = 0x5150_7777;
        long elapsedMs = -1;
        bool visibleAfterRescue = false;

        try
        {
            uint hostPid = (uint)dummyHost.Id;
            long hostStartTicks = NativeMethods.GetProcessStartTimeUtcTicks(hostPid);
            string journalPath = Path.Combine(tempDir, "hidden-windows.json");

            // Create and hide a real Win32 top-level window on an STA thread so its message pump
            // can process ShowWindowAsync cleanly while the watchdog runs on a background thread.
            using var ready = new ManualResetEventSlim(false);
            using var done = new ManualResetEventSlim(false);
            Exception? staError = null;
            uint guestTid = 0;

            var staThread = new Thread(() =>
            {
                try
                {
                    var parms = new HwndSourceParameters("TabDockWatchdogTestGuest")
                    {
                        Width = 220,
                        Height = 140,
                        PositionX = -3200,
                        PositionY = -3200,
                        WindowStyle = unchecked((int)NativeMethods.WS_OVERLAPPEDWINDOW),
                    };
                    guestSource = new HwndSource(parms);
                    guestHwnd = guestSource.Handle;
                    guestTid = NativeMethods.GetWindowThreadProcessId(guestHwnd, out uint guestPid);
                    string className = NativeMethods.GetClassNameString(guestHwnd) ?? string.Empty;
                    string exePath = NativeMethods.GetProcessImagePath(guestPid) ?? Environment.ProcessPath ?? string.Empty;
                    long processStartTicks = NativeMethods.GetProcessStartTimeUtcTicks(guestPid);

                    Assert.True(NativeMethods.SetProp(guestHwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName, new IntPtr(captureToken)));
                    NativeMethods.ShowWindow(guestHwnd, NativeMethods.SW_HIDE);
                    Assert.False(NativeMethods.IsWindowVisible(guestHwnd));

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

                    ready.Set();

                    // Pump messages so ShowWindowAsync & SetWindowPlacement process immediately.
                    // Measure the exact kernel WM_SHOWWINDOW delivery latency after host kill.
                    var sw = new Stopwatch();
                    long showWindowMs = -1;
                    guestSource.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                    {
                        const int WM_SHOWWINDOW = 0x0018;
                        if (msg == WM_SHOWWINDOW && wParam != IntPtr.Zero && sw.IsRunning && showWindowMs < 0)
                            showWindowMs = sw.ElapsedMilliseconds;
                        return IntPtr.Zero;
                    });

                    var frame = new System.Windows.Threading.DispatcherFrame();
                    int watchdogRc = -1;
                    Exception? watchdogError = null;
                    using var watchdogStarted = new ManualResetEventSlim(false);
                    var watchdogThread = new Thread(() =>
                    {
                        try
                        {
                            watchdogStarted.Set();
                            watchdogRc = CrashWatchdogService.RunWatchdog(
                                hostPid,
                                journalPath,
                                hostStartTicks,
                                acquireMutationLease: false);
                        }
                        catch (Exception ex)
                        {
                            watchdogError = ex;
                        }
                        finally
                        {
                            frame.Continue = false;
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "TabDock-WatchdogTest",
                    };
                    watchdogThread.Start();
                    Assert.True(watchdogStarted.Wait(TimeSpan.FromSeconds(5)), "Watchdog thread failed to start");

                    // Warm up JSON deserializer before timing so cold JIT under parallel xUnit
                    // doesn't mask true WaitForSingleObject -> ShowWindowAsync latency.
                    _ = CrashWatchdogService.HasPendingJournalWork(journalPath);

                    // Give WaitForSingleObject a moment to arm, verify host is still alive, then hard-kill!
                    Thread.Sleep(60);
                    Assert.False(dummyHost.HasExited, "Dummy host should still be alive before kill");
                    sw.Start();
                    dummyHost.Kill();

                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    Assert.True(watchdogThread.Join(TimeSpan.FromSeconds(5)), "Watchdog thread did not exit");
                    Assert.Null(watchdogError);
                    int rc = watchdogRc;
                    sw.Stop();
                    elapsedMs = showWindowMs >= 0 ? showWindowMs : sw.ElapsedMilliseconds;
                    visibleAfterRescue = NativeMethods.IsWindowVisible(guestHwnd);
                    Assert.Equal(0, rc);
                }
                catch (Exception ex)
                {
                    staError = ex;
                    ready.Set();
                }
                finally
                {
                    if (guestHwnd != IntPtr.Zero)
                    {
                        NativeMethods.RemoveProp(guestHwnd, NativeWindowIdentityApi.CaptureIdentityPropertyName);
                        NativeMethods.ShowWindow(guestHwnd, NativeMethods.SW_HIDE);
                    }
                    guestSource?.Dispose();
                    done.Set();
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)), "STA guest setup timed out");
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)), "Watchdog recovery timed out");
            Assert.Null(staError);
            Assert.True(visibleAfterRescue, "Hidden guest window was not restored by watchdog after host kill");
            Assert.True(elapsedMs >= 0 && elapsedMs < 500, $"Watchdog recovery took {elapsedMs} ms (expected < 500 ms)");
            Assert.False(File.Exists(journalPath), "Journal should be cleared after rescuing all entries");
        }
        finally
        {
            try { if (!dummyHost.HasExited) dummyHost.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}

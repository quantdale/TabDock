using System;
using System.IO;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class LocalRebootHardeningTests
{
    [Theory]
    [InlineData("--rescue")]
    [InlineData("--recover")]
    [InlineData("--RESCUE")]
    public void DiagnosticCommandLine_ParsesRescueAndRecoverFlags(string flag)
    {
        bool parsed = DiagnosticCommandLine.TryParse([flag], out DiagnosticCommandRequest request, out string? error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.Equal(DiagnosticCommandKind.Rescue, request.Kind);
    }

    [Fact]
    public void DiagnosticCommandLine_RescueRejectsOutputFlag()
    {
        bool parsed = DiagnosticCommandLine.TryParse(["--rescue", "--output", "out.txt"], out _, out string? error);

        Assert.True(parsed);
        Assert.NotNull(error);
        Assert.Contains("--output", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PendingRecoveryAttention_FlagsQuarantinedCorruptJournals()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock-corrupt-attention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            PendingRecoveryAttention clean = PendingRecoveryService.GetLauncherAttention(tempDir);
            Assert.False(clean.HasAttention);
            Assert.Equal(0, clean.QuarantinedCorruptJournalCount);

            File.WriteAllText(Path.Combine(tempDir, "hidden-windows.json.corrupt.20261219010000000"), "{broken");

            PendingRecoveryAttention attention = PendingRecoveryService.GetLauncherAttention(tempDir);
            Assert.True(attention.HasAttention);
            Assert.Equal(1, attention.QuarantinedCorruptJournalCount);
            Assert.Contains("corrupt recovery journal", attention.SummaryText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(400, 144u, 96u, 600)]
    [InlineData(400, 96u, 144u, 267)]
    [InlineData(400, 120u, 120u, 400)]
    [InlineData(0, 144u, 96u, 0)]
    public void ScaleRatioPhysical_ScalesSystemAwareMinTrackAcrossHeterogeneousMonitors(
        int value,
        uint targetDpi,
        uint sourceDpi,
        int expected)
    {
        int actual = WindowShepherdService.ScaleRatioPhysical(value, targetDpi, sourceDpi);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HotkeyDefaults_IncludeDailyDriverActionsWithoutInternalConflicts()
    {
        var defaults = HotkeyRegistrationPolicy.CreateDefaultBindings();
        Assert.True(defaults.ContainsKey(HotkeyAction.DockActiveWindow));
        Assert.True(defaults.ContainsKey(HotkeyAction.QuickSwitcher));
        Assert.True(defaults.ContainsKey(HotkeyAction.EmergencyReleaseAll));

        var results = HotkeyRegistrationPolicy.ValidateBindings(defaults, out bool hasConflict);
        Assert.False(hasConflict);
        Assert.Empty(results);
    }

    [Fact]
    public void HotkeyService_RegistersAndDispatchesAllNewDailyDriverActions()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TabDock-hotkey-daily-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var log = new LoggingService(tempDir);
            var api = new RecordingHotkeyApi();
            using var service = new HotkeyService(log, api, new IntPtr(0xCAFE));

            bool dockFired = false;
            bool switcherFired = false;
            bool rescueFired = false;
            service.DockActiveWindowHotkeyPressed += (_, _) => dockFired = true;
            service.QuickSwitcherHotkeyPressed += (_, _) => switcherFired = true;
            service.EmergencyReleaseHotkeyPressed += (_, _) => rescueFired = true;

            service.Register();

            Assert.Equal(HotkeyRegistrationStatus.Registered, service.BindingResults[HotkeyAction.DockActiveWindow].Status);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.BindingResults[HotkeyAction.QuickSwitcher].Status);
            Assert.Equal(HotkeyRegistrationStatus.Registered, service.BindingResults[HotkeyAction.EmergencyReleaseAll].Status);

            Assert.True(service.DispatchHotkeyForTest(HotkeyAction.DockActiveWindow));
            Assert.True(service.DispatchHotkeyForTest(HotkeyAction.QuickSwitcher));
            Assert.True(service.DispatchHotkeyForTest(HotkeyAction.EmergencyReleaseAll));
            Assert.True(dockFired);
            Assert.True(switcherFired);
            Assert.True(rescueFired);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class RecordingHotkeyApi : IHotkeyNativeApi
    {
        public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int lastWin32Error, out string formattedError)
        {
            lastWin32Error = 0;
            formattedError = string.Empty;
            return true;
        }

        public bool UnregisterHotKey(IntPtr hWnd, int id) => true;
    }

    [Fact]
    public void ApplyInvisibleBorderInsets_ExpandsOuterRectAndClampsExtremes()
    {
        var visibleTarget = new NativeMethods.RECT { left = 100, top = 50, right = 900, bottom = 650 };
        var win11Insets = new NativeMethods.RECT { left = 7, top = 0, right = 7, bottom = 7 };

        NativeMethods.RECT compensated = WindowShepherdService.ApplyInvisibleBorderInsets(visibleTarget, win11Insets);
        Assert.Equal(93, compensated.left);
        Assert.Equal(50, compensated.top);
        Assert.Equal(907, compensated.right);
        Assert.Equal(657, compensated.bottom);

        var extremeInsets = new NativeMethods.RECT { left = -10, top = 999, right = 100, bottom = -5 };
        NativeMethods.RECT clamped = WindowShepherdService.ApplyInvisibleBorderInsets(visibleTarget, extremeInsets);
        Assert.Equal(100, clamped.left);
        Assert.Equal(18, clamped.top);
        Assert.Equal(932, clamped.right);
        Assert.Equal(650, clamped.bottom);
    }

    [Fact]
    public void GuestPreviewSnapshot_RejectsPureBlackAndTransparentFrames_AcceptsRenderedContent()
    {
        const int w = 32, h = 32, stride = w * 4;

        // Pure black opaque frame (R=G=B=0, A=255) -> rejected
        byte[] pureBlack = new byte[stride * h];
        for (int i = 3; i < pureBlack.Length; i += 4)
            pureBlack[i] = 255;
        Assert.True(GuestPreviewSnapshotService.IsFrameBlankOrPureBlack(pureBlack, w, h, stride));

        // Fully transparent frame (R=G=B=255, A=0) -> rejected
        byte[] transparent = new byte[stride * h];
        for (int i = 0; i < transparent.Length; i += 4)
        {
            transparent[i] = 255;
            transparent[i + 1] = 255;
            transparent[i + 2] = 255;
            transparent[i + 3] = 0;
        }
        Assert.True(GuestPreviewSnapshotService.IsFrameBlankOrPureBlack(transparent, w, h, stride));

        // Non-blank rendered frame -> accepted
        byte[] rendered = new byte[stride * h];
        for (int i = 0; i < rendered.Length; i += 4)
        {
            rendered[i] = 48;
            rendered[i + 1] = 36;
            rendered[i + 2] = 24;
            rendered[i + 3] = 255;
        }
        Assert.False(GuestPreviewSnapshotService.IsFrameBlankOrPureBlack(rendered, w, h, stride));
    }

    [Fact]
    public void CapturePickerWindowInfo_ElevatedBlockedRow_CannotBeSelectedAndShowsBadge()
    {
        var elevated = new TabDock.ViewModels.CapturePickerViewModel.WindowInfo(
            new IntPtr(0x9999),
            999,
            "ConsoleWindowClass",
            "Administrator: Command Prompt",
            @"C:\Windows\System32\cmd.exe",
            isElevatedBlocked: true);

        Assert.True(elevated.IsElevatedBlocked);
        Assert.False(elevated.IsCapturable);
        Assert.Equal("Admin (Elevated)", elevated.ElevatedBadgeText);

        elevated.IsSelected = true;
        Assert.False(elevated.IsSelected);
    }

    [Fact]
    public void CapturePickerWindowInfo_ExposesProcessDisplayNameFromFullExePath()
    {
        var info = new TabDock.ViewModels.CapturePickerViewModel.WindowInfo(
            new IntPtr(0x1234),
            42,
            "Chrome_WidgetWin_1",
            "GitHub - Code",
            @"C:\Users\someone\AppData\Local\Programs\Microsoft VS Code\Code.exe");

        Assert.Equal("Code.exe", info.ProcessDisplayName);
        Assert.Equal(@"C:\Users\someone\AppData\Local\Programs\Microsoft VS Code\Code.exe", info.ExePath);
    }

    [Fact]
    public void StartupOptions_Parse_RecognizesTrayAndMinimizedFlags()
    {
        Assert.False(StartupOptions.Parse(null).StartMinimizedToTray);
        Assert.False(StartupOptions.Parse(Array.Empty<string>()).StartMinimizedToTray);
        Assert.False(StartupOptions.Parse(new[] { "--unknown" }).StartMinimizedToTray);
        Assert.True(StartupOptions.Parse(new[] { "--tray" }).StartMinimizedToTray);
        Assert.True(StartupOptions.Parse(new[] { "--TRAY" }).StartMinimizedToTray);
        Assert.True(StartupOptions.Parse(new[] { "--minimized" }).StartMinimizedToTray);
        Assert.True(StartupOptions.Parse(new[] { "foo", "--Minimized" }).StartMinimizedToTray);
    }

    [Fact]
    public void StartupRegistrationService_TrayMode_AppendsTrayArgument_AndSettingsViewModelUsesIt()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "TabDock-StartupTray-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var log = new LoggingService(Path.Combine(tempRoot, "test.log"));
            var registry = new InMemoryStartupRegistryStore();
            var startup = new StartupRegistrationService(
                log,
                registry,
                isValidationRoot: () => false,
                getExecutablePath: () => @"C:\Users\test\AppData\Local\TabDock\app\TabDock.exe");

            Assert.True(startup.SetRegistered(true, startMinimizedToTray: true, out string? error), error);
            Assert.Equal("\"C:\\Users\\test\\AppData\\Local\\TabDock\\app\\TabDock.exe\" --tray", registry.StoredValue);
            Assert.True(startup.IsRegistered());

            Assert.True(startup.SetRegistered(false, out string? removeError), removeError);
            Assert.Null(registry.StoredValue);

            var settings = new SettingsService(log, Path.Combine(tempRoot, "settings.json"));
            settings.Load();
            var vm = new TabDock.ViewModels.SettingsViewModel(settings, startup: startup);
            Assert.False(vm.RunAtStartup);

            vm.RunAtStartup = true;
            Assert.True(vm.RunAtStartup);
            Assert.Equal("\"C:\\Users\\test\\AppData\\Local\\TabDock\\app\\TabDock.exe\" --tray", registry.StoredValue);

            vm.RunAtStartup = false;
            Assert.False(vm.RunAtStartup);
            Assert.Null(registry.StoredValue);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class InMemoryStartupRegistryStore : IStartupRegistryStore
    {
        public string? StoredValue { get; private set; }
        public string? ReadRunValue(string valueName) => StoredValue;
        public void WriteRunValue(string valueName, string commandLine) => StoredValue = commandLine;
        public void DeleteRunValue(string valueName) => StoredValue = null;
    }
}

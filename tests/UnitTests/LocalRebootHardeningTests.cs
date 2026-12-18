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
}

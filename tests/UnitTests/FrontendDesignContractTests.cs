using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Guards the frontend architecture's structural contracts without coupling tests to
/// screenshot pixels. Functional automation IDs, adaptive multi-theme tokens,
/// compact chrome geometry, and airspace contracts stay locked.
/// </summary>
public sealed class FrontendDesignContractTests
{
    private static string RepoRoot => FindRepoRoot();

    private static string Read(string relative)
        => File.ReadAllText(Path.Combine(RepoRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void SharedDesignSystemDefinesCoreSurfaceAndInteractionTokensAcrossAllThemes()
    {
        string app = Read("App.xaml");
        string dark = Read("Themes/Theme.Dark.xaml");
        string light = Read("Themes/Theme.Light.xaml");
        string highContrast = Read("Themes/Theme.HighContrast.xaml");

        Assert.Contains("Source=\"Themes/Theme.Dark.xaml\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdCard\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdToolbarButton\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdCheckBox\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdHeading\"", app, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"{x:Type ContextMenu}\"", app, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"{x:Type ToolTip}\"", app, StringComparison.Ordinal);

        string[] requiredTokens =
        {
            "TdWindowBackgroundBrush",
            "TdChromeBrush",
            "TdSurfaceBrush",
            "TdSurfaceRaisedBrush",
            "TdSurfaceInteractiveBrush",
            "TdSurfaceHoverBrush",
            "TdInputBrush",
            "TdContentVoidBrush",
            "TdBorderBrush",
            "TdBorderStrongBrush",
            "TdControlBorderBrush",
            "TdTextBrush",
            "TdTextMutedBrush",
            "TdTextSubtleBrush",
            "TdAccentBrush",
            "TdAccentTextBrush",
            "TdAccentSoftBrush",
            "TdFocusBrush",
            "TdPrimaryFillBrush",
            "TdPrimaryForegroundBrush",
            "TdAccentGlyphForegroundBrush",
            "TdHoverOverlayBrush",
            "TdPressedOverlayBrush",
            "TdRowHoverOverlayBrush",
            "TdSplitActiveBrush",
            "TdSplitHoverBrush",
        };

        foreach (string token in requiredTokens)
        {
            Assert.Contains($"x:Key=\"{token}\"", dark, StringComparison.Ordinal);
            Assert.Contains($"x:Key=\"{token}\"", light, StringComparison.Ordinal);
            Assert.Contains($"x:Key=\"{token}\"", highContrast, StringComparison.Ordinal);
        }

        Assert.Contains("SystemColors.WindowColorKey", highContrast, StringComparison.Ordinal);
        Assert.Contains("SystemColors.WindowTextColorKey", highContrast, StringComparison.Ordinal);
        Assert.Contains("SystemColors.HighlightColorKey", highContrast, StringComparison.Ordinal);
        Assert.Contains("SystemColors.HighlightTextColorKey", highContrast, StringComparison.Ordinal);
    }

    [Fact]
    public void LauncherPreservesDriverAndOperationalAutomationContracts()
    {
        string xaml = Read("Views/MainWindow.xaml");

        Assert.Contains("AutomationProperties.AutomationId=\"LauncherCaptureButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"LauncherSettingsButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"PendingRecoveryBanner\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"PendingRecoverySummary\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CaptureAdmissionStatus\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"GroupsListView\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"LauncherEmptyStateHeading\"", xaml, StringComparison.Ordinal);
        Assert.Contains("No workspaces yet", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CapturePickerPreservesAutomationIdsAndSharedSelectionStyling()
    {
        string xaml = Read("Views/CapturePickerWindow.xaml");

        Assert.Contains("AutomationProperties.AutomationId=\"CaptureRefresh\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CaptureSelectionSummary\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CaptureGroupThese\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CaptureCancel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource TdCheckBox}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.LiveSetting=\"Polite\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerPreservesPresentationAndDriverContracts()
    {
        string xaml = Read("Views/ContainerWindow.xaml");

        Assert.Contains("CaptionHeight=\"42\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ContentHost\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"ContentHost\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"GroupSelector\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"WorkspaceTabs\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitAffordance\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitHalfLeft\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitHalfRight\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CaptureAddSelected\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource TdCheckBox}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedDesignSystemTemplatesSystemThemedControls()
    {
        string app = Read("App.xaml");

        // ComboBox, ContextMenu, MenuItem, ToolTip, and ScrollBar must be fully
        // templated: the default templates leak the user's system theme/accent
        // color into these surfaces on some desktops.
        Assert.Contains("x:Key=\"TdFocusVisualStyle\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdScrollThumb\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdVerticalScrollBar\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdHorizontalScrollBar\"", app, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"{x:Type ScrollBar}\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_Popup\"", Slice(app, "x:Key=\"TdComboBox\"", "x:Key=\"TdCheckBox\""), StringComparison.Ordinal);
        Assert.Contains("TargetType=\"{x:Type ComboBoxItem}\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_Popup\"", Slice(app, "TargetType=\"{x:Type MenuItem}\"", "TargetType=\"{x:Type Separator}\""), StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SubmenuArrow\"", app, StringComparison.Ordinal);
        Assert.Contains("TargetType=\"{x:Type ToolTip}\"", app, StringComparison.Ordinal);

        // Keyboard focus is communicated by border color / constant-thickness overlay,
        // never by growing BorderThickness (which shifts content by a pixel).
        Assert.DoesNotContain("TargetName=\"ButtonBorder\" Property=\"BorderThickness\"", app, StringComparison.Ordinal);
        Assert.DoesNotContain("TargetName=\"InputBorder\" Property=\"BorderThickness\"", app, StringComparison.Ordinal);
        Assert.DoesNotContain("TargetName=\"CheckBorder\" Property=\"BorderThickness\"", app, StringComparison.Ordinal);
    }

    [Fact]
    public void StandardWindowsApplyAdaptiveDwmChrome()
    {
        string native = Read("NativeMethods.cs");
        string helper = Read("Infrastructure/WindowChromeTheme.cs");
        string launcher = Read("Views/MainWindow.xaml.cs");
        string launcherXaml = Read("Views/MainWindow.xaml");
        string picker = Read("Views/CapturePickerWindow.xaml.cs");
        string settings = Read("Views/SettingsWindow.xaml.cs");

        Assert.Contains("DWMWA_USE_IMMERSIVE_DARK_MODE = 20", native, StringComparison.Ordinal);
        Assert.Contains("DWMWA_CAPTION_COLOR = 35", native, StringComparison.Ordinal);
        Assert.Contains("DWMWA_BORDER_COLOR = 34", native, StringComparison.Ordinal);
        Assert.Contains("DwmSetWindowAttribute", helper, StringComparison.Ordinal);
        Assert.Contains("WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme)", launcher, StringComparison.Ordinal);
        Assert.Contains("WindowChrome.WindowChrome", launcherXaml, StringComparison.Ordinal);
        Assert.Contains("WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme)", picker, StringComparison.Ordinal);
        Assert.Contains("WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme)", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerEmptyStateLivesInAnAirspaceSafeOverlayWithoutTaglineClutter()
    {
        string xaml = Read("Views/ContainerWindow.xaml");

        Assert.Contains("<Popup x:Name=\"EmptyStateOverlay\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Placement=\"Center\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<Condition Binding=\"{Binding Tabs.Count}\" Value=\"0\" />", xaml, StringComparison.Ordinal);

        // Taglines/helper copy are removed per AGENTS.md UX principles.
        Assert.DoesNotContain("Your windows belong here", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Add a window to begin.", xaml, StringComparison.Ordinal);

        // The prompt must not be a WPF sibling of the native host: the child
        // HWND always paints above siblings (airspace), hiding it entirely.
        int hostIndex = xaml.IndexOf("x:Name=\"ContentHost\"", StringComparison.Ordinal);
        int emptyButtonIndex = xaml.IndexOf("EmptyStateAddWindowsButton", StringComparison.Ordinal);
        Assert.True(hostIndex >= 0 && emptyButtonIndex > hostIndex, "empty-state action must follow the content host");
        Assert.Contains(
            "<Popup x:Name=\"EmptyStateOverlay\"",
            xaml.Substring(hostIndex, emptyButtonIndex - hostIndex),
            StringComparison.Ordinal);

        int popupStart = xaml.IndexOf("<Popup x:Name=\"EmptyStateOverlay\"", StringComparison.Ordinal);
        int popupEnd = popupStart < 0 ? -1 : xaml.IndexOf("</Popup>", popupStart, StringComparison.Ordinal);
        Assert.True(popupStart >= 0 && popupEnd > popupStart, "empty-state overlay popup must be closed");
        Assert.True(emptyButtonIndex > popupStart && emptyButtonIndex < popupEnd,
            "empty-state action must be nested inside the airspace-safe popup");
    }

    [Fact]
    public void DenseRowsExposeHoverAndKeyboardFocusStates()
    {
        string picker = Read("Views/CapturePickerWindow.xaml");
        string container = Read("Views/ContainerWindow.xaml");

        Assert.Contains("MotionProfile.EnableBorderStates", picker, StringComparison.Ordinal);
        Assert.Contains("MotionProfile.EnableBorderStates", container, StringComparison.Ordinal);
        Assert.Contains("MotionProfile.HoverBackground", picker, StringComparison.Ordinal);
        Assert.Contains("MotionProfile.HoverBackground", container, StringComparison.Ordinal);
        Assert.Contains("IsKeyboardFocusWithin, RelativeSource={RelativeSource AncestorType=ListBoxItem}", picker, StringComparison.Ordinal);
        Assert.Contains("IsKeyboardFocusWithin, RelativeSource={RelativeSource AncestorType=ListBoxItem}", container, StringComparison.Ordinal);
    }

    [Fact]
    public void InlineCapturePanelNeverInheritsAWorkspaceDataContext()
    {
        string xaml = Read("Views/ContainerWindow.xaml");

        int panel = xaml.IndexOf("x:Name=\"CapturePanel\"", StringComparison.Ordinal);
        Assert.True(panel >= 0, "CapturePanel not found");
        Assert.Contains("DataContext=\"{x:Null}\"", xaml.Substring(panel, 400), StringComparison.Ordinal);

        string tabStrip = Slice(xaml, "x:Name=\"TabsListBox\"", "ListBox.Resources");
        Assert.Contains("HorizontalContentAlignment\" Value=\"Stretch\"", tabStrip, StringComparison.Ordinal);
        Assert.Contains("VerticalContentAlignment\" Value=\"Stretch\"", tabStrip, StringComparison.Ordinal);
    }

    [Fact]
    public void AppLevelListBoxItemDefaultsOverrideThemeBindings()
    {
        string app = Read("App.xaml");

        string listBoxItemStyle = Slice(app, "TargetType=\"{x:Type ListBoxItem}\"", "TdSectionLabel");
        Assert.Contains("HorizontalContentAlignment\" Value=\"Stretch\"", listBoxItemStyle, StringComparison.Ordinal);
        Assert.Contains("VerticalContentAlignment\" Value=\"Stretch\"", listBoxItemStyle, StringComparison.Ordinal);
    }

    [Fact]
    public void AccessibilityContractsExposeNamesAndAvoidDeadTabStops()
    {
        string picker = Read("Views/CapturePickerWindow.xaml");
        string container = Read("Views/ContainerWindow.xaml");

        Assert.Contains("AutomationProperties.Name=\"Capturable windows\"", picker, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Capturable windows to add\"", container, StringComparison.Ordinal);

        int host = container.IndexOf("x:Name=\"ContentHost\"", StringComparison.Ordinal);
        Assert.True(host >= 0, "ContentHost not found");
        Assert.Contains("Focusable=\"False\"", container.Substring(host, 200), StringComparison.Ordinal);

        Assert.Contains("AutomationProperties.HelpText=\"{Binding GroupSelectedHelpText}\"", picker, StringComparison.Ordinal);
        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", picker, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.HelpText=\"{Binding GroupSelectedHelpText}\"", container, StringComparison.Ordinal);
        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", container, StringComparison.Ordinal);
        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", Read("Views/MainWindow.xaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void DenseTabStripFoldsControlsInlineAndGrowsForOverflow()
    {
        string xaml = Read("Views/ContainerWindow.xaml");
        string code = Read("Views/ContainerWindow.xaml.cs");

        string stripHeader = Slice(xaml, "x:Name=\"CaptionBand\"", "x:Name=\"TabsListBox\"");
        Assert.Contains("MinHeight=\"42\"", stripHeader, StringComparison.Ordinal);
        Assert.DoesNotContain(" Height=\"42\"", stripHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("DockPanel.Dock=\"Top\"", stripHeader, StringComparison.Ordinal);
        Assert.Contains("DockPanel.Dock=\"Left\"", stripHeader, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"GroupSelector\"", stripHeader, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SplitAffordance\"", stripHeader, StringComparison.Ordinal);
        Assert.Contains("TabsListBox.ScrollIntoView(activeTab)", code, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedDynamicTokensReplaceRawPaletteAndFontLiteralsInViews()
    {
        string app = Read("App.xaml");
        string dark = Read("Themes/Theme.Dark.xaml");
        string launcher = Read("Views/MainWindow.xaml");
        string picker = Read("Views/CapturePickerWindow.xaml");
        string container = Read("Views/ContainerWindow.xaml");
        string settings = Read("Views/SettingsWindow.xaml");

        Assert.Contains("x:Key=\"TdSplitActiveBrush\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdSplitHoverBrush\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdContentVoidBrush\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdUiFont\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdMonoFont\"", app, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdIconFont\"", app, StringComparison.Ordinal);

        Assert.Contains("{DynamicResource TdSplitActiveBrush}", container, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource TdSplitHoverBrush}", container, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource TdContentVoidBrush}", container, StringComparison.Ordinal);
        Assert.DoesNotContain("#07090D", container, StringComparison.Ordinal);

        foreach (string view in new[] { app, launcher, picker, container, settings })
        {
            Assert.DoesNotMatch(new Regex(@"StaticResource\s+Td[A-Za-z]+Brush"), view);
        }

        foreach (string view in new[] { launcher, picker, container, settings })
        {
            Assert.DoesNotContain("Cascadia Mono", view, StringComparison.Ordinal);
            Assert.DoesNotContain("Segoe UI Variable", view, StringComparison.Ordinal);
            Assert.DoesNotContain("Segoe Fluent Icons", view, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("x:Key=\"TdSuccessBrush\"", dark, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Key=\"TdRaisedCard\"", app, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeContentHostSyncsDynamicVoidBrushAndPreservesClassIdentity()
    {
        string dark = Read("Themes/Theme.Dark.xaml");
        string light = Read("Themes/Theme.Light.xaml");
        string container = Read("Views/ContainerWindow.xaml");
        string native = Read("Infrastructure/NativeHwndHost.cs");

        Assert.Contains("x:Key=\"TdContentVoidBrush\" Color=\"#07090D\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdContentVoidBrush\" Color=\"#E6E8F0\"", light, StringComparison.Ordinal);
        Assert.Contains("VoidBrush=\"{DynamicResource TdContentVoidBrush}\"", container, StringComparison.Ordinal);

        Match brush = Regex.Match(native, @"hbrBackground\s*=\s*NativeMethods\.CreateSolidBrush\((0x[0-9A-Fa-f]{8})\)");
        Assert.True(brush.Success, "NativeHwndHost must register a class background brush");
        Assert.Equal("0x000D0907", brush.Groups[1].Value);

        Assert.Contains("WM_ERASEBKGND", native, StringComparison.Ordinal);
        Assert.Contains("DeleteObject", native, StringComparison.Ordinal);
        Assert.Contains("WindowClass = \"TabDockContentHost\"", native, StringComparison.Ordinal);
    }

    [Fact]
    public void DwmChromePaletteMatchesSharedTokenDefinitionsAcrossThemes()
    {
        string dark = Read("Themes/Theme.Dark.xaml");
        string light = Read("Themes/Theme.Light.xaml");
        string helper = Read("Infrastructure/WindowChromeTheme.cs");

        Assert.Contains("x:Key=\"TdChromeBrush\" Color=\"#111518\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdTextBrush\" Color=\"#EFF2EF\"", dark, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdBorderBrush\" Color=\"#262F36\"", dark, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0x11, 0x15, 0x18)", helper, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0xEF, 0xF2, 0xEF)", helper, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0x26, 0x2F, 0x36)", helper, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"TdChromeBrush\" Color=\"#E7E5DC\"", light, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdTextBrush\" Color=\"#161B1A\"", light, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"TdBorderBrush\" Color=\"#D2CFC4\"", light, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0xE7, 0xE5, 0xDC)", helper, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0x16, 0x1B, 0x1A)", helper, StringComparison.Ordinal);
        Assert.Contains("ToColorRef(0xD2, 0xCF, 0xC4)", helper, StringComparison.Ordinal);
        Assert.Contains("DWMWA_COLOR_DEFAULT", helper, StringComparison.Ordinal);
    }

    [Fact]
    public void AllUiTypographyStaysAtLeastElevenPixels()
    {
        string[] xamlFiles =
        {
            "App.xaml",
            "Views/MainWindow.xaml",
            "Views/ContainerWindow.xaml",
            "Views/CapturePickerWindow.xaml",
            "Views/QuickSwitcherPopup.xaml",
            "Views/SettingsWindow.xaml",
        };

        var fontSizeRegex = new Regex(@"FontSize\s*=\s*""([0-9]+(?:\.[0-9]+)?)""");
        foreach (string relative in xamlFiles)
        {
            string xaml = Read(relative);
            foreach (Match match in fontSizeRegex.Matches(xaml))
            {
                double size = double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(size >= 11.0, $"{relative} contains FontSize=\"{size}\" which is below the 11px minimum.");
            }
        }
    }

    private static string Slice(string text, string startMarker, string endMarker)
    {
        int start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Start marker not found: {startMarker}");
        int end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return text.Substring(start, end - start);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "TabDock.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("repo root not found");
        }
        throw new InvalidOperationException("repo root not found");
    }
}

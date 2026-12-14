using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using TabDock.Views;
using Xunit;
using ThemeMode = TabDock.Models.ThemeMode;

namespace TabDock.UnitTests;

[Collection("MotionFeedbackLifecycle")]
public sealed class T6NativePremiumExperienceTests
{
    [Theory]
    [InlineData(ThemeMode.System, false, false, ResolvedTheme.Dark)]
    [InlineData(ThemeMode.System, false, true, ResolvedTheme.Light)]
    [InlineData(ThemeMode.Dark, false, true, ResolvedTheme.Dark)]
    [InlineData(ThemeMode.Light, false, false, ResolvedTheme.Light)]
    [InlineData(ThemeMode.System, true, false, ResolvedTheme.HighContrast)]
    [InlineData(ThemeMode.Dark, true, false, ResolvedTheme.HighContrast)]
    [InlineData(ThemeMode.Light, true, true, ResolvedTheme.HighContrast)]
    public void ThemeService_ResolvesPrecedenceWithHighContrastAlwaysWinning(
        ThemeMode mode,
        bool highContrast,
        bool systemLight,
        ResolvedTheme expected)
    {
        Assert.Equal(expected, ThemeService.ResolveTheme(mode, highContrast, systemLight));
    }

    [Fact]
    public void ThemeService_TracksLiveSystemTransitionsAndStopsAfterDispose()
    {
        using var log = CreateLog(out string root);
        try
        {
            bool highContrast = false;
            bool systemLight = false;
            var applied = new List<ResolvedTheme>();

            using var service = new ThemeService(
                log,
                isHighContrastProvider: () => highContrast,
                systemUsesLightThemeProvider: () => systemLight,
                applyThemeOverride: t => applied.Add(t),
                dispatcher: null,
                subscribeSystemEvents: false);

            Assert.Equal(ResolvedTheme.Dark, service.ApplyThemeMode(ThemeMode.System));
            Assert.Single(applied, ResolvedTheme.Dark);

            systemLight = true;
            service.HandleSystemPreferenceChanged();
            Assert.Equal(ResolvedTheme.Light, service.CurrentTheme);

            highContrast = true;
            service.HandleSystemPreferenceChanged();
            Assert.Equal(ResolvedTheme.HighContrast, service.CurrentTheme);

            highContrast = false;
            service.HandleSystemPreferenceChanged();
            Assert.Equal(ResolvedTheme.Light, service.CurrentTheme);

            int countBeforeDispose = applied.Count;
            service.Dispose();
            systemLight = false;
            service.HandleSystemPreferenceChanged();
            Assert.Equal(countBeforeDispose, applied.Count);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void MotionProfile_EvaluatesLiveClientAreaAnimationAndUserOverride()
    {
        bool clientAreaAnimation = true;
        using var providerScope = MotionProfile.OverrideClientAreaAnimationProvider(() => clientAreaAnimation);
        MotionProfile.SetUserReduceMotionMode(ReduceMotionMode.System);
        try
        {
            Assert.False(MotionProfile.IsReducedMotion);
            Assert.Equal(MotionProfile.StateDuration, MotionProfile.State);

            clientAreaAnimation = false;
            Assert.True(MotionProfile.IsReducedMotion);
            Assert.Equal(TimeSpan.Zero, MotionProfile.State);

            clientAreaAnimation = true;
            Assert.False(MotionProfile.IsReducedMotion);

            MotionProfile.SetUserReduceMotionMode(ReduceMotionMode.On);
            Assert.True(MotionProfile.IsReducedMotion);
        }
        finally
        {
            MotionProfile.SetUserReduceMotionMode(ReduceMotionMode.System);
        }
    }

    [Fact]
    public void MotionProfile_EnableCheckmarkFeedbackPropertyOwnedByMotionProfile()
    {
        Assert.Equal(typeof(MotionProfile), MotionProfile.EnableCheckmarkFeedbackProperty.OwnerType);
    }

    [Fact]
    public void WindowChromeTheme_ProvidesExactPalettesAndClearsInHighContrast()
    {
        var dark = WindowChromeTheme.GetPalette(ResolvedTheme.Dark);
        Assert.Equal(1, dark.ImmersiveDarkMode);
        Assert.Equal(WindowChromeTheme.ToColorRef(0x11, 0x15, 0x18), dark.CaptionColor);

        var light = WindowChromeTheme.GetPalette(ResolvedTheme.Light);
        Assert.Equal(0, light.ImmersiveDarkMode);
        Assert.Equal(WindowChromeTheme.ToColorRef(0xE7, 0xE5, 0xDC), light.CaptionColor);

        var hc = WindowChromeTheme.GetPalette(ResolvedTheme.HighContrast);
        Assert.Equal(0, hc.ImmersiveDarkMode);
        Assert.Equal(NativeMethods.DWMWA_COLOR_DEFAULT, hc.CaptionColor);
        Assert.Equal(NativeMethods.DWMWA_COLOR_DEFAULT, hc.TextColor);
        Assert.Equal(NativeMethods.DWMWA_COLOR_DEFAULT, hc.BorderColor);
    }

    [Fact]
    public void NativeHwndHost_TracksVoidColorLockstepAndDisposesGdiBrushCleanly()
    {
        StaDispatcherFixture.Run(_ =>
        {
            using var host = HiddenVisualHost.Create();
            var contentHost = new NativeHwndHost
            {
                Width = 120,
                Height = 80,
                VoidBrush = new SolidColorBrush(Color.FromRgb(0x07, 0x09, 0x0D)),
            };
            host.Root.Children.Add(contentHost);
            host.Realize();

            Assert.Equal(0x000D0907u, contentHost.CurrentVoidColorRef);
            IntPtr firstBrush = contentHost.ActiveVoidBrushHandle;
            Assert.NotEqual(IntPtr.Zero, firstBrush);

            contentHost.VoidBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xF0));
            Assert.Equal(0x00F0E8E6u, contentHost.CurrentVoidColorRef);
            IntPtr secondBrush = contentHost.ActiveVoidBrushHandle;
            Assert.NotEqual(IntPtr.Zero, secondBrush);
            Assert.NotEqual(firstBrush, secondBrush);

            host.Root.Children.Remove(contentHost);
            contentHost.Dispose();
            Assert.Equal(IntPtr.Zero, contentHost.ActiveVoidBrushHandle);
        });
    }

    [Theory]
    [InlineData("Themes/Theme.Dark.xaml")]
    [InlineData("Themes/Theme.Light.xaml")]
    public void ThemePalettes_MeetWcagAaContrastForTextAndControls(string themePath)
    {
        StaDispatcherFixture.Run(_ =>
        {
            ResourceDictionary palette = SharedTemplateLoader.Load(themePath);

            Color surface = ((SolidColorBrush)palette["TdSurfaceBrush"]).Color;
            Color raised = ((SolidColorBrush)palette["TdSurfaceRaisedBrush"]).Color;
            Color interactive = ((SolidColorBrush)palette["TdSurfaceInteractiveBrush"]).Color;
            Color input = ((SolidColorBrush)palette["TdInputBrush"]).Color;
            Color accentSoft = ((SolidColorBrush)palette["TdAccentSoftBrush"]).Color;

            Color text = ((SolidColorBrush)palette["TdTextBrush"]).Color;
            Color textMuted = ((SolidColorBrush)palette["TdTextMutedBrush"]).Color;
            Color textSubtle = ((SolidColorBrush)palette["TdTextSubtleBrush"]).Color;
            Color primaryFill = ((SolidColorBrush)palette["TdPrimaryFillBrush"]).Color;
            Color primaryFg = ((SolidColorBrush)palette["TdPrimaryForegroundBrush"]).Color;
            Color controlBorder = ((SolidColorBrush)palette["TdControlBorderBrush"]).Color;

            AssertContrast(text, surface, 4.5, $"{themePath}: TdTextBrush on TdSurfaceBrush");
            AssertContrast(text, interactive, 4.5, $"{themePath}: TdTextBrush on TdSurfaceInteractiveBrush");
            AssertContrast(textMuted, surface, 4.5, $"{themePath}: TdTextMutedBrush on TdSurfaceBrush");
            AssertContrast(textMuted, raised, 4.5, $"{themePath}: TdTextMutedBrush on TdSurfaceRaisedBrush");
            AssertContrast(textSubtle, surface, 4.5, $"{themePath}: TdTextSubtleBrush on TdSurfaceBrush");
            AssertContrast(primaryFg, primaryFill, 4.5, $"{themePath}: TdPrimaryForegroundBrush on TdPrimaryFillBrush");
            AssertContrast(controlBorder, input, 3.0, $"{themePath}: TdControlBorderBrush on TdInputBrush");
            AssertContrast(controlBorder, raised, 3.0, $"{themePath}: TdControlBorderBrush on TdSurfaceRaisedBrush");
            AssertContrast(controlBorder, accentSoft, 3.0, $"{themePath}: TdControlBorderBrush on TdAccentSoftBrush");
        });
    }

    [Theory]
    [InlineData(DensityMode.Comfortable, 46.0)]
    [InlineData(DensityMode.Compact, 38.0)]
    public void ContainerChromeHeight_StaysWithinDensityBudgetAtMinimumWindowSize(DensityMode density, double maxChromeDip)
    {
        StaDispatcherFixture.Run(dispatcher =>
        {
            using var log = CreateLog(out string root);
            try
            {
                var icons = new IconService(log, _ => null);
                var shepherd = new WindowShepherdService(log, Path.Combine(root, "journal.json"));
                var manager = new GroupManager(shepherd, new PersistenceService(log, Path.Combine(root, "state.json")), log);
                var settings = new SettingsService(log, Path.Combine(root, "settings.json"));
                settings.Update(s => s.Appearance.DensityMode = density);
                var vm = new GroupViewModel(new Group { Name = "Workspace 1" }, manager, icons, log);
                var window = new ContainerWindow(vm, manager, shepherd, log, icons, SharedTemplateLoader.Load(), settings);
                try
                {
                    var layout = (FrameworkElement)window.Content;
                    layout.Measure(new Size(420, 300));
                    layout.Arrange(new Rect(0, 0, 420, 300));
                    layout.UpdateLayout();
                    StaDispatcherFixture.Settle(dispatcher);

                    var caption = (Border)window.FindName("CaptionBand");
                    var strip = window.FindName("WorkspaceBand") as Border;
                    Assert.Null(strip);
                    Assert.True(caption.ActualHeight > 0, $"Density={density}: CaptionBand must have positive height.");
                    double totalChrome = caption.ActualHeight;
                    Assert.True(totalChrome <= maxChromeDip,
                        $"Density={density}: unified CaptionBand({caption.ActualHeight:F1}) DIP exceeds single-row budget {maxChromeDip} DIP.");
                }
                finally
                {
                    vm.Detach();
                    window.Close();
                }
            }
            finally
            {
                Cleanup(root);
            }
        });
    }

    [Fact]
    public void TdCheckBox_FocusDoesNotShiftLayoutOrMutateBorderThickness()
    {
        StaDispatcherFixture.Run(dispatcher =>
        {
            using var host = HiddenVisualHost.Create();
            ResourceDictionary palette = SharedTemplateLoader.Load();
            host.Root.Resources = palette;
            var check = new CheckBox { Style = (Style)palette["TdCheckBox"], Content = "Allow template launch" };
            host.Root.Children.Add(check);
            host.Realize();

            var border = (Border)check.Template.FindName("CheckBorder", check);
            Thickness beforeThickness = border.BorderThickness;
            Size beforeSize = check.RenderSize;

            Assert.True(StaDispatcherFixture.Focus(check));
            StaDispatcherFixture.Settle(dispatcher);

            Assert.Equal(beforeThickness, border.BorderThickness);
            Assert.Equal(beforeSize, check.RenderSize);
        });
    }

    [Fact]
    public void SettingsViewModel_PersistsAllSectionsAndSupportsSearchableShortcutsAndRestoreDefaults()
    {
        using var log = CreateLog(out string root);
        try
        {
            var settings = new SettingsService(log, Path.Combine(root, "settings.json"));
            var vm = new SettingsViewModel(settings);

            Assert.Equal(ThemeMode.System, vm.ThemeMode);
            Assert.False(vm.AllowTemplateAppLaunch);
            Assert.False(vm.EnableAutoGroupRules);

            vm.ThemeMode = ThemeMode.Light;
            vm.DensityMode = DensityMode.Compact;
            vm.ReduceMotionMode = ReduceMotionMode.On;
            vm.MiddleClickAction = MiddleClickTabAction.Close;
            vm.DefaultSplitOrientation = SplitOrientationPreference.Horizontal;
            vm.SelectedDividerMode = "0px flush";
            vm.AllowTemplateAppLaunch = true;
            vm.EnableAutoGroupRules = true;

            UserSettings saved = settings.Current;
            Assert.Equal(ThemeMode.Light, saved.Appearance.ThemeMode);
            Assert.Equal(DensityMode.Compact, saved.Appearance.DensityMode);
            Assert.Equal(ReduceMotionMode.On, saved.Appearance.ReduceMotionOverride);
            Assert.Equal(MiddleClickTabAction.Close, saved.TabBehavior.MiddleClickAction);
            Assert.Equal(SplitOrientationPreference.Horizontal, saved.Layout.DefaultSplitOrientation);
            Assert.Equal(0, saved.Layout.DividerThicknessDip);
            Assert.True(saved.Intelligence.AllowTemplateAppLaunch);
            Assert.True(saved.Intelligence.EnableAutoGroupRules);

            vm.ShortcutSearch = "Capture";
            ShortcutBindingRowViewModel row = Assert.Single(vm.FilteredShortcuts);
            Assert.Equal(HotkeyAction.CaptureWindow, row.Action);

            row.GestureText = "Ctrl+Alt+H";
            vm.ApplyShortcutCommand.Execute(row);
            Assert.Equal("Ctrl+Alt+H", settings.Current.Shortcuts.Bindings["CaptureWindow"]);

            vm.RestoreDefaultShortcuts();
            Assert.Equal("Ctrl+Alt+G", settings.Current.Shortcuts.Bindings["CaptureWindow"]);

            vm.ShortcutSearch = "split";
            Assert.Equal(2, vm.FilteredShortcuts.Count);
            Assert.Contains(vm.FilteredShortcuts, r => r.Action == HotkeyAction.SplitShrink && r.DisplayName == "Shrink split pane" && r.GestureText == "Ctrl+Alt+[");
            Assert.Contains(vm.FilteredShortcuts, r => r.Action == HotkeyAction.SplitGrow && r.DisplayName == "Grow split pane" && r.GestureText == "Ctrl+Alt+]");
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Theory]
    [InlineData("Dark", "Themes/Theme.Dark.xaml")]
    [InlineData("Light", "Themes/Theme.Light.xaml")]
    [InlineData("HighContrast", "Themes/Theme.HighContrast.xaml")]
    public void MultiThemeOffscreenRenders_ProduceZeroBindingErrorsAcrossAllSurfaces(string themeName, string themePath)
    {
        StaDispatcherFixture.Run(dispatcher =>
        {
            var bindingErrors = new List<string>();
            var listener = new BindingErrorListener(bindingErrors);
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);

            using var log = CreateLog(out string root);
            using var host = HiddenVisualHost.Create();
            using var motion = MotionProfile.OverrideReducedMotion(true);
            try
            {
                var icons = new IconService(log, _ => null);
                var shepherd = new WindowShepherdService(log, Path.Combine(root, "journal.json"));
                var manager = new GroupManager(shepherd, new PersistenceService(log, Path.Combine(root, "state.json")), log);
                var settings = new SettingsService(log, Path.Combine(root, "settings.json"));
                Group group = manager.CreateGroup("Design studio");
                var mainVm = new MainViewModel(manager);
                var workspaceVm = new GroupViewModel(group, manager, icons, log);
                using var pickerVm = new CapturePickerViewModel(manager, icons, log, () => new[]
                {
                    new CapturePickerViewModel.WindowInfo(new IntPtr(11), 11, "Fixture", "Editor", "", 21, 31),
                    new CapturePickerViewModel.WindowInfo(new IntPtr(12), 12, "Fixture", "Terminal", "", 22, 32),
                }, dispatcher);
                var settingsVm = new SettingsViewModel(settings);

                void RenderWindow(Window window, int width, int height, string tag)
                {
                    try
                    {
                        var content = (FrameworkElement)window.Content;
                        content.Measure(new Size(width, height));
                        content.Arrange(new Rect(0, 0, width, height));
                        content.UpdateLayout();
                        StaDispatcherFixture.Settle(dispatcher);
                        FrontendInteractionRegressionTests.RenderIfRequested(content, $"t6-{themeName}-{tag}");
                    }
                    finally
                    {
                        window.Close();
                    }
                }

                RenderWindow(new MainWindow(mainVm, SharedTemplateLoader.Load(themePath)), 620, 500, "MainWindow-min");
                RenderWindow(new MainWindow(mainVm, SharedTemplateLoader.Load(themePath)), 980, 640, "MainWindow-980x640");
                RenderWindow(new ContainerWindow(workspaceVm, manager, shepherd, log, icons, SharedTemplateLoader.Load(themePath), settings), 420, 300, "ContainerWindow-420x300");
                RenderWindow(new ContainerWindow(workspaceVm, manager, shepherd, log, icons, SharedTemplateLoader.Load(themePath), settings), 980, 640, "ContainerWindow-980x640");
                RenderWindow(new CapturePickerWindow(pickerVm, SharedTemplateLoader.Load(themePath)), 560, 460, "CapturePickerWindow-min");
                RenderWindow(new CapturePickerWindow(pickerVm, SharedTemplateLoader.Load(themePath)), 980, 640, "CapturePickerWindow-980x640");
                RenderWindow(new SettingsWindow(settingsVm, SharedTemplateLoader.Load(themePath)), 600, 440, "SettingsWindow-min");
                RenderWindow(new SettingsWindow(settingsVm, SharedTemplateLoader.Load(themePath)), 980, 640, "SettingsWindow-980x640");

                workspaceVm.Detach();
                Assert.Empty(bindingErrors);
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                Cleanup(root);
            }
        });
    }

    [Fact]
    public void ThemeService_ReappliesHighContrastOnSchemeSwitch_SoVoidBrushAndMotionRefresh()
    {
        LoggingService log = CreateLog(out string root);
        try
        {
            int applyCount = 0;
            int themeChangedCount = 0;
            using var service = new ThemeService(
                log,
                isHighContrastProvider: () => true,
                systemUsesLightThemeProvider: () => false,
                applyThemeOverride: _ => applyCount++,
                subscribeSystemEvents: false);
            service.ThemeChanged += (_, _) => themeChangedCount++;

            Assert.Equal(ResolvedTheme.HighContrast, service.ApplyThemeMode(ThemeMode.System));
            Assert.Equal(1, applyCount);
            Assert.Equal(1, themeChangedCount);

            // Switching directly between two Windows High Contrast schemes keeps
            // ResolvedTheme.HighContrast, so RefreshTheme(force: false) must still
            // re-apply to refresh NativeHwndHost's void brush and MotionProfile tokens.
            Assert.Equal(ResolvedTheme.HighContrast, service.RefreshTheme(force: false));
            Assert.Equal(2, applyCount);
            Assert.Equal(2, themeChangedCount);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private static void AssertContrast(Color foreground, Color background, double minRatio, string label)
    {
        double a = Luminance(foreground);
        double b = Luminance(background);
        double ratio = (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        Assert.True(ratio >= minRatio, $"{label}: contrast {ratio:F2}:1 < {minRatio:F1}:1");
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte value)
        {
            double s = value / 255d;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    private static LoggingService CreateLog(out string root)
    {
        root = Path.Combine(Path.GetTempPath(), "TabDock-t6-" + Guid.NewGuid().ToString("N"));
        return new LoggingService(Path.Combine(root, "logs"));
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class BindingErrorListener : TraceListener
    {
        private readonly List<string> _errors;
        public BindingErrorListener(List<string> errors) => _errors = errors;
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                _errors.Add(message);
        }
    }
}

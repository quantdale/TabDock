using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using TabDock.Converters;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using Xunit;

namespace TabDock.UnitTests;

public sealed class FreezableBrushAuthorityTests
{
    [Theory]
    [InlineData("Themes/Theme.Dark.xaml")]
    [InlineData("Themes/Theme.Light.xaml")]
    public void ThemeDictionaries_DeclareFreezeAndFreezeEveryBrush(string relativePath)
    {
        string repoRoot = FindRepoRoot();
        string xaml = File.ReadAllText(Path.Combine(repoRoot, relativePath));
        Assert.Contains("po:Freeze=\"True\"", xaml, StringComparison.Ordinal);

        StaTestRunner.Run(() =>
        {
            var dict = (ResourceDictionary)XamlReader.Parse(xaml);
            ThemeService.FreezeDictionaryResources(dict);

            int brushCount = 0;
            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Value is Freezable freezable)
                {
                    brushCount++;
                    Assert.True(freezable.IsFrozen, $"Brush '{entry.Key}' in {relativePath} must be frozen.");
                }
            }
            Assert.True(brushCount >= 35, $"Expected >= 35 theme brushes in {relativePath}, found {brushCount}.");
        });
    }

    [Fact]
    public void ColorToBrushConverter_ReturnsFrozenCachedBrushes()
    {
        StaTestRunner.Run(() =>
        {
            var converter = new ColorToBrushConverter();
            var b1 = Assert.IsType<SolidColorBrush>(converter.Convert("#A78BFA", typeof(Brush), null, System.Globalization.CultureInfo.InvariantCulture));
            var b2 = Assert.IsType<SolidColorBrush>(converter.Convert("#a78bfa", typeof(Brush), null, System.Globalization.CultureInfo.InvariantCulture));

            Assert.True(b1.IsFrozen);
            Assert.Same(b1, b2);
        });
    }

    [Fact]
    public void WindowChromeTheme_AppliesImmersiveDarkModeBeforeBackdropAndCorners()
    {
        string repoRoot = FindRepoRoot();
        string source = File.ReadAllText(Path.Combine(repoRoot, "Infrastructure", "WindowChromeTheme.cs"));

        int darkIdx = source.IndexOf("DWMWA_USE_IMMERSIVE_DARK_MODE", StringComparison.Ordinal);
        int backdropIdx = source.IndexOf("DWMWA_SYSTEMBACKDROP_TYPE", StringComparison.Ordinal);
        int cornerIdx = source.IndexOf("DWMWA_WINDOW_CORNER_PREFERENCE", StringComparison.Ordinal);

        Assert.True(darkIdx > 0, "Expected DWMWA_USE_IMMERSIVE_DARK_MODE call.");
        Assert.True(backdropIdx > darkIdx, "DWMWA_USE_IMMERSIVE_DARK_MODE must precede DWMWA_SYSTEMBACKDROP_TYPE to prevent dark-frame white creation flash.");
        Assert.True(cornerIdx > darkIdx, "DWMWA_USE_IMMERSIVE_DARK_MODE must precede DWMWA_WINDOW_CORNER_PREFERENCE.");
    }

    [Fact]
    public void HundredCycle_TabCreateAnimateClose_DoesNotLeakViaSharedFrozenBrushes()
    {
        StaTestRunner.Run(() =>
        {
            string repoRoot = FindRepoRoot();
            var darkDict = (ResourceDictionary)XamlReader.Parse(File.ReadAllText(Path.Combine(repoRoot, "Themes", "Theme.Dark.xaml")));
            ThemeService.FreezeDictionaryResources(darkDict);

            var surfaceBrush = (SolidColorBrush)darkDict["TdSurfaceRaisedBrush"];
            var borderBrush = (SolidColorBrush)darkDict["TdBorderBrush"];
            var hoverBrush = (SolidColorBrush)darkDict["TdSurfaceHoverBrush"];
            var selectedBrush = (SolidColorBrush)darkDict["TdAccentSoftBrush"];
            var selectedBorder = (SolidColorBrush)darkDict["TdAccentBrush"];

            Assert.True(surfaceBrush.IsFrozen);
            Assert.True(hoverBrush.IsFrozen);
            Assert.True(selectedBrush.IsFrozen);

            var weakTabs = new List<WeakReference>(100);
            var weakVisuals = new List<WeakReference>(100);

            RunHundredTabCycles(
                surfaceBrush,
                borderBrush,
                hoverBrush,
                selectedBrush,
                selectedBorder,
                weakTabs,
                weakVisuals);

            for (int i = 0; i < 4; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            int aliveTabs = 0;
            foreach (WeakReference wr in weakTabs)
            {
                if (wr.IsAlive) aliveTabs++;
            }

            int aliveVisuals = 0;
            foreach (WeakReference wr in weakVisuals)
            {
                if (wr.IsAlive) aliveVisuals++;
            }

            Assert.Equal(0, aliveTabs);
            Assert.Equal(0, aliveVisuals);
        });
    }

    private static void RunHundredTabCycles(
        SolidColorBrush surfaceBrush,
        SolidColorBrush borderBrush,
        SolidColorBrush hoverBrush,
        SolidColorBrush selectedBrush,
        SolidColorBrush selectedBorder,
        List<WeakReference> weakTabs,
        List<WeakReference> weakVisuals)
    {
        for (int i = 0; i < 100; i++)
        {
            var cw = new CapturedWindow
            {
                Hwnd = new IntPtr(0x10000 + i),
                OriginalTitle = $"Tab {i}",
            };
            var tabVm = new TabViewModel(cw);

            var fillOverlay = new Border();
            MotionProfile.SetOverlayRole(fillOverlay, MotionProfile.MotionOverlayRole.Fill);
            var edgeOverlay = new Border();
            MotionProfile.SetOverlayRole(edgeOverlay, MotionProfile.MotionOverlayRole.Edge);
            var grid = new Grid();
            grid.Children.Add(fillOverlay);
            grid.Children.Add(edgeOverlay);

            var tabVisual = new Border
            {
                Background = surfaceBrush,
                BorderBrush = borderBrush,
                Child = grid,
                DataContext = tabVm,
            };

            MotionProfile.SetHoverBackground(tabVisual, hoverBrush);
            MotionProfile.SetSelectedBackground(tabVisual, selectedBrush);
            MotionProfile.SetSelectedBorder(tabVisual, selectedBorder);
            MotionProfile.SetEnableBorderStates(tabVisual, true);

            // Simulate active lifecycle: Loaded -> selection toggle -> Unloaded -> close.
            tabVisual.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            MotionProfile.SetIsMotionSelected(tabVisual, true);
            MotionProfile.SetIsMotionSelected(tabVisual, false);
            tabVisual.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            MotionProfile.SetEnableBorderStates(tabVisual, false);
            tabVisual.DataContext = null;

            weakTabs.Add(new WeakReference(tabVm));
            weakVisuals.Add(new WeakReference(tabVisual));
        }
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "TabDock.sln")))
            dir = Directory.GetParent(dir)!.FullName;
        return dir;
    }

    private static class StaTestRunner
    {
        public static void Run(Action action)
        {
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

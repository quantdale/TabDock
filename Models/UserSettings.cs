using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TabDock.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ThemeMode>))]
public enum ThemeMode
{
    System,
    Dark,
    Light,
}

public enum ResolvedTheme
{
    Dark,
    Light,
    HighContrast,
}

[JsonConverter(typeof(JsonStringEnumConverter<DensityMode>))]
public enum DensityMode
{
    Comfortable,
    Compact,
}

[JsonConverter(typeof(JsonStringEnumConverter<ReduceMotionMode>))]
public enum ReduceMotionMode
{
    System,
    On,
}

[JsonConverter(typeof(JsonStringEnumConverter<MiddleClickTabAction>))]
public enum MiddleClickTabAction
{
    Detach,
    Close,
    None,
}

[JsonConverter(typeof(JsonStringEnumConverter<TabCloseButtonVisibility>))]
public enum TabCloseButtonVisibility
{
    Always,
    Hover,
    Active,
}

[JsonConverter(typeof(JsonStringEnumConverter<SplitOrientationPreference>))]
public enum SplitOrientationPreference
{
    Vertical,
    Horizontal,
}

[JsonConverter(typeof(JsonStringEnumConverter<StartupRestoreMode>))]
public enum StartupRestoreMode
{
    MetadataOnly,
    Prompt,
    AutoReattach,
}

public sealed class AppearanceSettings
{
    public ThemeMode ThemeMode { get; set; } = ThemeMode.System;
    public DensityMode DensityMode { get; set; } = DensityMode.Comfortable;
    public ReduceMotionMode ReduceMotionOverride { get; set; } = ReduceMotionMode.System;
    public bool ShowTabIcons { get; set; } = true;

    public AppearanceSettings Clone() => new()
    {
        ThemeMode = ThemeMode,
        DensityMode = DensityMode,
        ReduceMotionOverride = ReduceMotionOverride,
        ShowTabIcons = ShowTabIcons,
    };
}

public sealed class TabBehaviorSettings
{
    public MiddleClickTabAction MiddleClickAction { get; set; } = MiddleClickTabAction.Detach;
    public bool ConfirmCloseMultipleTabs { get; set; } = true;
    public TabCloseButtonVisibility ShowTabCloseButton { get; set; } = TabCloseButtonVisibility.Always;

    public TabBehaviorSettings Clone() => new()
    {
        MiddleClickAction = MiddleClickAction,
        ConfirmCloseMultipleTabs = ConfirmCloseMultipleTabs,
        ShowTabCloseButton = ShowTabCloseButton,
    };
}

public sealed class LayoutPreferences
{
    public const double MinSplitRatio = 0.2;
    public const double MaxSplitRatio = 0.8;

    public SplitOrientationPreference DefaultSplitOrientation { get; set; } = SplitOrientationPreference.Vertical;
    public double DefaultSplitRatio { get; set; } = 0.5;
    public int DividerThicknessDip { get; set; } = 4;
    public bool PersistSplitLayouts { get; set; } = true;

    public LayoutPreferences Clone() => new()
    {
        DefaultSplitOrientation = DefaultSplitOrientation,
        DefaultSplitRatio = DefaultSplitRatio,
        DividerThicknessDip = DividerThicknessDip,
        PersistSplitLayouts = PersistSplitLayouts,
    };
}

public sealed class ShortcutPreferences
{
    /// <summary>
    /// Action-name -> canonical gesture string (e.g. "Ctrl+Alt+G"), or null/empty when disabled.
    /// </summary>
    public Dictionary<string, string?> Bindings { get; set; } = CreateDefaultBindings();

    public static Dictionary<string, string?> CreateDefaultBindings() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["CaptureWindow"] = "Ctrl+Alt+G",
        ["DockActiveWindow"] = "Ctrl+Alt+D",
        ["QuickSwitcher"] = "Ctrl+Alt+P",
        ["DiagnosticExport"] = "Ctrl+Alt+Shift+D",
        ["PreviousTab"] = "Ctrl+Alt+PageUp",
        ["NextTab"] = "Ctrl+Alt+PageDown",
        ["SplitShrink"] = "Ctrl+Alt+[",
        ["SplitGrow"] = "Ctrl+Alt+]",
        ["EmergencyReleaseAll"] = "Ctrl+Alt+Shift+R",
    };

    public ShortcutPreferences Clone()
    {
        var copy = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (Bindings != null)
        {
            foreach ((string key, string? value) in Bindings)
                copy[key] = value;
        }
        return new ShortcutPreferences { Bindings = copy };
    }
}

public sealed class IntelligencePreferences
{
    public StartupRestoreMode StartupRestoreMode { get; set; } = StartupRestoreMode.MetadataOnly;
    public bool AllowTemplateAppLaunch { get; set; }
    public bool EnableAutoGroupRules { get; set; }

    public IntelligencePreferences Clone() => new()
    {
        StartupRestoreMode = StartupRestoreMode,
        AllowTemplateAppLaunch = AllowTemplateAppLaunch,
        EnableAutoGroupRules = EnableAutoGroupRules,
    };
}

/// <summary>
/// Versioned root DTO for %APPDATA%\TabDock\settings.json (schema v1).
/// All defaults are conservative and preserve existing TabDock behavior.
/// </summary>
public sealed class UserSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public AppearanceSettings Appearance { get; set; } = new();
    public TabBehaviorSettings TabBehavior { get; set; } = new();
    public LayoutPreferences Layout { get; set; } = new();
    public ShortcutPreferences Shortcuts { get; set; } = new();
    public IntelligencePreferences Intelligence { get; set; } = new();

    public UserSettings Clone() => new()
    {
        Version = Version,
        Appearance = (Appearance ?? new AppearanceSettings()).Clone(),
        TabBehavior = (TabBehavior ?? new TabBehaviorSettings()).Clone(),
        Layout = (Layout ?? new LayoutPreferences()).Clone(),
        Shortcuts = (Shortcuts ?? new ShortcutPreferences()).Clone(),
        Intelligence = (Intelligence ?? new IntelligencePreferences()).Clone(),
    };

    public void NormalizeInPlace()
    {
        Version = CurrentVersion;
        Appearance ??= new AppearanceSettings();
        TabBehavior ??= new TabBehaviorSettings();
        Layout ??= new LayoutPreferences();
        Shortcuts ??= new ShortcutPreferences();
        Intelligence ??= new IntelligencePreferences();

        if (!Enum.IsDefined(Appearance.ThemeMode))
            Appearance.ThemeMode = ThemeMode.System;
        if (!Enum.IsDefined(Appearance.DensityMode))
            Appearance.DensityMode = DensityMode.Comfortable;
        if (!Enum.IsDefined(Appearance.ReduceMotionOverride))
            Appearance.ReduceMotionOverride = ReduceMotionMode.System;

        if (!Enum.IsDefined(TabBehavior.MiddleClickAction))
            TabBehavior.MiddleClickAction = MiddleClickTabAction.Detach;
        if (!Enum.IsDefined(TabBehavior.ShowTabCloseButton))
            TabBehavior.ShowTabCloseButton = TabCloseButtonVisibility.Always;

        if (!Enum.IsDefined(Layout.DefaultSplitOrientation))
            Layout.DefaultSplitOrientation = SplitOrientationPreference.Vertical;
        if (double.IsNaN(Layout.DefaultSplitRatio) || double.IsInfinity(Layout.DefaultSplitRatio))
            Layout.DefaultSplitRatio = 0.5;
        else
            Layout.DefaultSplitRatio = Math.Clamp(Layout.DefaultSplitRatio, LayoutPreferences.MinSplitRatio, LayoutPreferences.MaxSplitRatio);
        Layout.DividerThicknessDip = Layout.DividerThicknessDip == 0 ? 0 : 4;

        if (!Enum.IsDefined(Intelligence.StartupRestoreMode))
            Intelligence.StartupRestoreMode = StartupRestoreMode.MetadataOnly;

        if (Shortcuts.Bindings == null)
        {
            Shortcuts.Bindings = ShortcutPreferences.CreateDefaultBindings();
        }
        else
        {
            var normalized = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, string? value) in ShortcutPreferences.CreateDefaultBindings())
                normalized[key] = value;
            foreach ((string key, string? value) in Shortcuts.Bindings)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    normalized[key.Trim()] = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
            Shortcuts.Bindings = normalized;
        }
    }
}

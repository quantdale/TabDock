using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Pure bidirectional mapper between runtime dual-pane layout settings and
/// <see cref="PersistedLayoutState"/> (<c>state.json</c> schema v3).
/// </summary>
public static class LayoutPersistenceMapper
{
    public static PersistedLayoutState ToPersistedLayout(
        LayoutPresetKind preset,
        double primaryRatio,
        int dividerThicknessDip,
        IReadOnlyList<Guid> memberTabIds,
        bool isRelationshipDefined)
    {
        LayoutPresetKind normalizedPreset = preset == LayoutPresetKind.DualRows
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns;
        int normalizedDivider = dividerThicknessDip == 0 ? 0 : 4;
        double normalizedRatio = LayoutGeometryEngine.ClampRatio(primaryRatio);

        return new PersistedLayoutState
        {
            Mode = isRelationshipDefined ? normalizedPreset.ToString() : LayoutPresetKind.Single.ToString(),
            Orientation = normalizedPreset == LayoutPresetKind.DualRows ? "Horizontal" : "Vertical",
            SplitRatio = normalizedRatio,
            DividerThicknessDip = normalizedDivider,
            MemberTabIds = isRelationshipDefined && memberTabIds != null
                ? new List<Guid>(memberTabIds)
                : new List<Guid>(),
        };
    }

    public static (LayoutPresetKind Preset, double PrimaryRatio, int DividerThicknessDip) ResolveDefaults(
        PersistedLayoutState? persisted,
        LayoutPreferences? preferences)
    {
        LayoutPreferences fallback = preferences ?? new LayoutPreferences();
        LayoutPresetKind defaultPreset = fallback.DefaultSplitOrientation == SplitOrientationPreference.Horizontal
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns;
        double defaultRatio = LayoutGeometryEngine.ClampRatio(fallback.DefaultSplitRatio);
        int defaultDivider = fallback.DividerThicknessDip == 0 ? 0 : 4;

        if (persisted == null)
            return (defaultPreset, defaultRatio, defaultDivider);

        LayoutPresetKind preset = defaultPreset;
        if (string.Equals(persisted.Mode, nameof(LayoutPresetKind.DualRows), StringComparison.OrdinalIgnoreCase)
            || string.Equals(persisted.Orientation, "Horizontal", StringComparison.OrdinalIgnoreCase))
        {
            preset = LayoutPresetKind.DualRows;
        }
        else if (string.Equals(persisted.Mode, nameof(LayoutPresetKind.DualColumns), StringComparison.OrdinalIgnoreCase)
            || string.Equals(persisted.Orientation, "Vertical", StringComparison.OrdinalIgnoreCase))
        {
            preset = LayoutPresetKind.DualColumns;
        }

        double ratio = LayoutGeometryEngine.ClampRatio(persisted.SplitRatio);
        int divider = persisted.DividerThicknessDip == 0 ? 0 : 4;
        return (preset, ratio, divider);
    }
}

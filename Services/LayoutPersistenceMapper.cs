using System;
using System.Collections.Generic;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Pure bidirectional mapper between runtime progressive layout composites and
/// <see cref="PersistedLayoutState"/> (<c>state.json</c> schema v3).
/// </summary>
public static class LayoutPersistenceMapper
{
    public static PersistedLayoutState ToPersistedLayout(
        LayoutPresetKind preset,
        double primaryRatio,
        int dividerThicknessDip,
        IReadOnlyList<Guid> memberTabIds,
        bool isRelationshipDefined,
        double secondaryRatio = LayoutGeometryEngine.DefaultRatio)
    {
        LayoutPresetKind normalizedPreset = NormalizeCompositePreset(preset);
        int normalizedDivider = dividerThicknessDip == 0 ? 0 : 4;
        double normalizedPrimary = LayoutGeometryEngine.ClampRatio(primaryRatio);
        double normalizedSecondary = LayoutGeometryEngine.ClampRatio(secondaryRatio);
        var members = isRelationshipDefined && memberTabIds != null
            ? new List<Guid>(memberTabIds)
            : new List<Guid>();

        var composites = new List<PersistedCompositeLayout>();
        if (isRelationshipDefined && members.Count >= 2)
        {
            composites.Add(new PersistedCompositeLayout
            {
                CompositeId = Guid.NewGuid(),
                Preset = normalizedPreset.ToString(),
                PrimaryRatio = normalizedPrimary,
                SecondaryRatio = normalizedSecondary,
                DividerThicknessDip = normalizedDivider,
                MemberTabIds = new List<Guid>(members),
            });
        }

        return new PersistedLayoutState
        {
            Mode = isRelationshipDefined ? normalizedPreset.ToString() : LayoutPresetKind.Single.ToString(),
            Orientation = IsHorizontalPrimary(normalizedPreset) ? "Horizontal" : "Vertical",
            SplitRatio = normalizedPrimary,
            SecondaryRatio = normalizedSecondary,
            DividerThicknessDip = normalizedDivider,
            MemberTabIds = members,
            Composites = composites,
        };
    }

    public static PersistedLayoutState ToPersistedLayout(
        IReadOnlyList<(Guid CompositeId, LayoutPresetKind Preset, double PrimaryRatio, double SecondaryRatio, int DividerThicknessDip, IReadOnlyList<Guid> MemberTabIds)> composites,
        LayoutPresetKind defaultPreset,
        double defaultPrimaryRatio,
        double defaultSecondaryRatio,
        int defaultDividerThicknessDip)
    {
        var claimedMembers = new HashSet<Guid>();
        var persistedComposites = new List<PersistedCompositeLayout>();

        if (composites != null)
        {
            foreach (var entry in composites)
            {
                LayoutPresetKind preset = NormalizeCompositePreset(entry.Preset);
                int required = LayoutGeometryEngine.SlotCount(preset);
                if (entry.MemberTabIds == null || entry.MemberTabIds.Count < 2)
                    continue;

                var uniqueIds = new List<Guid>(required);
                bool overlap = false;
                foreach (Guid tabId in entry.MemberTabIds)
                {
                    if (tabId == Guid.Empty || uniqueIds.Contains(tabId) || claimedMembers.Contains(tabId))
                    {
                        overlap = true;
                        break;
                    }
                    uniqueIds.Add(tabId);
                }

                if (overlap || uniqueIds.Count < 2)
                    continue;

                // Normalize preset to actual member count if needed.
                if (uniqueIds.Count != required)
                    preset = FallbackPresetForCount(uniqueIds.Count, preset);

                foreach (Guid id in uniqueIds)
                    claimedMembers.Add(id);

                persistedComposites.Add(new PersistedCompositeLayout
                {
                    CompositeId = entry.CompositeId == Guid.Empty ? Guid.NewGuid() : entry.CompositeId,
                    Preset = preset.ToString(),
                    PrimaryRatio = LayoutGeometryEngine.ClampRatio(entry.PrimaryRatio),
                    SecondaryRatio = LayoutGeometryEngine.ClampRatio(entry.SecondaryRatio),
                    DividerThicknessDip = entry.DividerThicknessDip == 0 ? 0 : 4,
                    MemberTabIds = uniqueIds,
                });
            }
        }

        if (persistedComposites.Count == 0)
        {
            LayoutPresetKind normalizedDefault = NormalizeCompositePreset(defaultPreset);
            return new PersistedLayoutState
            {
                Mode = LayoutPresetKind.Single.ToString(),
                Orientation = IsHorizontalPrimary(normalizedDefault) ? "Horizontal" : "Vertical",
                SplitRatio = LayoutGeometryEngine.ClampRatio(defaultPrimaryRatio),
                SecondaryRatio = LayoutGeometryEngine.ClampRatio(defaultSecondaryRatio),
                DividerThicknessDip = defaultDividerThicknessDip == 0 ? 0 : 4,
                MemberTabIds = new List<Guid>(),
                Composites = persistedComposites,
            };
        }

        PersistedCompositeLayout primary = persistedComposites[0];
        LayoutPresetKind primaryPreset = ParsePreset(primary.Preset, NormalizeCompositePreset(defaultPreset));
        return new PersistedLayoutState
        {
            Mode = primaryPreset.ToString(),
            Orientation = IsHorizontalPrimary(primaryPreset) ? "Horizontal" : "Vertical",
            SplitRatio = primary.PrimaryRatio,
            SecondaryRatio = primary.SecondaryRatio,
            DividerThicknessDip = primary.DividerThicknessDip,
            MemberTabIds = new List<Guid>(primary.MemberTabIds),
            Composites = persistedComposites,
        };
    }

    public static IReadOnlyList<PersistedCompositeLayout> ResolveComposites(PersistedLayoutState? persisted)
    {
        if (persisted == null)
            return Array.Empty<PersistedCompositeLayout>();

        var result = new List<PersistedCompositeLayout>();
        var claimed = new HashSet<Guid>();

        if (persisted.Composites != null && persisted.Composites.Count > 0)
        {
            foreach (PersistedCompositeLayout raw in persisted.Composites)
            {
                if (raw == null || raw.MemberTabIds == null || raw.MemberTabIds.Count < 2)
                    continue;
                if (!TrySanitizeComposite(raw, claimed, out PersistedCompositeLayout? clean))
                    continue;
                result.Add(clean!);
            }
            return result;
        }

        // Legacy 5A single-composite state.json v3 fallback.
        if (persisted.MemberTabIds != null
            && persisted.MemberTabIds.Count >= 2
            && !string.Equals(persisted.Mode, nameof(LayoutPresetKind.Single), StringComparison.OrdinalIgnoreCase))
        {
            LayoutPresetKind fallbackPreset = ParsePreset(
                persisted.Mode,
                string.Equals(persisted.Orientation, "Horizontal", StringComparison.OrdinalIgnoreCase)
                    ? LayoutPresetKind.DualRows
                    : LayoutPresetKind.DualColumns);
            var legacy = new PersistedCompositeLayout
            {
                CompositeId = Guid.NewGuid(),
                Preset = fallbackPreset.ToString(),
                PrimaryRatio = LayoutGeometryEngine.ClampRatio(persisted.SplitRatio),
                SecondaryRatio = LayoutGeometryEngine.ClampRatio(persisted.SecondaryRatio),
                DividerThicknessDip = persisted.DividerThicknessDip == 0 ? 0 : 4,
                MemberTabIds = new List<Guid>(persisted.MemberTabIds),
            };
            if (TrySanitizeComposite(legacy, claimed, out PersistedCompositeLayout? clean))
                result.Add(clean!);
        }

        return result;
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
        if (Enum.TryParse<LayoutPresetKind>(persisted.Mode, ignoreCase: true, out LayoutPresetKind parsed)
            && parsed != LayoutPresetKind.Single)
        {
            preset = parsed;
        }
        else if (string.Equals(persisted.Orientation, "Horizontal", StringComparison.OrdinalIgnoreCase))
        {
            preset = LayoutPresetKind.DualRows;
        }
        else if (string.Equals(persisted.Orientation, "Vertical", StringComparison.OrdinalIgnoreCase))
        {
            preset = LayoutPresetKind.DualColumns;
        }

        double ratio = LayoutGeometryEngine.ClampRatio(persisted.SplitRatio);
        int divider = persisted.DividerThicknessDip == 0 ? 0 : 4;
        return (preset, ratio, divider);
    }

    private static bool TrySanitizeComposite(
        PersistedCompositeLayout raw,
        HashSet<Guid> claimed,
        out PersistedCompositeLayout? clean)
    {
        clean = null;
        var members = new List<Guid>(raw.MemberTabIds.Count);
        foreach (Guid id in raw.MemberTabIds)
        {
            if (id == Guid.Empty || members.Contains(id) || claimed.Contains(id))
                return false;
            members.Add(id);
            if (members.Count == 4)
                break;
        }

        if (members.Count < 2)
            return false;

        LayoutPresetKind preset = ParsePreset(raw.Preset, FallbackPresetForCount(members.Count, LayoutPresetKind.DualColumns));
        if (LayoutGeometryEngine.SlotCount(preset) != members.Count)
            preset = FallbackPresetForCount(members.Count, preset);

        foreach (Guid id in members)
            claimed.Add(id);

        clean = new PersistedCompositeLayout
        {
            CompositeId = raw.CompositeId == Guid.Empty ? Guid.NewGuid() : raw.CompositeId,
            Preset = preset.ToString(),
            PrimaryRatio = LayoutGeometryEngine.ClampRatio(raw.PrimaryRatio),
            SecondaryRatio = LayoutGeometryEngine.ClampRatio(raw.SecondaryRatio),
            DividerThicknessDip = raw.DividerThicknessDip == 0 ? 0 : 4,
            MemberTabIds = members,
        };
        return true;
    }

    private static LayoutPresetKind ParsePreset(string? value, LayoutPresetKind fallback)
        => !string.IsNullOrWhiteSpace(value)
           && Enum.TryParse<LayoutPresetKind>(value, ignoreCase: true, out LayoutPresetKind parsed)
           && parsed != LayoutPresetKind.Single
            ? parsed
            : fallback;

    private static LayoutPresetKind NormalizeCompositePreset(LayoutPresetKind preset)
        => preset == LayoutPresetKind.Single ? LayoutPresetKind.DualColumns : preset;

    private static LayoutPresetKind FallbackPresetForCount(int memberCount, LayoutPresetKind preferred) => memberCount switch
    {
        >= 4 => LayoutPresetKind.QuadGrid,
        3 => preferred is LayoutPresetKind.TripleMainTop or LayoutPresetKind.TripleColumns
            ? preferred
            : LayoutPresetKind.TripleMainLeft,
        _ => preferred == LayoutPresetKind.DualRows
            ? LayoutPresetKind.DualRows
            : LayoutPresetKind.DualColumns,
    };

    private static bool IsHorizontalPrimary(LayoutPresetKind preset)
        => preset is LayoutPresetKind.DualRows or LayoutPresetKind.TripleMainTop;
}

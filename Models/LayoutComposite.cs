using System;
using System.Collections.Generic;

namespace TabDock.Models;

/// <summary>
/// Bounded progressive layout presets supported by TabDock's layout engine
/// (1..4 panes). Every preset maps to exact physical-pixel pane rects and
/// optional gutter dividers in <see cref="Services.LayoutGeometryEngine"/>.
/// </summary>
public enum LayoutPresetKind
{
    Single = 0,
    DualColumns = 1,    // [0 | 1]
    DualRows = 2,       // [0 / 1]
    TripleMainLeft = 3, // [0 | (1 / 2)]
    TripleMainTop = 4,  // [0 / (1 | 2)]
    TripleColumns = 5,  // [0 | 1 | 2]
    QuadGrid = 6,       // [(0 | 1) / (2 | 3)]
}

/// <summary>
/// Immutable logical description of one persistent composite layout group.
/// Replaces ad-hoc binary tuples with a single model that scales from 2-pane
/// dual splits (5A) through bounded 3/4-pane presets (5B) and multiple
/// disjoint composites per workspace (5C).
/// </summary>
public sealed record LayoutComposite(
    Guid CompositeId,
    LayoutPresetKind Preset,
    IReadOnlyList<string> SlotMemberIds,
    double PrimaryRatio,
    double SecondaryRatio,
    int DividerThicknessPx,
    string? TemporarilyMaximizedMemberId = null);

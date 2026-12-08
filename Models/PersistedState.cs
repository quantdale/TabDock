using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TabDock.Models;

/// <summary>
/// Root DTO for serializing/restoring TabDock metadata.
/// Live HWNDs are intentionally not persisted.
/// </summary>
public sealed class PersistedState
{
    public const int CurrentVersion = 3;

    public int Version { get; set; } = CurrentVersion;
    public List<PersistedGroup> Groups { get; set; } = new();
}

public sealed class PersistedCompositeLayout
{
    public Guid CompositeId { get; set; }
    public string Preset { get; set; } = nameof(LayoutPresetKind.DualColumns);
    public double PrimaryRatio { get; set; } = 0.5;
    public double SecondaryRatio { get; set; } = 0.5;
    public int DividerThicknessDip { get; set; } = 4;
    public List<Guid> MemberTabIds { get; set; } = new();

    public PersistedCompositeLayout Clone() => new()
    {
        CompositeId = CompositeId,
        Preset = Preset,
        PrimaryRatio = PrimaryRatio,
        SecondaryRatio = SecondaryRatio,
        DividerThicknessDip = DividerThicknessDip,
        MemberTabIds = MemberTabIds != null ? new List<Guid>(MemberTabIds) : new List<Guid>(),
    };
}

public sealed class PersistedLayoutState
{
    public string Mode { get; set; } = "Single";
    public string Orientation { get; set; } = "Vertical";
    public double SplitRatio { get; set; } = 0.5;
    public double SecondaryRatio { get; set; } = 0.5;
    public int DividerThicknessDip { get; set; } = 4;
    public List<Guid> MemberTabIds { get; set; } = new();
    public List<PersistedCompositeLayout> Composites { get; set; } = new();

    public PersistedLayoutState Clone()
    {
        var clonedComposites = new List<PersistedCompositeLayout>();
        if (Composites != null)
        {
            foreach (PersistedCompositeLayout item in Composites)
            {
                if (item != null)
                    clonedComposites.Add(item.Clone());
            }
        }

        return new()
        {
            Mode = Mode,
            Orientation = Orientation,
            SplitRatio = SplitRatio,
            SecondaryRatio = SecondaryRatio,
            DividerThicknessDip = DividerThicknessDip,
            MemberTabIds = MemberTabIds != null ? new List<Guid>(MemberTabIds) : new List<Guid>(),
            Composites = clonedComposites,
        };
    }
}

public sealed class PersistedGroup
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string AccentColor { get; set; } = string.Empty;
    public int ActiveIndex { get; set; }
    public Guid? TemplateId { get; set; }
    public PersistedLayoutState? Layout { get; set; }
    public DateTimeOffset? LastActiveUtc { get; set; }
    public List<PersistedTab> Tabs { get; set; } = new();
}

public sealed class PersistedTab
{
    public Guid TabId { get; set; }
    public bool IsPinned { get; set; }
    public string ExePath { get; set; } = string.Empty;
    public string WindowClass { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public string MatchTitleHint { get; set; } = string.Empty;
    public string CustomLabel { get; set; } = string.Empty;
    public string? TemplateSlotId { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
    public bool WasMaximized { get; set; }
}

/// <summary>One hidden shepherded guest tracked for crash recovery (see WindowShepherdService.RescueOrphanedWindows).</summary>
public sealed class HiddenWindowEntry
{
    public long Hwnd { get; set; }
    public uint Pid { get; set; }
    public uint WindowThreadId { get; set; }
    /// <summary>Per-capture HWND property token used to reject same-process HWND recycling during rescue.</summary>
    public long WindowIdentityToken { get; set; }
    public string ExePath { get; set; } = string.Empty;
    public string ClassName { get; set; } = string.Empty;
    public long ProcessStartTimeUtcTicks { get; set; }
    public bool OriginallyVisible { get; set; }
    public bool HasOriginalPlacement { get; set; }
    public uint OriginalPlacementFlags { get; set; }
    public int OriginalShowCommand { get; set; }
    public int OriginalMinPositionX { get; set; }
    public int OriginalMinPositionY { get; set; }
    public int OriginalMaxPositionX { get; set; }
    public int OriginalMaxPositionY { get; set; }
    public int OriginalNormalLeft { get; set; }
    public int OriginalNormalTop { get; set; }
    public int OriginalNormalRight { get; set; }
    public int OriginalNormalBottom { get; set; }
    public bool HasOriginalTransitionsState { get; set; }
    public bool OriginalTransitionsDisabled { get; set; }

    /// <summary>
    /// Durable marker used for the tiny self-hide transition window. Rescue
    /// consumes an entry with this marker without showing the guest, even if
    /// the subsequent clear was interrupted by a hard kill.
    /// </summary>
    public bool DoNotRescue { get; set; }
}

/// <summary>Root DTO for %APPDATA%\TabDock\hidden-windows.json.</summary>
public sealed class HiddenWindowJournalFile
{
    /// <summary>
    /// v1: original minimal HWND/PID/executable journal with no explicit
    /// version field. v2: full presentation and process-start journal from
    /// the deep-audit remediation. v3: v2 plus GUI-thread and per-capture
    /// HWND-generation identity fields.
    /// </summary>
    public const int CurrentVersion = 3;

    public const int LegacyMinimalVersion = 1;
    public const int PresentationIdentityVersion = 2;

    public int Version { get; set; } = CurrentVersion;
    public List<HiddenWindowEntry> Entries { get; set; } = new();

    /// <summary>
    /// Durable source-instance identity: one GUID per journal-file generation.
    /// Assigned when a journal file is created from empty and kept stable for
    /// every subsequent write of that same file. Pending-recovery resolution
    /// ledgers key on this id so byte-identical pending evidence produced by a
    /// LATER journal generation is never mistaken for already-resolved
    /// evidence. Nullable so journals written before this field existed
    /// deserialize unchanged; those files fall back to the legacy
    /// content-fingerprint matching in PendingRecoveryService.
    /// </summary>
    public string? SourceInstanceId { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(PersistedState))]
[JsonSerializable(typeof(PersistedLayoutState))]
[JsonSerializable(typeof(PersistedCompositeLayout))]
[JsonSerializable(typeof(PersistedGroup))]
[JsonSerializable(typeof(PersistedTab))]
[JsonSerializable(typeof(HiddenWindowJournalFile))]
[JsonSerializable(typeof(UserSettings))]
[JsonSerializable(typeof(WorkspaceTemplatesDocument))]
[JsonSerializable(typeof(WorkspaceTemplate))]
[JsonSerializable(typeof(WorkspaceTemplateSlot))]
[JsonSerializable(typeof(WorkspaceRule))]
public partial class TabDockJsonContext : JsonSerializerContext
{
}

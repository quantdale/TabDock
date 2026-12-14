using System;
using System.Collections.Generic;
using System.Linq;

namespace TabDock.Models;

/// <summary>
/// A logical application slot inside a reusable workspace template.
/// Never stores live HWNDs; records only durable application identity and
/// opt-in structured launch metadata (AllowLaunch defaults to false).
/// </summary>
public sealed class WorkspaceTemplateSlot
{
    public string SlotId { get; set; } = Guid.NewGuid().ToString("N");
    public string ExePath { get; set; } = string.Empty;
    public string WindowClass { get; set; } = string.Empty;
    public string TitleHint { get; set; } = string.Empty;
    public string CustomLabel { get; set; } = string.Empty;
    public bool IsPinned { get; set; }
    public string? PreferredMonitorHint { get; set; }
    public int? PreferredPaneIndex { get; set; }

    /// <summary>
    /// Explicit per-slot launch authorization. Defaults to false and is
    /// forcibly reset to false on any import, migration, or partial salvage.
    /// </summary>
    public bool AllowLaunch { get; set; }

    /// <summary>
    /// Structured argument list for ProcessStartInfo.ArgumentList when
    /// AllowLaunch is explicitly enabled. Never an arbitrary shell command string.
    /// </summary>
    public List<string> LaunchArguments { get; set; } = new();

    /// <summary>Optional validated working directory for structured launching.</summary>
    public string? WorkingDirectory { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayLabel => !string.IsNullOrWhiteSpace(CustomLabel)
        ? CustomLabel
        : !string.IsNullOrWhiteSpace(TitleHint)
            ? TitleHint
            : string.IsNullOrWhiteSpace(ExePath)
                ? "Window slot"
                : System.IO.Path.GetFileName(ExePath);

    public WorkspaceTemplateSlot Clone() => new()
    {
        SlotId = SlotId,
        ExePath = ExePath,
        WindowClass = WindowClass,
        TitleHint = TitleHint,
        CustomLabel = CustomLabel,
        IsPinned = IsPinned,
        PreferredMonitorHint = PreferredMonitorHint,
        PreferredPaneIndex = PreferredPaneIndex,
        AllowLaunch = AllowLaunch,
        LaunchArguments = LaunchArguments != null ? new List<string>(LaunchArguments) : new List<string>(),
        WorkingDirectory = WorkingDirectory,
    };

    public void NormalizeInPlace()
    {
        if (string.IsNullOrWhiteSpace(SlotId))
            SlotId = Guid.NewGuid().ToString("N");
        else
            SlotId = SlotId.Trim();

        ExePath = string.IsNullOrWhiteSpace(ExePath) ? string.Empty : ExePath.Trim();
        WindowClass = string.IsNullOrWhiteSpace(WindowClass) ? string.Empty : WindowClass.Trim();
        TitleHint = string.IsNullOrWhiteSpace(TitleHint) ? string.Empty : TitleHint.Trim();
        CustomLabel = string.IsNullOrWhiteSpace(CustomLabel) ? string.Empty : CustomLabel.Trim();
        PreferredMonitorHint = string.IsNullOrWhiteSpace(PreferredMonitorHint) ? null : PreferredMonitorHint.Trim();
        WorkingDirectory = string.IsNullOrWhiteSpace(WorkingDirectory) ? null : WorkingDirectory.Trim();

        if (PreferredPaneIndex is < 0 or > 3)
            PreferredPaneIndex = null;

        if (LaunchArguments == null)
        {
            LaunchArguments = new List<string>();
        }
        else
        {
            LaunchArguments = LaunchArguments
                .Where(arg => arg != null)
                .ToList();
        }
    }

    public static WorkspaceTemplateSlot FromPersistedTab(PersistedTabMetadata tab)
    {
        var slot = new WorkspaceTemplateSlot
        {
            SlotId = string.IsNullOrWhiteSpace(tab.TemplateSlotId) ? Guid.NewGuid().ToString("N") : tab.TemplateSlotId,
            ExePath = tab.ExePath,
            WindowClass = tab.WindowClass,
            TitleHint = !string.IsNullOrWhiteSpace(tab.MatchTitleHint) ? tab.MatchTitleHint : tab.OriginalTitle,
            CustomLabel = tab.CustomLabel,
            IsPinned = tab.IsPinned,
            AllowLaunch = false,
        };
        slot.NormalizeInPlace();
        return slot;
    }

    public static WorkspaceTemplateSlot FromCapturedWindow(CapturedWindow window)
    {
        var slot = new WorkspaceTemplateSlot
        {
            SlotId = Guid.NewGuid().ToString("N"),
            ExePath = window.ExePath,
            WindowClass = window.OriginalClassName,
            TitleHint = window.OriginalTitle,
            CustomLabel = window.CustomLabel,
            IsPinned = window.IsPinned,
            AllowLaunch = false,
        };
        slot.NormalizeInPlace();
        return slot;
    }
}

/// <summary>
/// User-authored reusable workspace blueprint stored in templates.json (v1).
/// Cleanly separated from transient live session state (state.json).
/// </summary>
public sealed class WorkspaceTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Template";
    public string AccentColor { get; set; } = "#2196F3";
    public string PreferredLayoutPreset { get; set; } = "Single";
    public string? PreferredMonitorHint { get; set; }
    public string? Shortcut { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<WorkspaceTemplateSlot> Slots { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public string SlotCountSummary
    {
        get
        {
            int count = Slots?.Count ?? 0;
            return count switch
            {
                0 => "Empty",
                1 => "1 app",
                _ => $"{count} apps",
            };
        }
    }

    public WorkspaceTemplate Clone() => new()
    {
        Id = Id,
        Name = Name,
        AccentColor = AccentColor,
        PreferredLayoutPreset = PreferredLayoutPreset,
        PreferredMonitorHint = PreferredMonitorHint,
        Shortcut = Shortcut,
        CreatedUtc = CreatedUtc,
        UpdatedUtc = UpdatedUtc,
        Slots = Slots != null ? Slots.Select(s => s.Clone()).ToList() : new List<WorkspaceTemplateSlot>(),
    };

    public void NormalizeInPlace()
    {
        if (Id == Guid.Empty)
            Id = Guid.NewGuid();
        Name = string.IsNullOrWhiteSpace(Name) ? "Template" : Name.Trim();
        AccentColor = string.IsNullOrWhiteSpace(AccentColor) ? "#2196F3" : AccentColor.Trim();
        PreferredLayoutPreset = string.IsNullOrWhiteSpace(PreferredLayoutPreset) ? "Single" : PreferredLayoutPreset.Trim();
        PreferredMonitorHint = string.IsNullOrWhiteSpace(PreferredMonitorHint) ? null : PreferredMonitorHint.Trim();
        Shortcut = string.IsNullOrWhiteSpace(Shortcut) ? null : Shortcut.Trim();
        if (CreatedUtc == default)
            CreatedUtc = DateTimeOffset.UtcNow;
        if (UpdatedUtc == default)
            UpdatedUtc = CreatedUtc;

        if (Slots == null)
        {
            Slots = new List<WorkspaceTemplateSlot>();
        }
        else
        {
            var seenSlotIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clean = new List<WorkspaceTemplateSlot>(Slots.Count);
            foreach (WorkspaceTemplateSlot? slot in Slots)
            {
                if (slot == null)
                    continue;
                slot.NormalizeInPlace();
                while (!seenSlotIds.Add(slot.SlotId))
                    slot.SlotId = Guid.NewGuid().ToString("N");
                clean.Add(slot);
            }
            Slots = clean;
        }
    }

    public void ForceDisableLaunch()
    {
        if (Slots == null)
            return;
        foreach (WorkspaceTemplateSlot slot in Slots)
            slot.AllowLaunch = false;
    }
}

/// <summary>
/// Versioned root DTO for %APPDATA%\TabDock\templates.json (schema v1).
/// </summary>
public sealed class WorkspaceTemplatesDocument
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<WorkspaceTemplate> Templates { get; set; } = new();
    public List<WorkspaceRule> Rules { get; set; } = new();

    public WorkspaceTemplatesDocument Clone() => new()
    {
        Version = Version,
        Templates = Templates != null ? Templates.Select(t => t.Clone()).ToList() : new List<WorkspaceTemplate>(),
        Rules = Rules != null ? Rules.Select(r => r.Clone()).ToList() : new List<WorkspaceRule>(),
    };

    public void NormalizeInPlace()
    {
        Version = CurrentVersion;

        if (Templates == null)
        {
            Templates = new List<WorkspaceTemplate>();
        }
        else
        {
            var seenIds = new HashSet<Guid>();
            var cleanTemplates = new List<WorkspaceTemplate>(Templates.Count);
            foreach (WorkspaceTemplate? template in Templates)
            {
                if (template == null)
                    continue;
                template.NormalizeInPlace();
                if (!seenIds.Add(template.Id))
                    template.Id = Guid.NewGuid();
                cleanTemplates.Add(template);
            }
            Templates = cleanTemplates;
        }

        if (Rules == null)
        {
            Rules = new List<WorkspaceRule>();
        }
        else
        {
            var seenRuleIds = new HashSet<Guid>();
            var cleanRules = new List<WorkspaceRule>(Rules.Count);
            foreach (WorkspaceRule? rule in Rules)
            {
                if (rule == null)
                    continue;
                rule.NormalizeInPlace();
                if (!seenRuleIds.Add(rule.Id))
                    rule.Id = Guid.NewGuid();
                cleanRules.Add(rule);
            }
            Rules = cleanRules;
        }
    }

    /// <summary>
    /// Security boundary for imported, migrated, or partially salvaged
    /// documents: forcibly disables all slot launching and all rules so
    /// untrusted/damaged files can never silently authorize execution or
    /// background capture.
    /// </summary>
    public void ForceResetUnsafeAutomationFlags()
    {
        if (Templates != null)
        {
            foreach (WorkspaceTemplate template in Templates)
                template.ForceDisableLaunch();
        }
        if (Rules != null)
        {
            foreach (WorkspaceRule rule in Rules)
                rule.ResetUnsafeFlags();
        }
    }
}

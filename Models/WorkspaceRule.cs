using System;
using System.Text.Json.Serialization;

namespace TabDock.Models;

[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceRuleMode>))]
public enum WorkspaceRuleMode
{
    Suggest,
    AutoGroup,
}

/// <summary>
/// User-authored optional workspace automation rule persisted inside
/// templates.json. All rules default to disabled (Enabled = false) and
/// Suggest mode so TabDock never silently captures windows without explicit
/// user opt-in.
/// </summary>
public sealed class WorkspaceRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string ExePath { get; set; } = string.Empty;
    public string WindowClass { get; set; } = string.Empty;
    public string TitleContains { get; set; } = string.Empty;
    public Guid? TargetTemplateId { get; set; }
    public Guid? TargetGroupId { get; set; }
    public WorkspaceRuleMode Mode { get; set; } = WorkspaceRuleMode.Suggest;
    public bool Enabled { get; set; }

    public WorkspaceRule Clone() => new()
    {
        Id = Id,
        Name = Name,
        ExePath = ExePath,
        WindowClass = WindowClass,
        TitleContains = TitleContains,
        TargetTemplateId = TargetTemplateId,
        TargetGroupId = TargetGroupId,
        Mode = Mode,
        Enabled = Enabled,
    };

    public void NormalizeInPlace()
    {
        if (Id == Guid.Empty)
            Id = Guid.NewGuid();
        Name = string.IsNullOrWhiteSpace(Name) ? "Rule" : Name.Trim();
        ExePath = string.IsNullOrWhiteSpace(ExePath) ? string.Empty : ExePath.Trim();
        WindowClass = string.IsNullOrWhiteSpace(WindowClass) ? string.Empty : WindowClass.Trim();
        TitleContains = string.IsNullOrWhiteSpace(TitleContains) ? string.Empty : TitleContains.Trim();
        if (!Enum.IsDefined(Mode))
            Mode = WorkspaceRuleMode.Suggest;
    }

    public void ResetUnsafeFlags()
    {
        Enabled = false;
    }
}

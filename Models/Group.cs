using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TabDock.Models;

/// <summary>
/// A flat tab group. Members are live captured windows; there is no nesting.
/// PersistedTabMetadata holds the layout intent across reboots (HWNDs are not
/// stable, so live re-attachment is intentionally not attempted automatically).
/// Every group is captured via WindowShepherdService: the guest stays an
/// unmodified top-level window; the container positions, shows, hides, and
/// z-orders it instead of adopting it (docs/internal/deep-audit-2026-07-17.md,
/// section 6). There used to be a second, reparenting-based backend
/// (WindowCaptureService); it was deleted because cross-process SetParent +
/// AttachThreadInput is what caused the recurring keyboard-input bugs — see
/// the audit doc for the full root-cause analysis.
/// </summary>
public sealed class Group : INotifyPropertyChanged
{
    private string _name = "Group";
    private string _accentColor = "#2196F3";
    private int _activeIndex;

    public Group()
    {
        Members.CollectionChanged += (_, _) => NotifyWorkspaceStatusChanged();
    }

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string AccentColor
    {
        get => _accentColor;
        set => SetProperty(ref _accentColor, value);
    }

    public int ActiveIndex
    {
        get => _activeIndex;
        set
        {
            if (value < 0 && Members.Count > 0)
                value = 0;
            if (value >= Members.Count)
                value = Members.Count - 1;
            SetProperty(ref _activeIndex, value);
        }
    }

    /// <summary>
    /// Live captured windows currently in this group.
    /// </summary>
    public ObservableCollection<CapturedWindow> Members { get; } = new();

    /// <summary>
    /// Saved layout intent from restore or a pre-emergency-release snapshot.
    /// HWNDs are not restored; this metadata supports later re-population.
    /// </summary>
    public List<PersistedTabMetadata> PersistedTabs { get; } = new();

    /// <summary>
    /// Whether this group represents actual tab/layout intent. A newly
    /// created group is an interactive shell until its first live member is
    /// captured; restored groups retain this flag through their persisted tab
    /// metadata even though their HWNDs are not restored automatically.
    /// </summary>
    public bool HasMaterializedTabs => Members.Count > 0 || PersistedTabs.Count > 0;

    /// <summary>
    /// True when this workspace currently has no live captured windows but
    /// holds saved tab metadata from a prior session that can be restored.
    /// </summary>
    public bool HasSavedTabsToRestore => Members.Count == 0 && PersistedTabs.Count > 0;

    /// <summary>
    /// Accurate singular/plural live-vs-saved status text for dashboard rows
    /// (e.g. "1 window", "2 windows", "3 saved", or "Empty").
    /// </summary>
    public string WorkspaceStatusSummary
    {
        get
        {
            if (Members.Count > 0)
                return Members.Count == 1 ? "1 window" : $"{Members.Count} windows";
            if (PersistedTabs.Count > 0)
                return PersistedTabs.Count == 1 ? "1 saved" : $"{PersistedTabs.Count} saved";
            return "Empty";
        }
    }

    internal void NotifyWorkspaceStatusChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasMaterializedTabs)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSavedTabsToRestore)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WorkspaceStatusSummary)));
    }

    /// <summary>
    /// The active-tab index saved from the previous session, kept alongside
    /// <see cref="PersistedTabs"/> and for exactly the same reason: a restored
    /// group has no live <see cref="Members"/>, so assigning the loaded index to
    /// <see cref="ActiveIndex"/> is clamped straight to -1 against an empty
    /// collection, and the next (debounced, frequent) save wrote that -1 back —
    /// discarding the intent on the first restore instead of carrying it forward.
    /// Written back verbatim by PersistenceService while the group is unpopulated.
    /// </summary>
    public int PersistedActiveIndex { get; set; }

    /// <summary>Optional template blueprint association (schema v3+).</summary>
    public Guid? TemplateId { get; set; }

    /// <summary>Optional persisted layout intent (schema v3+).</summary>
    public PersistedLayoutState? PersistedLayout { get; set; }

    /// <summary>Last active timestamp for workspace metadata (schema v3+).</summary>
    public DateTimeOffset? LastActiveUtc { get; set; }

    /// <summary>
    /// During emergency teardown, PersistedTabs holds the complete pre-release
    /// layout. A remaining RecoveryPending subset must not replace that intent.
    /// New live admission retires this session-only snapshot authority.
    /// </summary>
    internal bool HasEmergencyLayoutSnapshot { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (!Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

/// <summary>
/// Serializable snapshot of a tab's metadata (no HWND).
/// </summary>
public sealed class PersistedTabMetadata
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

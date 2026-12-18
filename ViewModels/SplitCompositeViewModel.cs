using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Media;
using TabDock.Models;

namespace TabDock.ViewModels;

/// <summary>
/// Presentation-only wrapper that projects a 2..4-pane layout composite into
/// ONE tab-strip item (<c>[ A | B ]</c>, <c>[ A | B | C ]</c>, etc.) instead of
/// unrelated ordinary tabs. The captured windows keep their own domain identity
/// (separate <see cref="CapturedWindow"/> / <see cref="TabViewModel"/>); this
/// class only renders them as a single visual slot. The composite occupies the
/// visual position of its primary (slot 0 / LEFT) member while sibling members'
/// ordinary tab representations are suppressed (see GroupViewModel.DisplayTabs).
/// </summary>
public sealed class SplitCompositeViewModel : ViewModelBase
{
    private readonly TabViewModel[] _members;

    public SplitCompositeViewModel(TabViewModel left, TabViewModel right)
        : this(Guid.Empty, LayoutPresetKind.DualColumns, new[]
        {
            left ?? throw new ArgumentNullException(nameof(left)),
            right ?? throw new ArgumentNullException(nameof(right)),
        })
    {
    }

    public SplitCompositeViewModel(
        Guid compositeId,
        LayoutPresetKind preset,
        IReadOnlyList<TabViewModel> members)
    {
        if (members == null)
            throw new ArgumentNullException(nameof(members));
        if (members.Count < 2 || members.Count > 4)
            throw new ArgumentException("A composite requires between 2 and 4 members.", nameof(members));

        CompositeId = compositeId;
        Preset = preset;
        _members = new TabViewModel[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            _members[i] = members[i] ?? throw new ArgumentNullException(nameof(members));
            _members[i].PropertyChanged += Member_PropertyChanged;
        }
    }

    public Guid CompositeId { get; }
    public LayoutPresetKind Preset { get; }
    public IReadOnlyList<TabViewModel> Members => _members;

    /// <summary>The member rendered in slot 0 (LEFT/TOP).</summary>
    public TabViewModel Left => _members[0];

    /// <summary>The member rendered in slot 1 (RIGHT/BOTTOM).</summary>
    public TabViewModel Right => _members[1];

    /// <summary>Optional slot 2 member for 3- and 4-pane layouts.</summary>
    public TabViewModel? Third => _members.Length > 2 ? _members[2] : null;

    /// <summary>Optional slot 3 member for 4-pane layouts.</summary>
    public TabViewModel? Fourth => _members.Length > 3 ? _members[3] : null;

    public bool HasThird => _members.Length > 2;
    public bool HasFourth => _members.Length > 3;

    // Binding-safe flat properties for optional 3rd/4th slots so WPF never
    // logs a null-path binding trace on 2-pane splits under TABDOCK_TRACE_BINDINGS=1.
    public string ThirdTitle => Third?.Title ?? string.Empty;
    public string FourthTitle => Fourth?.Title ?? string.Empty;
    public ImageSource? ThirdIcon => Third?.Icon;
    public ImageSource? FourthIcon => Fourth?.Icon;
    public bool ThirdIsActive => Third?.IsActive ?? false;
    public bool FourthIsActive => Fourth?.IsActive ?? false;
    public bool ThirdIsRenaming => Third?.IsRenaming ?? false;
    public bool FourthIsRenaming => Fourth?.IsRenaming ?? false;
    public bool ThirdIsPinned => Third?.IsPinned ?? false;
    public bool FourthIsPinned => Fourth?.IsPinned ?? false;
    public string ThirdAutomationName => Third?.AutomationName ?? string.Empty;
    public string FourthAutomationName => Fourth?.AutomationName ?? string.Empty;
    public string ThirdCloseButtonAutomationName => Third?.CloseButtonAutomationName ?? string.Empty;
    public string FourthCloseButtonAutomationName => Fourth?.CloseButtonAutomationName ?? string.Empty;

    public TabViewModel? MemberAt(int index)
        => index >= 0 && index < _members.Length ? _members[index] : null;

    /// <summary>Accessible name that distinguishes the composite's members.</summary>
    public string AutomationName => _members.Length == 2
        ? $"Split tab: LEFT {Left.Title}; RIGHT {Right.Title}"
        : $"Split tab ({_members.Length} panes): " + string.Join("; ", _members.Select((m, i) => $"Pane {i + 1} {m.Title}"));

    /// <summary>
    /// Stable UI Automation identifier for the generated ListBoxItem. Keeping
    /// this on the item data, rather than only on a nested Border, makes the
    /// composite discoverable while it is dormant as well as presented.
    /// </summary>
    public string AutomationId => "SplitCompositeItem";

    private bool _isActive;

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    internal void RefreshActiveState()
    {
        bool anyActive = false;
        for (int i = 0; i < _members.Length; i++)
        {
            if (_members[i].IsActive)
            {
                anyActive = true;
                break;
            }
        }
        IsActive = anyActive;
        OnPropertyChanged(nameof(AutomationName));
        if (HasThird)
            OnPropertyChanged(nameof(ThirdIsActive));
        if (HasFourth)
            OnPropertyChanged(nameof(FourthIsActive));
    }

    private void Member_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.Title) or nameof(TabViewModel.AutomationName))
        {
            OnPropertyChanged(nameof(AutomationName));
            if (ReferenceEquals(sender, Third))
            {
                OnPropertyChanged(nameof(ThirdTitle));
                OnPropertyChanged(nameof(ThirdAutomationName));
                OnPropertyChanged(nameof(ThirdCloseButtonAutomationName));
            }
            else if (ReferenceEquals(sender, Fourth))
            {
                OnPropertyChanged(nameof(FourthTitle));
                OnPropertyChanged(nameof(FourthAutomationName));
                OnPropertyChanged(nameof(FourthCloseButtonAutomationName));
            }
        }
        else if (e.PropertyName == nameof(TabViewModel.Icon))
        {
            if (ReferenceEquals(sender, Third))
                OnPropertyChanged(nameof(ThirdIcon));
            else if (ReferenceEquals(sender, Fourth))
                OnPropertyChanged(nameof(FourthIcon));
        }
        else if (e.PropertyName == nameof(TabViewModel.IsActive))
        {
            if (ReferenceEquals(sender, Third))
                OnPropertyChanged(nameof(ThirdIsActive));
            else if (ReferenceEquals(sender, Fourth))
                OnPropertyChanged(nameof(FourthIsActive));
        }
        else if (e.PropertyName == nameof(TabViewModel.IsRenaming))
        {
            if (ReferenceEquals(sender, Third))
                OnPropertyChanged(nameof(ThirdIsRenaming));
            else if (ReferenceEquals(sender, Fourth))
                OnPropertyChanged(nameof(FourthIsRenaming));
        }
        else if (e.PropertyName == nameof(TabViewModel.IsPinned))
        {
            if (ReferenceEquals(sender, Third))
                OnPropertyChanged(nameof(ThirdIsPinned));
            else if (ReferenceEquals(sender, Fourth))
                OnPropertyChanged(nameof(FourthIsPinned));
        }
    }

    /// <summary>Stops the projection from retaining member listeners after split exit.</summary>
    internal void Detach()
    {
        for (int i = 0; i < _members.Length; i++)
            _members[i].PropertyChanged -= Member_PropertyChanged;
    }
}

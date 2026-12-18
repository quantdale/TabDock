using System;
using System.Windows.Input;
using System.Windows.Media;
using TabDock.Models;
using TabDock.Services;

namespace TabDock.ViewModels;

public sealed class TabViewModel : ViewModelBase
{
    private bool _isActive;
    private bool _isRenaming;
    private ImageSource? _icon;

    public CapturedWindow Model { get; }

    public string Title => Model.DisplayLabel;

    public bool IsPinned => Model.IsPinned;

    public bool HasCustomLabel => !string.IsNullOrWhiteSpace(Model.CustomLabel);

    /// <summary>Target-specific accessible name for the tab-strip item.</summary>
    public string AutomationName => $"Tab {Title}";

    /// <summary>Target-specific accessible name for the inline pop-out button.</summary>
    public string CloseButtonAutomationName => $"Pop out {Title}";

    /// <summary>
    /// Stable UI Automation identifier for an ordinary tab-strip item. The
    /// container style binds this value to the generated ListBoxItem so the
    /// driver can distinguish ordinary tabs from the split projection.
    /// </summary>
    public string AutomationId => "TabItem";

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool IsRenaming
    {
        get => _isRenaming;
        set => SetProperty(ref _isRenaming, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetProperty(ref _icon, value);
    }

    public ImageSource? PreviewSnapshot => Model.PreviewSnapshot;

    public bool HasPreviewSnapshot => Model.PreviewSnapshot != null;

    public string PreviewStatusLabel => Model.WasCapturedMinimized && Model.PreviewSnapshot == null
        ? "Minimized"
        : string.Empty;

    public ICommand PopOutCommand { get; }
    public ICommand CloseWindowCommand { get; }

    public event EventHandler<TabViewModel>? PopOutRequested;
    public event EventHandler<TabViewModel>? CloseWindowRequested;

    public TabViewModel(CapturedWindow model)
    {
        Model = model;
        PopOutCommand = new RelayCommand(_ => PopOutRequested?.Invoke(this, this));
        CloseWindowCommand = new RelayCommand(_ => CloseWindowRequested?.Invoke(this, this));
    }

    public void RefreshTitle()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AutomationName));
        OnPropertyChanged(nameof(CloseButtonAutomationName));
        OnPropertyChanged(nameof(HasCustomLabel));
    }

    public void RefreshPinnedState()
    {
        OnPropertyChanged(nameof(IsPinned));
    }
}

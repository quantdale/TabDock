using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using TabDock.Infrastructure;
using TabDock.Services;
using TabDock.ViewModels;

namespace TabDock.Views;

/// <summary>
/// Modal dialog that lets the user pick top-level windows to capture into a workspace.
/// </summary>
public partial class CapturePickerWindow : Window
{
    private readonly CapturePickerViewModel _viewModel;

    public CapturePickerResult? Result { get; private set; }

    public CapturePickerWindow(CapturePickerViewModel viewModel)
        : this(viewModel, null)
    {
    }

    internal CapturePickerWindow(CapturePickerViewModel viewModel, ResourceDictionary? resources)
    {
        if (resources != null)
            Resources.MergedDictionaries.Add(resources);
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        SourceInitialized += (_, _) => WindowChromeTheme.ApplyTheme(this, ThemeService.ActiveTheme);
        Loaded += (_, _) => SearchBox.Focus();

        viewModel.GroupingRequested += OnGroupingRequested;
        viewModel.Canceled += OnCanceled;
        MotionProfile.PlayEntrance((FrameworkElement)Content);
    }

    private void OnGroupingRequested(object? sender, EventArgs e)
    {
        var selected = _viewModel.Windows
            .Where(w => w.IsSelected)
            .Select(w => w.ToCaptureTarget())
            .ToList();
        Guid targetGroupId = _viewModel.SelectedGroupOption?.Id ?? Guid.Empty;

        Result = new CapturePickerResult
        {
            SelectedTargets = selected,
            TargetGroupId = targetGroupId,
        };

        DialogResult = true;
        Close();
    }

    private void OnCanceled(object? sender, EventArgs e)
    {
        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.GroupingRequested -= OnGroupingRequested;
        _viewModel.Canceled -= OnCanceled;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}

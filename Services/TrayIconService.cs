using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace TabDock.Services;

/// <summary>
/// Native Win32 <c>Shell_NotifyIconW</c> system tray service with zero external
/// dependencies and zero WinForms DPI-mode side effects. Pairs the native tray
/// icon with a themed dark/light WPF <see cref="ContextMenu"/> and automatically
/// re-registers the icon if <c>explorer.exe</c> restarts (<c>TaskbarCreated</c>).
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint TrayCallbackMessage = 0x8001; // WM_APP + 1
    private const uint TrayIconId = 1;

    private readonly LoggingService _log;
    private HwndSource? _messageSource;
    private HwndSourceHook? _hook;
    private uint _taskbarCreatedMessage;
    private IntPtr _iconHandle;
    private bool _iconAdded;
    private bool _disposed;
    private ContextMenu? _contextMenu;

    public bool IsActive => _iconAdded && !_disposed;

    public event EventHandler? OpenDashboardRequested;
    public event EventHandler? CaptureWindowsRequested;
    public event EventHandler? DockActiveWindowRequested;
    public event EventHandler? QuickSwitcherRequested;
    public event EventHandler? EmergencyUndockAllRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(LoggingService log)
    {
        _log = log;
    }

    public bool Initialize(string tooltip = "TabDock")
    {
        if (_disposed)
            return false;
        if (_iconAdded)
            return true;

        try
        {
            var parameters = new HwndSourceParameters("TabDockTraySink")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ParentWindow = IntPtr.Zero,
            };
            _messageSource = new HwndSource(parameters);
            _hook = WndProc;
            _messageSource.AddHook(_hook);
            _taskbarCreatedMessage = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

            _iconHandle = LoadApplicationIconHandle();
            _contextMenu = BuildContextMenu();

            if (!AddNotifyIcon(tooltip))
            {
                _log.Log($"TRAY[init-failed] Shell_NotifyIconW(NIM_ADD) failed: {NativeMethods.FormatLastError()}");
                CleanupResources();
                return false;
            }

            _iconAdded = true;
            _log.Log("TRAY[init] Native Win32 system tray icon registered.");
            return true;
        }
        catch (Exception ex)
        {
            _log.LogException("TrayIconService.Initialize", ex);
            CleanupResources();
            return false;
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_iconAdded || _disposed || _messageSource == null || _messageSource.Handle == IntPtr.Zero)
            return;

        var data = CreateNotifyIconData(tooltip);
        data.uFlags = NativeMethods.NIF_TIP;
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    private bool AddNotifyIcon(string tooltip)
    {
        if (_messageSource == null || _messageSource.Handle == IntPtr.Zero)
            return false;

        var data = CreateNotifyIconData(tooltip);
        data.uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP;
        if (!NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data))
            return false;

        data.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_SETVERSION, ref data);
        return true;
    }

    private NativeMethods.NOTIFYICONDATAW CreateNotifyIconData(string tooltip)
    {
        string safeTip = string.IsNullOrWhiteSpace(tooltip) ? "TabDock" : tooltip;
        if (safeTip.Length > 127)
            safeTip = safeTip[..127];

        return new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _messageSource?.Handle ?? IntPtr.Zero,
            uID = TrayIconId,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = _iconHandle,
            szTip = safeTip,
        };
    }

    private static IntPtr LoadApplicationIconHandle()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                if (NativeMethods.ExtractIconEx(exePath, 0, out IntPtr large, out IntPtr small, 1) > 0)
                {
                    if (small != IntPtr.Zero)
                    {
                        if (large != IntPtr.Zero)
                            NativeMethods.DestroyIcon(large);
                        return small;
                    }
                    if (large != IntPtr.Zero)
                        return large;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"TrayIconService icon load fallback: {ex.Message}");
        }

        return NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION);
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        if (Application.Current?.TryFindResource("TdContextMenuStyle") is Style menuStyle)
            menu.Style = menuStyle;

        Style? itemStyle = Application.Current?.TryFindResource("TdMenuItemStyle") as Style;

        MenuItem MakeItem(string header, string? shortcut, EventHandler? handler, bool isBold = false)
        {
            var item = new MenuItem
            {
                Header = header,
                InputGestureText = shortcut ?? string.Empty,
                FontWeight = isBold ? FontWeights.SemiBold : FontWeights.Normal,
            };
            if (itemStyle != null)
                item.Style = itemStyle;
            item.Click += (_, _) => handler?.Invoke(this, EventArgs.Empty);
            return item;
        }

        menu.Items.Add(MakeItem("Open Dashboard", null, (s, e) => OpenDashboardRequested?.Invoke(this, EventArgs.Empty), isBold: true));
        menu.Items.Add(MakeItem("Capture Windows…", "Ctrl+Alt+G", (s, e) => CaptureWindowsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(MakeItem("Dock Active Window", "Ctrl+Alt+D", (s, e) => DockActiveWindowRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(MakeItem("Quick Switcher…", "Ctrl+Alt+P", (s, e) => QuickSwitcherRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Emergency Undock All", "Ctrl+Alt+Shift+R", (s, e) => EmergencyUndockAllRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(MakeItem("Settings…", "Ctrl+,", (s, e) => SettingsRequested?.Invoke(this, EventArgs.Empty)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeItem("Exit & Restore All", null, (s, e) => ExitRequested?.Invoke(this, EventArgs.Empty)));
        return menu;
    }

    private void ShowContextMenu()
    {
        if (_disposed || _messageSource == null || _contextMenu == null)
            return;

        // Standard Win32 tray menu pattern: bring our hidden message window to
        // foreground so clicking anywhere outside the popup cleanly dismisses it,
        // then post WM_NULL after opening.
        NativeMethods.SetForegroundWindow(_messageSource.Handle);
        _contextMenu.Placement = PlacementMode.MousePoint;
        _contextMenu.IsOpen = true;
        NativeMethods.PostMessage(_messageSource.Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
            return IntPtr.Zero;

        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            // Explorer restarted: re-register the tray icon.
            _iconAdded = AddNotifyIcon("TabDock");
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == TrayCallbackMessage)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            switch (mouseMsg)
            {
                case NativeMethods.WM_LBUTTONDBLCLK:
                case NativeMethods.NIN_SELECT:
                case NativeMethods.NIN_KEYSELECT:
                    handled = true;
                    OpenDashboardRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case NativeMethods.WM_RBUTTONUP:
                case NativeMethods.WM_CONTEXTMENU:
                    handled = true;
                    ShowContextMenu();
                    break;
            }
        }

        return IntPtr.Zero;
    }

    private void CleanupResources()
    {
        if (_iconAdded && _messageSource != null && _messageSource.Handle != IntPtr.Zero)
        {
            var data = CreateNotifyIconData(string.Empty);
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
            _iconAdded = false;
        }

        if (_contextMenu != null)
        {
            _contextMenu.IsOpen = false;
            _contextMenu = null;
        }

        if (_messageSource != null)
        {
            if (_hook != null)
            {
                _messageSource.RemoveHook(_hook);
                _hook = null;
            }
            _messageSource.Dispose();
            _messageSource = null;
        }

        if (_iconHandle != IntPtr.Zero && _iconHandle != NativeMethods.LoadIcon(IntPtr.Zero, NativeMethods.IDI_APPLICATION))
        {
            NativeMethods.DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CleanupResources();
    }
}

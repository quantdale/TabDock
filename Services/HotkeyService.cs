using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using TabDock.Models;

namespace TabDock.Services;

internal interface IHotkeyNativeApi
{
    bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int lastWin32Error, out string formattedError);
    bool UnregisterHotKey(IntPtr hWnd, int id);
}

internal sealed class Win32HotkeyNativeApi : IHotkeyNativeApi
{
    public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int lastWin32Error, out string formattedError)
    {
        if (NativeMethods.RegisterHotKey(hWnd, id, fsModifiers, vk))
        {
            lastWin32Error = 0;
            formattedError = string.Empty;
            return true;
        }
        lastWin32Error = Marshal.GetLastWin32Error();
        formattedError = $"Win32 error {lastWin32Error}: {new System.ComponentModel.Win32Exception(lastWin32Error).Message}";
        return false;
    }

    public bool UnregisterHotKey(IntPtr hWnd, int id)
        => NativeMethods.UnregisterHotKey(hWnd, id);
}

/// <summary>
/// Registers user-configurable global hotkeys on a dedicated message-only
/// window owned by this service, supporting live ApplyBindings(...) rebinding
/// without tearing down the message-only HwndSource.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private readonly LoggingService _log;
    private readonly IHotkeyNativeApi _nativeApi;
    private HwndSource? _source;
    private HwndSourceHook? _hook;
    private IntPtr _sinkHandleOverride;

    private readonly Dictionary<HotkeyAction, HotkeyGesture?> _desiredBindings = HotkeyRegistrationPolicy.CreateDefaultBindings();
    private readonly Dictionary<HotkeyAction, HotkeyGesture> _activeBindings = new();
    private readonly Dictionary<HotkeyAction, HotkeyBindingResult> _results = new();

    public event EventHandler? HotkeyPressed;
    public event EventHandler? DockActiveWindowHotkeyPressed;
    public event EventHandler? QuickSwitcherHotkeyPressed;
    public event EventHandler? EmergencyReleaseHotkeyPressed;
    public event EventHandler? DiagnosticHotkeyPressed;
    public event EventHandler<HotkeyNavigationEventArgs>? TabNavigationHotkeyPressed;
    public event EventHandler<HotkeySplitRatioEventArgs>? SplitRatioHotkeyPressed;

    public bool GlobalHotkeyRegistered
        => _results.TryGetValue(HotkeyAction.CaptureWindow, out HotkeyBindingResult? r)
            && r.Status == HotkeyRegistrationStatus.Registered;

    public bool TabNavigationHotkeysRegistered
        => HotkeyRegistrationPolicy.IsTabNavigationPairAvailable(
            _results.TryGetValue(HotkeyAction.PreviousTab, out HotkeyBindingResult? prev) && prev.Status == HotkeyRegistrationStatus.Registered,
            _results.TryGetValue(HotkeyAction.NextTab, out HotkeyBindingResult? next) && next.Status == HotkeyRegistrationStatus.Registered);

    public IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> BindingResults => _results;

    public HotkeyService(LoggingService log)
        : this(log, new Win32HotkeyNativeApi(), sinkHandleOverride: IntPtr.Zero)
    {
    }

    internal HotkeyService(LoggingService log, IHotkeyNativeApi nativeApi, IntPtr sinkHandleOverride)
    {
        _log = log;
        _nativeApi = nativeApi;
        _sinkHandleOverride = sinkHandleOverride;
    }

    private IntPtr ActiveSinkHandle => _source?.Handle ?? _sinkHandleOverride;

    /// <summary>
    /// Creates the message-only hotkey sink and registers the configured global hotkeys.
    /// Must be called on the UI thread (the hook delivers on the creating thread).
    /// </summary>
    public void Register()
    {
        if (_source == null && _sinkHandleOverride == IntPtr.Zero)
        {
            var parameters = new HwndSourceParameters("TabDockHotkeySink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ParentWindow = NativeMethods.HWND_MESSAGE,
            };
            try
            {
                _source = new HwndSource(parameters);
            }
            catch (Exception ex)
            {
                _log.LogException("Hotkey sink window creation failed; global hotkey unavailable.", ex);
                return;
            }

            _hook = new HwndSourceHook(WndProcHook);
            _source.AddHook(_hook);
        }

        ApplyBindings(_desiredBindings);
    }

    public IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> ApplyBindings(ShortcutPreferences? preferences)
    {
        Dictionary<HotkeyAction, HotkeyGesture?> bindings = HotkeyRegistrationPolicy.FromPreferences(
            preferences,
            out Dictionary<HotkeyAction, string> parseErrors);
        return ApplyBindings(bindings, parseErrors);
    }

    public IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> ApplyBindings(
        IReadOnlyDictionary<HotkeyAction, HotkeyGesture?> bindings,
        IReadOnlyDictionary<HotkeyAction, string>? parseErrors = null)
    {
        Dictionary<HotkeyAction, HotkeyBindingResult> precheck = HotkeyRegistrationPolicy.ValidateBindings(
            bindings,
            out bool hasInternalConflict);

        if (parseErrors != null)
        {
            foreach ((HotkeyAction action, string error) in parseErrors)
                precheck[action] = new HotkeyBindingResult(action, null, HotkeyRegistrationStatus.InvalidGesture, error);
        }

        // Internal conflicts fail closed before mutating any live Win32 registrations,
        // preserving the prior valid registrations intact.
        if (hasInternalConflict)
        {
            var conflictReport = new Dictionary<HotkeyAction, HotkeyBindingResult>(_results);
            foreach ((HotkeyAction action, HotkeyBindingResult res) in precheck)
            {
                if (res.Status == HotkeyRegistrationStatus.InternalConflict)
                    conflictReport[action] = res;
            }
            _log.Log("HotkeyService.ApplyBindings rejected due to duplicate internal shortcut binding; prior registrations preserved.");
            return conflictReport;
        }

        var nextDesired = new Dictionary<HotkeyAction, HotkeyGesture?>();
        foreach (HotkeyAction action in HotkeyRegistrationPolicy.AllActions)
            nextDesired[action] = bindings.TryGetValue(action, out HotkeyGesture? g) ? g : null;

        _desiredBindings.Clear();
        foreach ((HotkeyAction action, HotkeyGesture? g) in nextDesired)
            _desiredBindings[action] = g;

        IntPtr hwnd = ActiveSinkHandle;
        if (hwnd == IntPtr.Zero)
        {
            // Sink not yet created; record precheck status and wait for Register().
            foreach (HotkeyAction action in HotkeyRegistrationPolicy.AllActions)
            {
                if (precheck.TryGetValue(action, out HotkeyBindingResult? pre))
                    _results[action] = pre;
            }
            return new Dictionary<HotkeyAction, HotkeyBindingResult>(_results);
        }

        // Unregister removed, disabled, invalid, or changed bindings first so a
        // swapped gesture between two actions can register cleanly without
        // self-colliding in USER32.
        foreach (HotkeyAction action in HotkeyRegistrationPolicy.AllActions)
        {
            if (!_activeBindings.TryGetValue(action, out HotkeyGesture current))
                continue;

            bool stillDesiredValid = !precheck.ContainsKey(action)
                && _desiredBindings.TryGetValue(action, out HotkeyGesture? next)
                && next.HasValue
                && new HotkeyGesture(next.Value.NormalizedModifiers, next.Value.VirtualKey) == current;

            if (!stillDesiredValid)
            {
                _nativeApi.UnregisterHotKey(hwnd, (int)action);
                _activeBindings.Remove(action);
            }
        }

        // Register single-action bindings first (independent of PreviousTab/NextTab pair).
        ApplySingleAction(hwnd, HotkeyAction.CaptureWindow, precheck);
        ApplySingleAction(hwnd, HotkeyAction.DiagnosticExport, precheck);
        ApplySingleAction(hwnd, HotkeyAction.SplitShrink, precheck);
        ApplySingleAction(hwnd, HotkeyAction.SplitGrow, precheck);

        // Register PreviousTab/NextTab as an atomic pair: if either fails,
        // unregister both so the UI never advertises asymmetric global navigation.
        bool prevHasPrecheck = precheck.TryGetValue(HotkeyAction.PreviousTab, out HotkeyBindingResult? prevPre);
        bool nextHasPrecheck = precheck.TryGetValue(HotkeyAction.NextTab, out HotkeyBindingResult? nextPre);
        if (prevHasPrecheck || nextHasPrecheck)
        {
            UnregisterIfActive(hwnd, HotkeyAction.PreviousTab);
            UnregisterIfActive(hwnd, HotkeyAction.NextTab);
            _results[HotkeyAction.PreviousTab] = prevPre
                ?? new HotkeyBindingResult(HotkeyAction.PreviousTab, _desiredBindings[HotkeyAction.PreviousTab], HotkeyRegistrationStatus.Disabled, "Paired NextTab shortcut is unavailable.");
            _results[HotkeyAction.NextTab] = nextPre
                ?? new HotkeyBindingResult(HotkeyAction.NextTab, _desiredBindings[HotkeyAction.NextTab], HotkeyRegistrationStatus.Disabled, "Paired PreviousTab shortcut is unavailable.");
        }
        else
        {
            HotkeyBindingResult prevRes = RegisterAction(hwnd, HotkeyAction.PreviousTab, _desiredBindings[HotkeyAction.PreviousTab]!.Value);
            HotkeyBindingResult nextRes = RegisterAction(hwnd, HotkeyAction.NextTab, _desiredBindings[HotkeyAction.NextTab]!.Value);
            if (HotkeyRegistrationPolicy.IsTabNavigationPairAvailable(
                    prevRes.Status == HotkeyRegistrationStatus.Registered,
                    nextRes.Status == HotkeyRegistrationStatus.Registered))
            {
                _results[HotkeyAction.PreviousTab] = prevRes;
                _results[HotkeyAction.NextTab] = nextRes;
            }
            else
            {
                UnregisterIfActive(hwnd, HotkeyAction.PreviousTab);
                UnregisterIfActive(hwnd, HotkeyAction.NextTab);
                _results[HotkeyAction.PreviousTab] = prevRes.Status == HotkeyRegistrationStatus.Registered
                    ? new HotkeyBindingResult(HotkeyAction.PreviousTab, prevRes.Gesture, nextRes.Status, nextRes.Detail)
                    : prevRes;
                _results[HotkeyAction.NextTab] = nextRes.Status == HotkeyRegistrationStatus.Registered
                    ? new HotkeyBindingResult(HotkeyAction.NextTab, nextRes.Gesture, prevRes.Status, prevRes.Detail)
                    : nextRes;
                _log.Log($"Global tab navigation hotkey registration unavailable: {prevRes.Detail ?? nextRes.Detail ?? "unknown error"}");
            }
        }

        return new Dictionary<HotkeyAction, HotkeyBindingResult>(_results);
    }

    public string FormatDiagnosticSummary()
    {
        if (_results.Count == 0)
            return "unregistered";
        return string.Join(", ", HotkeyRegistrationPolicy.AllActions.Select(action =>
        {
            if (!_results.TryGetValue(action, out HotkeyBindingResult? r))
                return $"{action}=unregistered";
            string gesture = r.Gesture?.ToCanonicalString() ?? "none";
            return $"{action}={gesture}({r.Status})";
        }));
    }

    private void ApplySingleAction(
        IntPtr hwnd,
        HotkeyAction action,
        Dictionary<HotkeyAction, HotkeyBindingResult> precheck)
    {
        if (precheck.TryGetValue(action, out HotkeyBindingResult? pre))
        {
            UnregisterIfActive(hwnd, action);
            _results[action] = pre;
            return;
        }

        _results[action] = RegisterAction(hwnd, action, _desiredBindings[action]!.Value);
    }

    private HotkeyBindingResult RegisterAction(IntPtr hwnd, HotkeyAction action, HotkeyGesture rawGesture)
    {
        var gesture = new HotkeyGesture(rawGesture.NormalizedModifiers, rawGesture.VirtualKey);
        if (_activeBindings.TryGetValue(action, out HotkeyGesture existing) && existing == gesture)
            return new HotkeyBindingResult(action, gesture, HotkeyRegistrationStatus.Registered);

        bool ok = _nativeApi.RegisterHotKey(
            hwnd,
            (int)action,
            gesture.NormalizedModifiers | NativeMethods.MOD_NOREPEAT,
            gesture.VirtualKey,
            out int win32Error,
            out string formattedError);
        if (ok)
        {
            _activeBindings[action] = gesture;
            _log.Log($"Global hotkey {action} ({gesture.ToCanonicalString()}) registered.");
            return new HotkeyBindingResult(action, gesture, HotkeyRegistrationStatus.Registered);
        }

        HotkeyRegistrationStatus status = win32Error == NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED
            ? HotkeyRegistrationStatus.ExternalConflict
            : HotkeyRegistrationStatus.Win32Error;
        _log.Log($"RegisterHotKey failed for {action} ({gesture.ToCanonicalString()}): {formattedError}");
        return new HotkeyBindingResult(action, gesture, status, formattedError);
    }

    private void UnregisterIfActive(IntPtr hwnd, HotkeyAction action)
    {
        if (_activeBindings.Remove(action))
            _nativeApi.UnregisterHotKey(hwnd, (int)action);
    }

    public void Detach()
    {
        if (_source != null && _hook != null)
        {
            _source.RemoveHook(_hook);
            _hook = null;
        }

        IntPtr hwnd = ActiveSinkHandle;
        if (hwnd != IntPtr.Zero)
        {
            foreach (HotkeyAction action in _activeBindings.Keys.ToList())
                _nativeApi.UnregisterHotKey(hwnd, (int)action);
        }
        _activeBindings.Clear();
        _results.Clear();

        _source?.Dispose();
        _source = null;
        _sinkHandleOverride = IntPtr.Zero;
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_HOTKEY)
            return IntPtr.Zero;

        switch ((HotkeyAction)wParam.ToInt32())
        {
            case HotkeyAction.CaptureWindow:
                handled = true;
                HotkeyPressed?.Invoke(this, EventArgs.Empty);
                break;
            case HotkeyAction.DiagnosticExport:
                handled = true;
                DiagnosticHotkeyPressed?.Invoke(this, EventArgs.Empty);
                break;
            case HotkeyAction.PreviousTab:
                handled = true;
                TabNavigationHotkeyPressed?.Invoke(this, new HotkeyNavigationEventArgs(backward: true));
                break;
            case HotkeyAction.NextTab:
                handled = true;
                TabNavigationHotkeyPressed?.Invoke(this, new HotkeyNavigationEventArgs(backward: false));
                break;
            case HotkeyAction.SplitShrink:
                handled = true;
                SplitRatioHotkeyPressed?.Invoke(this, new HotkeySplitRatioEventArgs(grow: false));
                break;
            case HotkeyAction.SplitGrow:
                handled = true;
                SplitRatioHotkeyPressed?.Invoke(this, new HotkeySplitRatioEventArgs(grow: true));
                break;
            case HotkeyAction.DockActiveWindow:
                handled = true;
                DockActiveWindowHotkeyPressed?.Invoke(this, EventArgs.Empty);
                break;
            case HotkeyAction.QuickSwitcher:
                handled = true;
                QuickSwitcherHotkeyPressed?.Invoke(this, EventArgs.Empty);
                break;
            case HotkeyAction.EmergencyReleaseAll:
                handled = true;
                EmergencyReleaseHotkeyPressed?.Invoke(this, EventArgs.Empty);
                break;
        }
        return IntPtr.Zero;
    }

    internal bool DispatchHotkeyForTest(HotkeyAction action)
    {
        bool handled = false;
        WndProcHook(ActiveSinkHandle, (int)NativeMethods.WM_HOTKEY, new IntPtr((int)action), IntPtr.Zero, ref handled);
        return handled;
    }

    public void Dispose() => Detach();
}

public sealed class HotkeyNavigationEventArgs : EventArgs
{
    public HotkeyNavigationEventArgs(bool backward) => Backward = backward;

    public bool Backward { get; }
}

public sealed class HotkeySplitRatioEventArgs : EventArgs
{
    public HotkeySplitRatioEventArgs(bool grow) => Grow = grow;

    public bool Grow { get; }
    public double Delta => Grow ? LayoutGeometryEngine.KeyboardNudgeStep : -LayoutGeometryEngine.KeyboardNudgeStep;
}

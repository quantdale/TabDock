using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TabDock.Models;

namespace TabDock.Services;

public enum HotkeyAction
{
    CaptureWindow = 0x7AAD,
    DiagnosticExport = 0x7AAE,
    PreviousTab = 0x7AAF,
    NextTab = 0x7AB0,
    SplitShrink = 0x7AB1,
    SplitGrow = 0x7AB2,
    DockActiveWindow = 0x7AB3,
    QuickSwitcher = 0x7AB4,
    EmergencyReleaseAll = 0x7AB5,
}

public enum HotkeyRegistrationStatus
{
    Registered,
    ExternalConflict,
    InternalConflict,
    InvalidGesture,
    Disabled,
    Win32Error,
}

public readonly record struct HotkeyGesture(uint Modifiers, uint VirtualKey)
{
    private const uint SupportedModifiers =
        NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | NativeMethods.MOD_WIN;

    public uint NormalizedModifiers => Modifiers & SupportedModifiers;

    /// <summary>
    /// Intel/AMD display drivers historically intercept Ctrl+Alt+Arrow for
    /// screen rotation. Reject these combinations proactively so TabDock
    /// never collides with display drivers.
    /// </summary>
    public bool IsDisplayDriverCollision
        => NormalizedModifiers == (NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT)
            && VirtualKey is NativeMethods.VK_LEFT
                or NativeMethods.VK_RIGHT
                or NativeMethods.VK_UP
                or NativeMethods.VK_DOWN;

    public bool IsValid => NormalizedModifiers != 0 && VirtualKey != 0 && !IsDisplayDriverCollision;

    public string ToCanonicalString()
    {
        var sb = new StringBuilder();
        uint mods = NormalizedModifiers;
        if ((mods & NativeMethods.MOD_CONTROL) != 0) sb.Append("Ctrl+");
        if ((mods & NativeMethods.MOD_ALT) != 0) sb.Append("Alt+");
        if ((mods & NativeMethods.MOD_SHIFT) != 0) sb.Append("Shift+");
        if ((mods & NativeMethods.MOD_WIN) != 0) sb.Append("Win+");
        sb.Append(FormatVirtualKey(VirtualKey));
        return sb.ToString();
    }

    public override string ToString() => ToCanonicalString();

    public static bool TryParse(string? text, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string[] parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        uint mods = 0;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    mods |= NativeMethods.MOD_CONTROL;
                    break;
                case "ALT":
                    mods |= NativeMethods.MOD_ALT;
                    break;
                case "SHIFT":
                    mods |= NativeMethods.MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                    mods |= NativeMethods.MOD_WIN;
                    break;
                default:
                    return false;
            }
        }

        if (mods == 0 || !TryParseVirtualKey(parts[^1], out uint vk))
            return false;

        gesture = new HotkeyGesture(mods, vk);
        return true;
    }

    private static bool TryParseVirtualKey(string token, out uint vk)
    {
        vk = 0;
        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
            if (c == '[')
            {
                vk = NativeMethods.VK_OEM_4;
                return true;
            }
            if (c == ']')
            {
                vk = NativeMethods.VK_OEM_6;
                return true;
            }
            return false;
        }

        string upper = token.ToUpperInvariant();
        if (upper.StartsWith('F') && upper.Length is 2 or 3
            && int.TryParse(upper[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int fNum)
            && fNum is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + (fNum - 1));
            return true;
        }

        vk = upper switch
        {
            "PAGEUP" or "PGUP" or "PRIOR" => NativeMethods.VK_PRIOR,
            "PAGEDOWN" or "PGDN" or "NEXT" => NativeMethods.VK_NEXT,
            "END" => NativeMethods.VK_END,
            "HOME" => NativeMethods.VK_HOME,
            "LEFT" => NativeMethods.VK_LEFT,
            "UP" => NativeMethods.VK_UP,
            "RIGHT" => NativeMethods.VK_RIGHT,
            "DOWN" => NativeMethods.VK_DOWN,
            "INSERT" or "INS" => NativeMethods.VK_INSERT,
            "DELETE" or "DEL" => NativeMethods.VK_DELETE,
            "TAB" => 0x09,
            "SPACE" => 0x20,
            "OEMOPENBRACKETS" or "OEM4" => NativeMethods.VK_OEM_4,
            "OEMCLOSEBRACKETS" or "OEM6" => NativeMethods.VK_OEM_6,
            _ => 0,
        };
        return vk != 0;
    }

    private static string FormatVirtualKey(uint vk)
    {
        if (vk is >= 'A' and <= 'Z' or >= '0' and <= '9')
            return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87)
            return $"F{vk - 0x70 + 1}";
        return vk switch
        {
            NativeMethods.VK_PRIOR => "PageUp",
            NativeMethods.VK_NEXT => "PageDown",
            NativeMethods.VK_END => "End",
            NativeMethods.VK_HOME => "Home",
            NativeMethods.VK_LEFT => "Left",
            NativeMethods.VK_UP => "Up",
            NativeMethods.VK_RIGHT => "Right",
            NativeMethods.VK_DOWN => "Down",
            NativeMethods.VK_INSERT => "Insert",
            NativeMethods.VK_DELETE => "Delete",
            0x09 => "Tab",
            0x20 => "Space",
            NativeMethods.VK_OEM_4 => "[",
            NativeMethods.VK_OEM_6 => "]",
            _ => $"0x{vk:X2}",
        };
    }
}

public sealed record HotkeyBindingResult(
    HotkeyAction Action,
    HotkeyGesture? Gesture,
    HotkeyRegistrationStatus Status,
    string? Detail = null);

/// <summary>
/// Pure validation and conflict-detection policy for global hotkeys.
/// </summary>
public static class HotkeyRegistrationPolicy
{
    public static readonly HotkeyAction[] AllActions =
    {
        HotkeyAction.CaptureWindow,
        HotkeyAction.DockActiveWindow,
        HotkeyAction.QuickSwitcher,
        HotkeyAction.DiagnosticExport,
        HotkeyAction.PreviousTab,
        HotkeyAction.NextTab,
        HotkeyAction.SplitShrink,
        HotkeyAction.SplitGrow,
        HotkeyAction.EmergencyReleaseAll,
    };

    public static bool IsTabNavigationPairAvailable(bool previousRegistered, bool nextRegistered)
        => previousRegistered && nextRegistered;

    public static Dictionary<HotkeyAction, HotkeyGesture?> CreateDefaultBindings() => new()
    {
        [HotkeyAction.CaptureWindow] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_G),
        [HotkeyAction.DockActiveWindow] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_D),
        [HotkeyAction.QuickSwitcher] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_P),
        [HotkeyAction.DiagnosticExport] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT, NativeMethods.VK_D),
        [HotkeyAction.PreviousTab] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_PRIOR),
        [HotkeyAction.NextTab] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_NEXT),
        [HotkeyAction.SplitShrink] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_OEM_4),
        [HotkeyAction.SplitGrow] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_OEM_6),
        [HotkeyAction.EmergencyReleaseAll] = new HotkeyGesture(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT, NativeMethods.VK_R),
    };

    public static Dictionary<HotkeyAction, HotkeyBindingResult> ValidateBindings(
        IReadOnlyDictionary<HotkeyAction, HotkeyGesture?> requested,
        out bool hasInternalConflict)
    {
        var results = new Dictionary<HotkeyAction, HotkeyBindingResult>();
        var seen = new Dictionary<HotkeyGesture, List<HotkeyAction>>();
        hasInternalConflict = false;

        foreach (HotkeyAction action in AllActions)
        {
            if (!requested.TryGetValue(action, out HotkeyGesture? maybeGesture) || maybeGesture == null)
            {
                results[action] = new HotkeyBindingResult(action, null, HotkeyRegistrationStatus.Disabled, "Unbound");
                continue;
            }

            HotkeyGesture normalized = new(maybeGesture.Value.NormalizedModifiers, maybeGesture.Value.VirtualKey);
            if (normalized.IsDisplayDriverCollision)
            {
                results[action] = new HotkeyBindingResult(
                    action,
                    normalized,
                    HotkeyRegistrationStatus.InvalidGesture,
                    "Blocked: Ctrl+Alt+Arrow collides with display-driver rotation shortcuts.");
                continue;
            }
            if (!normalized.IsValid)
            {
                results[action] = new HotkeyBindingResult(
                    action,
                    normalized,
                    HotkeyRegistrationStatus.InvalidGesture,
                    "Gesture requires at least one modifier and a valid key.");
                continue;
            }

            if (!seen.TryGetValue(normalized, out List<HotkeyAction>? owners))
            {
                owners = new List<HotkeyAction>();
                seen[normalized] = owners;
            }
            owners.Add(action);
        }

        foreach ((HotkeyGesture gesture, List<HotkeyAction> owners) in seen)
        {
            if (owners.Count > 1)
            {
                hasInternalConflict = true;
                foreach (HotkeyAction action in owners)
                {
                    results[action] = new HotkeyBindingResult(
                        action,
                        gesture,
                        HotkeyRegistrationStatus.InternalConflict,
                        $"Duplicate binding '{gesture.ToCanonicalString()}' assigned to multiple actions.");
                }
            }
        }

        return results;
    }

    public static Dictionary<HotkeyAction, HotkeyGesture?> FromPreferences(
        ShortcutPreferences? preferences,
        out Dictionary<HotkeyAction, string> parseErrors)
    {
        parseErrors = new Dictionary<HotkeyAction, string>();
        Dictionary<HotkeyAction, HotkeyGesture?> resolved = CreateDefaultBindings();
        if (preferences?.Bindings == null)
            return resolved;

        foreach (HotkeyAction action in AllActions)
        {
            string key = action.ToString();
            if (!preferences.Bindings.TryGetValue(key, out string? raw))
                continue;

            if (string.IsNullOrWhiteSpace(raw))
            {
                resolved[action] = null;
                continue;
            }

            if (HotkeyGesture.TryParse(raw, out HotkeyGesture parsed))
            {
                resolved[action] = parsed;
            }
            else
            {
                resolved[action] = new HotkeyGesture(0, 0);
                parseErrors[action] = $"Invalid shortcut syntax '{raw}'.";
            }
        }

        return resolved;
    }
}

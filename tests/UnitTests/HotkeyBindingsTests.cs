using System;
using System.Collections.Generic;
using System.IO;
using TabDock.Models;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

public sealed class HotkeyBindingsTests
{
    private sealed class FakeHotkeyNativeApi : IHotkeyNativeApi
    {
        public Dictionary<int, (uint Modifiers, uint Vk)> Registered { get; } = new();
        public HashSet<(uint Modifiers, uint Vk)> ExternalConflicts { get; } = new();
        public int RegisterCalls { get; private set; }
        public int UnregisterCalls { get; private set; }

        public bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk, out int lastWin32Error, out string formattedError)
        {
            RegisterCalls++;
            uint modsNoRepeat = fsModifiers & ~NativeMethods.MOD_NOREPEAT;
            if (ExternalConflicts.Contains((modsNoRepeat, vk)))
            {
                lastWin32Error = NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED;
                formattedError = "Hotkey already registered";
                return false;
            }
            Registered[id] = (modsNoRepeat, vk);
            lastWin32Error = 0;
            formattedError = string.Empty;
            return true;
        }

        public bool UnregisterHotKey(IntPtr hWnd, int id)
        {
            UnregisterCalls++;
            return Registered.Remove(id);
        }
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "TabDock-hotkey-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void LiveRebinding_UpdatesBindingWithoutRecreatingSink()
    {
        string root = CreateTempDir();
        try
        {
            using var log = new LoggingService(root);
            var api = new FakeHotkeyNativeApi();
            using var service = new HotkeyService(log, api, new IntPtr(0xBEEF));

            service.Register();
            Assert.True(service.GlobalHotkeyRegistered);
            Assert.True(service.TabNavigationHotkeysRegistered);
            Assert.Equal(NativeMethods.VK_G, api.Registered[(int)HotkeyAction.CaptureWindow].Vk);

            var updated = HotkeyRegistrationPolicy.CreateDefaultBindings();
            Assert.True(HotkeyGesture.TryParse("Ctrl+Alt+K", out HotkeyGesture newCapture));
            updated[HotkeyAction.CaptureWindow] = newCapture;

            IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results = service.ApplyBindings(updated);

            Assert.Equal(HotkeyRegistrationStatus.Registered, results[HotkeyAction.CaptureWindow].Status);
            Assert.Equal((uint)'K', api.Registered[(int)HotkeyAction.CaptureWindow].Vk);
            Assert.True(service.GlobalHotkeyRegistered);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InternalConflict_RejectedBeforeWin32Mutation_PreservingPriorBindings()
    {
        string root = CreateTempDir();
        try
        {
            using var log = new LoggingService(root);
            var api = new FakeHotkeyNativeApi();
            using var service = new HotkeyService(log, api, new IntPtr(0xBEEF));
            service.Register();
            int regBefore = api.RegisterCalls;
            int unregBefore = api.UnregisterCalls;

            var conflicting = HotkeyRegistrationPolicy.CreateDefaultBindings();
            conflicting[HotkeyAction.DiagnosticExport] = conflicting[HotkeyAction.CaptureWindow];

            IReadOnlyDictionary<HotkeyAction, HotkeyBindingResult> results = service.ApplyBindings(conflicting);

            Assert.Equal(HotkeyRegistrationStatus.InternalConflict, results[HotkeyAction.CaptureWindow].Status);
            Assert.Equal(HotkeyRegistrationStatus.InternalConflict, results[HotkeyAction.DiagnosticExport].Status);
            Assert.Equal(regBefore, api.RegisterCalls);
            Assert.Equal(unregBefore, api.UnregisterCalls);
            Assert.Equal(NativeMethods.VK_G, api.Registered[(int)HotkeyAction.CaptureWindow].Vk);
            Assert.Equal(NativeMethods.VK_D, api.Registered[(int)HotkeyAction.DiagnosticExport].Vk);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("Ctrl+Alt+Left")]
    [InlineData("Ctrl+Alt+Right")]
    [InlineData("Ctrl+Alt+Up")]
    [InlineData("Ctrl+Alt+Down")]
    public void DisplayDriverCollisionGestures_AreRejectedAsInvalid(string gestureText)
    {
        Assert.True(HotkeyGesture.TryParse(gestureText, out HotkeyGesture gesture));
        Assert.True(gesture.IsDisplayDriverCollision);
        Assert.False(gesture.IsValid);
    }

    [Fact]
    public void TabNavigationPair_ExternalConflictOnNextTab_RollsBackPreviousTabAtomically()
    {
        string root = CreateTempDir();
        try
        {
            using var log = new LoggingService(root);
            var api = new FakeHotkeyNativeApi();
            api.ExternalConflicts.Add((NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, NativeMethods.VK_NEXT));
            using var service = new HotkeyService(log, api, new IntPtr(0xBEEF));

            service.Register();

            Assert.False(service.TabNavigationHotkeysRegistered);
            Assert.False(api.Registered.ContainsKey((int)HotkeyAction.PreviousTab));
            Assert.False(api.Registered.ContainsKey((int)HotkeyAction.NextTab));
            Assert.Equal(HotkeyRegistrationStatus.ExternalConflict, service.BindingResults[HotkeyAction.NextTab].Status);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}

using System;
using System.IO;
using Microsoft.Win32;

namespace TabDock.Services;

/// <summary>
/// Injectable registry seam for StartupRegistrationService so unit tests never
/// touch the real HKCU\Software\Microsoft\Windows\CurrentVersion\Run key.
/// </summary>
internal interface IStartupRegistryStore
{
    string? ReadRunValue(string valueName);
    void WriteRunValue(string valueName, string commandLine);
    void DeleteRunValue(string valueName);
}

internal sealed class WindowsStartupRegistryStore : IStartupRegistryStore
{
    internal const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? ReadRunValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void WriteRunValue(string valueName, string commandLine)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true)
            ?? throw new InvalidOperationException("Failed to open HKCU Run registry key.");
        key.SetValue(valueName, commandLine, RegistryValueKind.String);
    }

    public void DeleteRunValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Manages user-controlled, reversible Windows startup registration strictly
/// under HKCU\Software\Microsoft\Windows\CurrentVersion\Run\TabDock.
///
/// Safety invariants:
/// - Default OFF: never registers itself unless explicitly toggled by the user.
/// - Hard-blocked whenever ProductStorage.Current.IsValidationRoot is true so
///   qualification runs and tests can NEVER mutate the real Windows registry.
/// - Launches TabDock with its normal non-foreground-stealing startup behavior.
/// </summary>
public sealed class StartupRegistrationService
{
    public const string RegistryValueName = "TabDock";
    public const string TrayStartupArgument = "--tray";

    private readonly LoggingService _log;
    private readonly IStartupRegistryStore _registry;
    private readonly Func<bool> _isValidationRoot;
    private readonly Func<string?> _getExecutablePath;

    public StartupRegistrationService(LoggingService log)
        : this(
            log,
            new WindowsStartupRegistryStore(),
            () => ProductStorage.Current.IsValidationRoot,
            () => Environment.ProcessPath)
    {
    }

    internal StartupRegistrationService(
        LoggingService log,
        IStartupRegistryStore registry,
        Func<bool> isValidationRoot,
        Func<string?> getExecutablePath)
    {
        _log = log;
        _registry = registry;
        _isValidationRoot = isValidationRoot;
        _getExecutablePath = getExecutablePath;
    }

    public bool IsBlockedByValidationRoot => _isValidationRoot();

    public bool IsRegistered()
    {
        if (_isValidationRoot())
            return false;

        try
        {
            string? value = _registry.ReadRunValue(RegistryValueName);
            return !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            _log.LogException("StartupRegistrationService.IsRegistered", ex);
            return false;
        }
    }

    public bool SetRegistered(bool enabled, out string? error)
        => SetRegistered(enabled, startMinimizedToTray: false, out error);

    public bool SetRegistered(bool enabled, bool startMinimizedToTray, out string? error)
    {
        error = null;
        if (_isValidationRoot())
        {
            error = "Startup registration is disabled in validation/test storage roots.";
            _log.Log("STARTUP[registry] Blocked modification because ProductStorage.Current.IsValidationRoot is true.");
            return false;
        }

        try
        {
            if (!enabled)
            {
                _registry.DeleteRunValue(RegistryValueName);
                _log.Log("STARTUP[registry] Removed HKCU Run\\TabDock startup entry.");
                return true;
            }

            string? exePath = _getExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath)
                || !Path.IsPathFullyQualified(exePath)
                || ProductStorage.HasUnsupportedNamespace(exePath))
            {
                error = "Could not resolve a valid executable path for startup registration.";
                return false;
            }

            string canonicalExe = Path.GetFullPath(exePath.Trim());
            if (!string.Equals(Path.GetExtension(canonicalExe), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "Startup registration requires a packaged .exe binary.";
                return false;
            }

            string commandLine = startMinimizedToTray
                ? $"\"{canonicalExe}\" {TrayStartupArgument}"
                : $"\"{canonicalExe}\"";
            _registry.WriteRunValue(RegistryValueName, commandLine);
            _log.Log(startMinimizedToTray
                ? "STARTUP[registry] Registered HKCU Run\\TabDock startup entry (--tray)."
                : "STARTUP[registry] Registered HKCU Run\\TabDock startup entry.");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log.LogException("StartupRegistrationService.SetRegistered", ex);
            return false;
        }
    }
}

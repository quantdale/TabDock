using System;

namespace TabDock.Services;

/// <summary>
/// Parsed GUI startup options passed on the command line (after pre-WPF CLI
/// diagnostic/recovery commands have been ruled out).
/// </summary>
public readonly record struct StartupOptions(bool StartMinimizedToTray)
{
    public static StartupOptions Parse(string[]? args)
    {
        if (args == null || args.Length == 0)
            return new StartupOptions(StartMinimizedToTray: false);

        bool startMinimizedToTray = false;
        foreach (string? raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string token = raw.Trim();
            if (token.Equals("--tray", StringComparison.OrdinalIgnoreCase)
                || token.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            {
                startMinimizedToTray = true;
            }
        }

        return new StartupOptions(startMinimizedToTray);
    }
}

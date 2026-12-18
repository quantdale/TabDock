using System;
using TabDock.Services;

namespace TabDock;

/// <summary>
/// Custom process entry point that executes CLI diagnostic and recovery
/// commands before constructing WPF <see cref="App"/> or loading App.xaml.
/// </summary>
public static class Program
{
    /// <summary>
    /// Tracks whether WPF <see cref="App"/> was constructed in this process.
    /// CLI diagnostic commands return before constructing <see cref="App"/>.
    /// </summary>
    internal static bool WpfAppConstructed { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        StartupMetrics.MarkProcessEntry();

        if (TryRunDiagnosticCommand(args, out int diagnosticExitCode))
            return diagnosticExitCode;

        // A02 fail-closed storage boundary before WPF startup:
        if (!ProductStorage.Current.IsUsable)
        {
            WriteStorageRefusal();
            return 4;
        }

        var app = new App();
        return app.Run();
    }

    /// <summary>
    /// Pre-WPF CLI fast path. Parses and executes supported diagnostic/recovery
    /// commands without instantiating WPF Application or parsing App.xaml.
    /// </summary>
    internal static bool TryRunDiagnosticCommand(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!DiagnosticCommandLine.TryParse(args, out DiagnosticCommandRequest command, out string? commandError))
            return false;

        // The storage probe must report a refused resolution instead of
        // short-circuiting; every other command exits before any product
        // storage/native recovery work when validation inputs are invalid.
        if (command.Kind != DiagnosticCommandKind.ValidationStorageProbe
            && command.Kind != DiagnosticCommandKind.Watchdog
            && !ProductStorage.Current.IsUsable)
        {
            WriteStorageRefusal();
            exitCode = 4;
            return true;
        }

        exitCode = commandError == null
            ? DiagnosticCommandLine.Run(command)
            : DiagnosticCommandLine.Run(args);
        return true;
    }

    internal static void WriteStorageRefusal()
    {
        string message = "TabDock storage refused: "
            + (ProductStorage.Current.RefusalReason ?? "unknown")
            + "; no product storage was touched.";
        bool attached = false;
        try { attached = NativeMethods.AttachConsole(NativeMethods.ATTACH_PARENT_PROCESS); } catch { }
        try { Console.Error.WriteLine(message); } catch { }
        System.Diagnostics.Debug.WriteLine(message);
        if (attached)
        {
            try { NativeMethods.FreeConsole(); } catch { }
        }
    }
}

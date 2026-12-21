using System;
using System.Diagnostics;
using System.IO;

namespace TabDock.Infrastructure;

/// <summary>
/// Opt-in WPF data-binding trace capture for local diagnostics. When the
/// <see cref="VariableName"/> environment variable names a writable log path,
/// WPF binding warnings/errors are appended there so silent binding failures in
/// the XAML surfaces can be found without a debugger. When the variable is
/// unset (the normal case) the application behaves exactly as before.
/// </summary>
public static class BindingTraceDiagnostics
{
    public const string VariableName = "TABDOCK_TRACE_BINDINGS";

    public static void EnableIfRequested()
    {
        string? path = Environment.GetEnvironmentVariable(VariableName);
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            var listener = new TextWriterTraceListener(path)
            {
                TraceOutputOptions = TraceOptions.None,
            };
            PresentationTraceSources.DataBindingSource.Listeners.Add(listener);

            // The listener is process-wide and the process can terminate from
            // any exit path, so flush on ProcessExit as a safety net.
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    listener.Flush();
                    listener.Close();
                }
                catch (Exception ex)
                {
                    // Best-effort flush only.
                    ReportDiagnosticFailure("flush", ex);
                }
            };
        }
        catch (Exception ex)
        {
            // Diagnostics must never prevent startup.
            ReportDiagnosticFailure("enable", ex);
        }
    }

    private static void ReportDiagnosticFailure(string stage, Exception ex)
    {
        string message = $"TabDock binding trace diagnostics ({stage}) failed: {ex.GetType().Name}: {ex.Message}";
        try
        {
            Debug.WriteLine(message);
        }
        catch (Exception)
        {
            // Never allow trace output failures to disrupt startup or shutdown.
        }

        try
        {
            Console.Error.WriteLine(message);
        }
        catch (Exception)
        {
            // Console.Error may be unavailable in a GUI process without a console.
        }
    }
}

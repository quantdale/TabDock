using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using TabDock.Infrastructure;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// The binding-trace switch, environment variable, and Console.Error are
/// process-wide, so these tests share the non-parallel ValidationStorageGlobal
/// collection and cleanly dispose/restore any listeners afterwards.
/// </summary>
[Collection("ValidationStorageGlobal")]
public sealed class BindingTraceDiagnosticsTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), $"tabdock-binding-trace-{Guid.NewGuid():N}.log");

    [Fact]
    public void EnableIfRequestedIsANoOpWhenUnset()
    {
        Environment.SetEnvironmentVariable(BindingTraceDiagnostics.VariableName, null);
        int before = PresentationTraceSources.DataBindingSource.Listeners.Count;

        BindingTraceDiagnostics.EnableIfRequested();

        Assert.Equal(before, PresentationTraceSources.DataBindingSource.Listeners.Count);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void EnableIfRequestedInstallsAFileListenerWhenConfigured()
    {
        Environment.SetEnvironmentVariable(BindingTraceDiagnostics.VariableName, _path);
        int before = PresentationTraceSources.DataBindingSource.Listeners.Count;
        SourceLevels previousLevel = PresentationTraceSources.DataBindingSource.Switch.Level;
        try
        {
            BindingTraceDiagnostics.EnableIfRequested();

            Assert.Equal(before + 1, PresentationTraceSources.DataBindingSource.Listeners.Count);
            TraceListener added = PresentationTraceSources.DataBindingSource.Listeners
                .Cast<TraceListener>()
                .Last();
            Assert.IsType<TextWriterTraceListener>(added);
            Assert.Equal(SourceLevels.Warning, PresentationTraceSources.DataBindingSource.Switch.Level);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BindingTraceDiagnostics.VariableName, null);
            PresentationTraceSources.DataBindingSource.Switch.Level = previousLevel;
            RemoveAndDisposeAddedListeners(before);
        }
    }

    [Fact]
    public void EnableIfRequested_UnwritableParentPath_DoesNotThrow_InstallsNoListener_AndReportsToStdErr()
    {
        // A regular file as the parent directory forces Directory.CreateDirectory
        // to fail deterministically with IOException before any listener is added.
        string blockingFile = Path.Combine(
            Path.GetTempPath(), $"tabdock-binding-trace-blocker-{Guid.NewGuid():N}");
        File.WriteAllText(blockingFile, "blocker");
        string unwritablePath = Path.Combine(blockingFile, "trace.log");

        Environment.SetEnvironmentVariable(BindingTraceDiagnostics.VariableName, unwritablePath);
        int before = PresentationTraceSources.DataBindingSource.Listeners.Count;
        SourceLevels previousLevel = PresentationTraceSources.DataBindingSource.Switch.Level;
        TextWriter originalErr = Console.Error;
        using var errWriter = new StringWriter();
        Console.SetError(errWriter);
        try
        {
            BindingTraceDiagnostics.EnableIfRequested();

            Assert.Equal(before, PresentationTraceSources.DataBindingSource.Listeners.Count);
            string stderr = errWriter.ToString();
            Assert.Contains("TabDock binding trace diagnostics (enable) failed:", stderr, StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalErr);
            Environment.SetEnvironmentVariable(BindingTraceDiagnostics.VariableName, null);
            PresentationTraceSources.DataBindingSource.Switch.Level = previousLevel;
            RemoveAndDisposeAddedListeners(before);
            try
            {
                if (File.Exists(blockingFile))
                    File.Delete(blockingFile);
            }
            catch
            {
                // Temp cleanup only.
            }
        }
    }

    private static void RemoveAndDisposeAddedListeners(int targetCount)
    {
        while (PresentationTraceSources.DataBindingSource.Listeners.Count > targetCount)
        {
            int lastIndex = PresentationTraceSources.DataBindingSource.Listeners.Count - 1;
            TraceListener removed = PresentationTraceSources.DataBindingSource.Listeners[lastIndex];
            PresentationTraceSources.DataBindingSource.Listeners.RemoveAt(lastIndex);
            try
            {
                removed.Flush();
                removed.Close();
                removed.Dispose();
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }
        catch
        {
            // Temp cleanup only.
        }
    }
}

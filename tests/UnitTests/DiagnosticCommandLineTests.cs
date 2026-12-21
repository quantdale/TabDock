using System;
using System.IO;
using System.Threading;
using TabDock.Services;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Verifies stdout vs. stderr stream routing for CLI diagnostic commands so
/// parse errors and mutation-lease refusals surface on stderr while normal
/// command output stays on stdout.
/// </summary>
[Collection("ValidationStorageGlobal")]
public sealed class DiagnosticCommandLineTests
{
    [Fact]
    public void Run_ParseError_WritesToStderrAndReturnsExitCode2()
    {
        int exitCode = CaptureStreams(
            () => DiagnosticCommandLine.Run(new[] { "--doctor", "--bad-flag" }),
            out string stdout,
            out string stderr);

        Assert.Equal(2, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("diagnostic command failed:", stderr, StringComparison.Ordinal);
        Assert.Contains("--bad-flag", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_Version_WritesToStdoutOnlyAndReturnsExitCode0()
    {
        int exitCode = CaptureStreams(
            () => DiagnosticCommandLine.Run(new DiagnosticCommandRequest { Kind = DiagnosticCommandKind.Version }),
            out string stdout,
            out string stderr);

        Assert.Equal(0, exitCode);
        Assert.False(string.IsNullOrWhiteSpace(stdout));
        Assert.Equal(string.Empty, stderr);
    }

    [Theory]
    [InlineData(DiagnosticCommandKind.Rescue, "Orphan window rescue refused:")]
    [InlineData(DiagnosticCommandKind.RecoverPending, "Supervised recovery refused:")]
    public void Run_LeaseRefused_WritesToStderrAndReturnsExitCode3(
        DiagnosticCommandKind kind,
        string expectedMessagePrefix)
    {
        string tempBase = Path.Combine(Path.GetTempPath(), "TabDock-CliTests-" + Guid.NewGuid().ToString("N"));
        try
        {
            string prodDir = Path.Combine(tempBase, "prod");
            string valRoot = Path.Combine(tempBase, "val");
            string candidate = Path.Combine(tempBase, "TabDock.exe");
            Directory.CreateDirectory(prodDir);
            Directory.CreateDirectory(valRoot);
            File.WriteAllText(candidate, string.Empty);

            ProductStorage.WriteRunMarker(valRoot, "run-cli-refusal", candidate);
            ProductStorage storage = ProductStorage.Resolve(valRoot, "run-cli-refusal", candidate, prodDir);
            Assert.True(storage.IsUsable);
            Assert.True(storage.IsValidationRoot);

            using var leaseHeld = new ManualResetEventSlim(false);
            using var releaseLease = new ManualResetEventSlim(false);
            bool holderAcquired = false;
            Thread holder = new(() =>
            {
                using (ProductStorage.OverrideForTests(storage))
                {
                    if (ProductMutationLease.TryAcquire(out ProductMutationLease? heldLease))
                    {
                        using (heldLease)
                        {
                            holderAcquired = true;
                            leaseHeld.Set();
                            releaseLease.Wait(TimeSpan.FromSeconds(10));
                        }
                    }
                    else
                    {
                        leaseHeld.Set();
                    }
                }
            });
            holder.Start();
            try
            {
                Assert.True(leaseHeld.Wait(TimeSpan.FromSeconds(5)), "lease holder thread timed out");
                Assert.True(holderAcquired, "lease holder thread must acquire isolated validation lease");

                using (ProductStorage.OverrideForTests(storage))
                {
                    int exitCode = CaptureStreams(
                        () => DiagnosticCommandLine.Run(new DiagnosticCommandRequest { Kind = kind }),
                        out string stdout,
                        out string stderr);

                    Assert.Equal(3, exitCode);
                    Assert.Equal(string.Empty, stdout);
                    Assert.Contains(expectedMessagePrefix, stderr, StringComparison.Ordinal);
                }
            }
            finally
            {
                releaseLease.Set();
                holder.Join();
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempBase))
                    Directory.Delete(tempBase, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static int CaptureStreams(Func<int> action, out string stdout, out string stderr)
    {
        TextWriter originalOut = Console.Out;
        TextWriter originalErr = Console.Error;
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        try
        {
            int exitCode = action();
            stdout = outWriter.ToString();
            stderr = errWriter.ToString();
            return exitCode;
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
            outWriter.Dispose();
            errWriter.Dispose();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace TabDock.UnitTests;

/// <summary>
/// Fast, deterministic structural guardrails enforcing TabDock's core Win32,
/// WPF, Shepherd, and project-configuration invariants.
/// </summary>
public sealed class ArchitectureInvariantsTests
{
    private static readonly string RepoRoot = FindRepoRoot();

    private static readonly string[] ProductionDirectories =
    {
        "Services",
        "Views",
        "Infrastructure",
        "ViewModels",
        "Models",
    };

    private static readonly string[] ProductionRootFiles =
    {
        "App.xaml.cs",
        "Program.cs",
    };

    private static readonly Regex CommentStripRegex = new(
        @"@""(?:""""|[^""])*""|""(?:\\.|[^""\\])*""|//[^\r\n]*|/\*[\s\S]*?\*/",
        RegexOptions.Compiled);

    private static readonly Regex SetParentRegex = new(@"\bSetParent\b", RegexOptions.Compiled);
    private static readonly Regex WsChildRegex = new(@"\bWS_CHILD\b", RegexOptions.Compiled);
    private static readonly Regex WsChildReadOnlyCheckRegex = new(
        @"\(\s*\w+\s*&\s*(?:NativeMethods\.)?WS_CHILD\s*\)",
        RegexOptions.Compiled);
    private static readonly Regex PInvokeAttributeRegex = new(
        @"\[\s*(?:global::)?(?:System\.Runtime\.InteropServices\.)?(?:DllImport|LibraryImport)\b",
        RegexOptions.Compiled);
    private static readonly Regex DpiUnawareRegex = new(@"\bDpiAwarenessContextUnaware\b", RegexOptions.Compiled);
    private static readonly Regex SetThreadDpiUnawareRegex = new(
        @"SetThreadDpiAwarenessContext\s*\(\s*(?:NativeMethods\.)?DpiAwarenessContextUnaware\s*\)",
        RegexOptions.Compiled);
    private static readonly Regex FencedCodeBlockRegex = new(
        @"```[\s\S]*?```",
        RegexOptions.Compiled);
    private static readonly Regex MarkdownLinkRegex = new(
        @"\[[^\]]+\]\(([^)\r\n]+)\)",
        RegexOptions.Compiled);

    private static readonly string[] CoreDocumentationFiles =
    {
        "AGENTS.md",
        "CLAUDE.md",
        "README.md",
        ".agent/LOCAL_STATE.md",
    };

    private static readonly string[] ForbiddenDeadDocPaths =
    {
        "KNOWN_ISSUES.md",
        ".agent/STATE.md",
        ".agent/README.md",
        "Services/NativeInteractionReplay.cs",
        "sync-agent-configs.ps1",
        "verify-qualification-bundle.ps1",
        "deep-audit-2026-07-17.md",
    };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> StrippedProductionSources = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relativePath in EnumerateProductionCSharpFiles(includeNativeMethods: true))
            map[relativePath] = StripComments(Read(relativePath));
        return map;
    });

    [Fact]
    public void ProductionCode_NeverUsesSetParentOrAppliesWsChildToGuests()
    {
        // Shepherd model invariant: TabDock never reparents guest windows.
        // SetParent must not exist anywhere in non-comment production code
        // (including NativeMethods.cs).
        foreach ((string relativePath, string code) in StrippedProductionSources.Value)
        {
            Assert.False(
                SetParentRegex.IsMatch(code),
                $"Forbidden SetParent reference found in {relativePath}.");
        }

        // WS_CHILD is only permitted in:
        // 1. NativeMethods.cs (constant declaration)
        // 2. Infrastructure/NativeHwndHost.cs (TabDock's own in-process HwndHost surface)
        // 3. Read-only bitmask rejection checks (never applied via SetWindowLong* or CreateWindowEx).
        foreach ((string relativePath, string code) in StrippedProductionSources.Value)
        {
            if (string.Equals(relativePath, "NativeMethods.cs", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "Infrastructure/NativeHwndHost.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!WsChildRegex.IsMatch(code))
                continue;

            // Every non-comment occurrence outside NativeHwndHost must be a
            // read-only bitmask check, never a style mutation or window creation.
            foreach (string line in code.Split('\n'))
            {
                if (!WsChildRegex.IsMatch(line))
                    continue;

                Assert.DoesNotContain("SetWindowLong", line, StringComparison.Ordinal);
                Assert.DoesNotContain("CreateWindow", line, StringComparison.Ordinal);
                Assert.DoesNotContain("|=", line, StringComparison.Ordinal);
                Assert.Matches(WsChildReadOnlyCheckRegex, line);
            }
        }
    }

    [Fact]
    public void ProductionCode_CentralizesAllPInvokeDeclarationsInNativeMethods()
    {
        foreach ((string relativePath, string code) in StrippedProductionSources.Value)
        {
            if (string.Equals(relativePath, "NativeMethods.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            Assert.False(
                PInvokeAttributeRegex.IsMatch(code),
                $"P/Invoke attribute found outside NativeMethods.cs in {relativePath}.");
        }
    }

    [Fact]
    public void ProductionCode_NeverSwitchesThreadToUnawareDpiAwarenessContext()
    {
        // TabDock runs PerMonitorV2. Switching the UI thread to
        // DPI_AWARENESS_CONTEXT_UNAWARE breaks physical-pixel positioning and
        // GetWindowRect self-checks on scaled monitors.
        foreach ((string relativePath, string code) in StrippedProductionSources.Value)
        {
            if (string.Equals(relativePath, "NativeMethods.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            Assert.False(
                DpiUnawareRegex.IsMatch(code),
                $"Forbidden DpiAwarenessContextUnaware usage found in {relativePath}.");
        }

        string nativeCode = StrippedProductionSources.Value["NativeMethods.cs"];
        Assert.False(
            SetThreadDpiUnawareRegex.IsMatch(nativeCode),
            "NativeMethods.cs must never call SetThreadDpiAwarenessContext(DpiAwarenessContextUnaware).");
    }

    [Theory]
    [InlineData("Themes/Theme.Dark.xaml")]
    [InlineData("Themes/Theme.Light.xaml")]
    public void ThemeDictionary_AllSolidColorBrushesSpecifyFreezeTrue(string relativePath)
    {
        XNamespace presentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace presentationOptionsNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";

        XDocument document = XDocument.Load(Path.Combine(RepoRoot, relativePath));
        List<XElement> brushes = document
            .Descendants(presentationNs + "SolidColorBrush")
            .ToList();

        Assert.NotEmpty(brushes);
        foreach (XElement brush in brushes)
        {
            string key = brush.Attribute(xamlNs + "Key")?.Value ?? "<unnamed>";
            string? freeze = brush.Attribute(presentationOptionsNs + "Freeze")?.Value;
            Assert.True(
                string.Equals(freeze, "True", StringComparison.OrdinalIgnoreCase),
                $"{relativePath}: SolidColorBrush '{key}' must specify po:Freeze=\"True\".");
        }
    }

    [Fact]
    public void ProjectAndBuildFiles_NeverEnableSingleFileCompression()
    {
        var filesToCheck = new List<string> { Path.Combine(RepoRoot, "Directory.Build.props") };
        filesToCheck.AddRange(
            Directory.EnumerateFiles(RepoRoot, "*.csproj", SearchOption.AllDirectories)
                .Where(path => !IsBuildOutputPath(path)));

        Assert.True(filesToCheck.Count >= 6, "Expected Directory.Build.props and all repository .csproj files.");

        foreach (string fullPath in filesToCheck)
        {
            XDocument document = XDocument.Load(fullPath);
            foreach (XElement element in document.Descendants().Where(e => e.Name.LocalName == "EnableCompressionInSingleFile"))
            {
                string value = element.Value.Trim();
                Assert.False(
                    string.Equals(value, "true", StringComparison.OrdinalIgnoreCase),
                    $"{Path.GetRelativePath(RepoRoot, fullPath)} must not set <EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>.");
            }
        }
    }

    [Fact]
    public void WindowChromeTheme_AppliesImmersiveDarkModeBeforeBackdropAndCorners()
    {
        string code = StripComments(Read("Infrastructure/WindowChromeTheme.cs"));

        int darkModeIdx = code.IndexOf("DWMWA_USE_IMMERSIVE_DARK_MODE", StringComparison.Ordinal);
        int backdropIdx = code.IndexOf("DWMWA_SYSTEMBACKDROP_TYPE", StringComparison.Ordinal);
        int cornerIdx = code.IndexOf("DWMWA_WINDOW_CORNER_PREFERENCE", StringComparison.Ordinal);

        Assert.True(darkModeIdx >= 0, "Expected DWMWA_USE_IMMERSIVE_DARK_MODE call in WindowChromeTheme.cs.");
        Assert.True(backdropIdx >= 0, "Expected DWMWA_SYSTEMBACKDROP_TYPE call in WindowChromeTheme.cs.");
        Assert.True(cornerIdx >= 0, "Expected DWMWA_WINDOW_CORNER_PREFERENCE call in WindowChromeTheme.cs.");
        Assert.True(
            darkModeIdx < backdropIdx,
            "DWMWA_USE_IMMERSIVE_DARK_MODE must be applied before DWMWA_SYSTEMBACKDROP_TYPE.");
        Assert.True(
            darkModeIdx < cornerIdx,
            "DWMWA_USE_IMMERSIVE_DARK_MODE must be applied before DWMWA_WINDOW_CORNER_PREFERENCE.");
    }

    [Theory]
    [InlineData("tests/ValidationDriver/TabDock.ValidationDriver/TabDock.ValidationDriver.csproj")]
    [InlineData("tests/UnitTests/TabDock.UnitTests.csproj")]
    public void LinkedCompileIncludes_AllResolveToExistingFiles(string projectRelativePath)
    {
        string projectPath = Path.Combine(RepoRoot, projectRelativePath);
        string projectDir = Path.GetDirectoryName(projectPath)!;
        XDocument document = XDocument.Load(projectPath);

        List<string> includes = document
            .Descendants()
            .Where(e => e.Name.LocalName == "Compile")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v) && !v!.Contains('*') && !v.Contains('?'))
            .Cast<string>()
            .ToList();

        Assert.NotEmpty(includes);
        foreach (string include in includes)
        {
            string resolved = Path.GetFullPath(Path.Combine(projectDir, include));
            Assert.True(
                File.Exists(resolved),
                $"{projectRelativePath}: <Compile Include=\"{include}\"> resolved to missing file '{resolved}'.");
        }
    }

    [Fact]
    public void Documentation_MarkdownLinksAndRepoPaths_ResolveToExistingFiles()
    {
        List<string> docFiles = EnumerateDocumentationFiles().ToList();
        Assert.NotEmpty(docFiles);

        var violations = new List<string>();
        foreach (string relativePath in docFiles)
        {
            string fullPath = Path.Combine(RepoRoot, relativePath);
            string docDir = Path.GetDirectoryName(fullPath)!;
            string rawContent = File.ReadAllText(fullPath);

            foreach (string deadPath in ForbiddenDeadDocPaths)
            {
                if (rawContent.Contains(deadPath, StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{relativePath}: contains resurrected dead path '{deadPath}'.");
                }
            }

            string linkScanContent = FencedCodeBlockRegex.Replace(rawContent, string.Empty);
            foreach (Match match in MarkdownLinkRegex.Matches(linkScanContent))
            {
                string rawTarget = match.Groups[1].Value.Trim();
                if (rawTarget.Length == 0
                    || rawTarget.StartsWith("#", StringComparison.Ordinal)
                    || rawTarget.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || rawTarget.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Strip optional angle brackets, link title, and trailing #anchor.
                string target = rawTarget;
                if (target.StartsWith("<", StringComparison.Ordinal) && target.EndsWith(">", StringComparison.Ordinal))
                {
                    target = target[1..^1].Trim();
                }
                else
                {
                    int spaceIdx = target.IndexOfAny(new[] { ' ', '\t' });
                    if (spaceIdx > 0)
                        target = target[..spaceIdx];
                }

                int anchorIdx = target.IndexOf('#', StringComparison.Ordinal);
                if (anchorIdx >= 0)
                    target = target[..anchorIdx];

                if (string.IsNullOrWhiteSpace(target))
                    continue;

                string normalizedTarget = Uri.UnescapeDataString(target).Replace('/', Path.DirectorySeparatorChar);
                string resolved = Path.GetFullPath(Path.Combine(docDir, normalizedTarget));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    violations.Add($"{relativePath}: broken markdown link '({rawTarget})' -> '{resolved}'.");
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "Documentation link/path integrity violations:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Documentation_NeverAdvertisesRemovedOrPhantomEnvironmentVariables()
    {
        List<string> docFiles = EnumerateDocumentationFiles()
            .Where(path => !string.Equals(path, "CLAUDE.md", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(docFiles);

        var violations = new List<string>();
        foreach (string relativePath in docFiles)
        {
            string rawContent = Read(relativePath);
            if (rawContent.Contains("TABDOCK_DATA_DIR", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"{relativePath}: references removed/phantom environment variable 'TABDOCK_DATA_DIR'.");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Phantom environment variable violations:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    private static IEnumerable<string> EnumerateDocumentationFiles()
    {
        foreach (string coreDoc in CoreDocumentationFiles)
        {
            if (File.Exists(Path.Combine(RepoRoot, coreDoc)))
                yield return coreDoc;
        }

        string docsRoot = Path.Combine(RepoRoot, "docs");
        if (!Directory.Exists(docsRoot))
            yield break;

        foreach (string file in Directory.EnumerateFiles(docsRoot, "*.md", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            yield return Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
        }
    }

    private static IEnumerable<string> EnumerateProductionCSharpFiles(bool includeNativeMethods)
    {
        foreach (string dir in ProductionDirectories)
        {
            string fullDir = Path.Combine(RepoRoot, dir);
            if (!Directory.Exists(fullDir))
                continue;

            foreach (string file in Directory.EnumerateFiles(fullDir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutputPath(file))
                    continue;
                yield return Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            }
        }

        foreach (string rootFile in ProductionRootFiles)
        {
            if (File.Exists(Path.Combine(RepoRoot, rootFile)))
                yield return rootFile;
        }

        if (includeNativeMethods && File.Exists(Path.Combine(RepoRoot, "NativeMethods.cs")))
            yield return "NativeMethods.cs";
    }

    private static bool IsBuildOutputPath(string fullPath)
    {
        string normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripComments(string source)
    {
        // Strip /* ... */ block comments and // ... single-line comments while
        // preserving line count and avoiding matches inside string literals.
        return CommentStripRegex.Replace(source, match =>
        {
            if (match.Value.StartsWith("//", StringComparison.Ordinal))
                return string.Empty;
            if (match.Value.StartsWith("/*", StringComparison.Ordinal))
                return new string('\n', match.Value.Count(c => c == '\n'));
            return match.Value;
        });
    }

    private static string Read(string relativePath)
        => File.ReadAllText(Path.Combine(RepoRoot, relativePath));

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TabDock.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate TabDock.csproj above the test output directory.");
    }
}

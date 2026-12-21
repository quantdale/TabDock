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

    private static readonly HashSet<string> ExcludedProductionDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        "tests",
        "Spike",
        "tools",
        ".git",
        ".agent",
        ".agents",
        ".claude",
        ".repowise",
        ".verboo",
        "openspec",
        "scripts",
        "docs",
        "Assets",
        "Themes",
        "artifacts",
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
    private static readonly Regex InlineCodeSpanRegex = new(
        @"`[^`\r\n]+`",
        RegexOptions.Compiled);
    private static readonly Regex MarkdownLinkRegex = new(
        @"\[[^\]]+\]\(([^)\r\n]+)\)",
        RegexOptions.Compiled);
    private static readonly Regex BacktickTokenRegex = new(
        @"`([^`\r\n]+)`",
        RegexOptions.Compiled);
    private static readonly Regex NumberedBacktickItemRegex = new(
        @"^\s*\d+\.\s+`([^`\r\n]+)`",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex EnableSingleFileCompressionTrueRegex = new(
        @"EnableCompressionInSingleFile\s*=\s*true\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] CoreDocumentationFiles =
    {
        "AGENTS.md",
        "CLAUDE.md",
        "README.md",
        ".agent/LOCAL_STATE.md",
        ".agents/rules/win32-wpf-invariants.md",
    };

    private static readonly string[] ForbiddenDeadDocPaths =
    {
        "KNOWN_ISSUES.md",
        "ONBOARDING.md",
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

        Assert.Contains(
            filesToCheck,
            path => string.Equals(Path.GetFileName(path), "Directory.Build.props", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            filesToCheck,
            path => string.Equals(Path.GetFileName(path), "TabDock.csproj", StringComparison.OrdinalIgnoreCase));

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

    [Theory]
    [InlineData("scripts/install-local.ps1")]
    [InlineData("scripts/validate.ps1")]
    public void PublishScripts_NeverEnableSingleFileCompression(string scriptRelativePath)
    {
        string fullPath = Path.Combine(RepoRoot, scriptRelativePath);
        Assert.True(File.Exists(fullPath), $"Expected publish script '{scriptRelativePath}' to exist.");

        string content = File.ReadAllText(fullPath);
        Assert.False(
            EnableSingleFileCompressionTrueRegex.IsMatch(content),
            $"{scriptRelativePath} must never pass EnableCompressionInSingleFile=true.");
    }

    [Fact]
    public void WindowChromeTheme_AppliesImmersiveDarkModeBeforeBackdropAndCorners()
    {
        string code = StripComments(Read("Infrastructure/WindowChromeTheme.cs"));
        string applyThemeBody = ExtractMethodBody(code, "public static void ApplyTheme(");

        int darkModeIdx = applyThemeBody.IndexOf("DWMWA_USE_IMMERSIVE_DARK_MODE", StringComparison.Ordinal);
        int backdropIdx = applyThemeBody.IndexOf("DWMWA_SYSTEMBACKDROP_TYPE", StringComparison.Ordinal);
        int cornerIdx = applyThemeBody.IndexOf("DWMWA_WINDOW_CORNER_PREFERENCE", StringComparison.Ordinal);

        Assert.True(darkModeIdx >= 0, "Expected DWMWA_USE_IMMERSIVE_DARK_MODE call in WindowChromeTheme.ApplyTheme.");
        Assert.True(backdropIdx >= 0, "Expected DWMWA_SYSTEMBACKDROP_TYPE call in WindowChromeTheme.ApplyTheme.");
        Assert.True(cornerIdx >= 0, "Expected DWMWA_WINDOW_CORNER_PREFERENCE call in WindowChromeTheme.ApplyTheme.");
        Assert.True(
            darkModeIdx < backdropIdx,
            "DWMWA_USE_IMMERSIVE_DARK_MODE must be applied before DWMWA_SYSTEMBACKDROP_TYPE in ApplyTheme.");
        Assert.True(
            darkModeIdx < cornerIdx,
            "DWMWA_USE_IMMERSIVE_DARK_MODE must be applied before DWMWA_WINDOW_CORNER_PREFERENCE in ApplyTheme.");
    }

    [Fact]
    public void AppLifecycle_PreservesEmergencyReleaseAndHiddenWindowCleanupInvariants()
    {
        Assert.True(
            StrippedProductionSources.Value.ContainsKey("App.Lifecycle.cs"),
            "Dynamic production C# enumeration must include App.Lifecycle.cs.");

        string code = StrippedProductionSources.Value["App.Lifecycle.cs"];

        string dispatcherBody = ExtractMethodBody(code, "private void Application_DispatcherUnhandledException(");
        Assert.Contains("FlushJournalGuarded(", dispatcherBody, StringComparison.Ordinal);
        Assert.Contains("EmergencyReleaseAll()", dispatcherBody, StringComparison.Ordinal);

        string appDomainBody = ExtractMethodBody(code, "private void CurrentDomain_UnhandledException(");
        Assert.Contains("IsTerminating", appDomainBody, StringComparison.Ordinal);
        Assert.Contains("FlushJournalGuarded(", appDomainBody, StringComparison.Ordinal);
        Assert.Contains("EmergencyReleaseAll()", appDomainBody, StringComparison.Ordinal);

        string sessionEndingBody = ExtractMethodBody(code, "private void Application_SessionEnding(");
        Assert.Contains("FlushJournalGuarded(", sessionEndingBody, StringComparison.Ordinal);
        Assert.Contains("EmergencyReleaseAll()", sessionEndingBody, StringComparison.Ordinal);

        string flushJournalBody = ExtractMethodBody(code, "private void FlushJournalGuarded(");
        Assert.Contains("FlushJournal()", flushJournalBody, StringComparison.Ordinal);

        string monitorFailureBody = ExtractMethodBody(code, "private void HandleWinEventMonitoringFailure(");
        Assert.Contains("EmergencyReleaseAll()", monitorFailureBody, StringComparison.Ordinal);

        string cleanupTempBody = ExtractMethodBody(code, "private void CleanupStaleTempFiles(");
        Assert.Contains("\"hidden-windows.json.tmp\"", cleanupTempBody, StringComparison.Ordinal);
        Assert.Contains("PendingRecoveryService.RunTemporaryFileHygiene(", cleanupTempBody, StringComparison.Ordinal);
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
            linkScanContent = InlineCodeSpanRegex.Replace(linkScanContent, string.Empty);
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
        List<string> docFiles = EnumerateDocumentationFiles().ToList();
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

    [Fact]
    public void CodebaseMap_BacktickRepoPaths_ResolveToExistingFiles()
    {
        string content = FencedCodeBlockRegex.Replace(Read("docs/CODEBASE_MAP.md"), string.Empty);
        var violations = new List<string>();
        int checkedPaths = 0;

        foreach (Match match in BacktickTokenRegex.Matches(content))
        {
            string token = match.Groups[1].Value.Trim();
            if (!token.Contains('/', StringComparison.Ordinal))
                continue;

            // Skip commands with flags/args, globs, placeholders, brace expansions,
            // environment variables, key=value tokens, and runtime-generated artifacts.
            if (token.StartsWith("-", StringComparison.Ordinal)
                || token.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase)
                || token.IndexOfAny(new[] { ' ', '\t', '*', '?', '<', '>', '{', '}', '%', '=', ':' }) >= 0)
            {
                continue;
            }

            if (token.EndsWith(".xaml(.cs)", StringComparison.OrdinalIgnoreCase))
            {
                string xamlPath = token[..^5];
                foreach (string expanded in new[] { xamlPath, xamlPath + ".cs" })
                {
                    checkedPaths++;
                    string resolvedExpanded = Path.GetFullPath(Path.Combine(RepoRoot, expanded.Replace('/', Path.DirectorySeparatorChar)));
                    if (!File.Exists(resolvedExpanded))
                        violations.Add($"docs/CODEBASE_MAP.md: backtick path '{token}' -> missing '{expanded}'.");
                }
                continue;
            }

            if (token.IndexOfAny(new[] { '(', ')' }) >= 0)
                continue;

            checkedPaths++;
            string normalized = token.Replace('/', Path.DirectorySeparatorChar);
            string resolved = Path.GetFullPath(Path.Combine(RepoRoot, normalized));
            bool exists = token.EndsWith("/", StringComparison.Ordinal)
                ? Directory.Exists(resolved)
                : File.Exists(resolved);
            if (!exists)
                violations.Add($"docs/CODEBASE_MAP.md: concrete repo path '{token}' does not exist ('{resolved}').");
        }

        Assert.True(checkedPaths > 0, "Expected to verify concrete repo paths in docs/CODEBASE_MAP.md.");
        Assert.True(
            violations.Count == 0,
            "CODEBASE_MAP.md path resolution violations:" + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void CodebaseMap_LinkedCompileLists_MatchProjectCompileIncludes()
    {
        string content = Read("docs/CODEBASE_MAP.md");
        int sectionStart = content.IndexOf("### Linked-Compile Blast Radius", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0, "Expected '### Linked-Compile Blast Radius' section in docs/CODEBASE_MAP.md.");

        int sectionEnd = content.IndexOf("\n---", sectionStart, StringComparison.Ordinal);
        string section = sectionEnd > sectionStart
            ? content[sectionStart..sectionEnd]
            : content[sectionStart..];

        int unitTestsSplit = section.IndexOf("TabDock.UnitTests.csproj", StringComparison.Ordinal);
        Assert.True(unitTestsSplit >= 0, "Expected TabDock.UnitTests.csproj linked-compile subsection in docs/CODEBASE_MAP.md.");

        string driverPart = section[..unitTestsSplit];
        string unitTestsPart = section[unitTestsSplit..];

        HashSet<string> documentedDriverIncludes = NumberedBacktickItemRegex
            .Matches(driverPart)
            .Select(m => NormalizeRepoRelativePath(m.Groups[1].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        const string driverSourcePrefix = "tests/ValidationDriver/TabDock.ValidationDriver/";
        HashSet<string> documentedUnitTestIncludes = NumberedBacktickItemRegex
            .Matches(unitTestsPart)
            .Select(m =>
            {
                string raw = NormalizeRepoRelativePath(m.Groups[1].Value);
                return raw.Contains('/', StringComparison.Ordinal) ? raw : driverSourcePrefix + raw;
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> actualDriverIncludes = ReadLinkedCompileIncludes(
            "tests/ValidationDriver/TabDock.ValidationDriver/TabDock.ValidationDriver.csproj");
        HashSet<string> actualUnitTestIncludes = ReadLinkedCompileIncludes(
            "tests/UnitTests/TabDock.UnitTests.csproj");

        AssertLinkedCompileSetsMatch("TabDock.ValidationDriver.csproj", actualDriverIncludes, documentedDriverIncludes);
        AssertLinkedCompileSetsMatch("TabDock.UnitTests.csproj", actualUnitTestIncludes, documentedUnitTestIncludes);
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
        var results = new List<string>();
        CollectProductionCSharpFiles(RepoRoot, includeNativeMethods, results);
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static void CollectProductionCSharpFiles(string directory, bool includeNativeMethods, List<string> results)
    {
        foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
        {
            string relativePath = Path.GetRelativePath(RepoRoot, file).Replace('\\', '/');
            if (!includeNativeMethods && string.Equals(relativePath, "NativeMethods.cs", StringComparison.OrdinalIgnoreCase))
                continue;
            results.Add(relativePath);
        }

        foreach (string subDir in Directory.EnumerateDirectories(directory))
        {
            string dirName = Path.GetFileName(subDir);
            if (ExcludedProductionDirectories.Contains(dirName))
                continue;
            CollectProductionCSharpFiles(subDir, includeNativeMethods, results);
        }
    }

    private static HashSet<string> ReadLinkedCompileIncludes(string projectRelativePath)
    {
        string projectPath = Path.Combine(RepoRoot, projectRelativePath);
        string projectDir = Path.GetDirectoryName(projectPath)!;
        XDocument document = XDocument.Load(projectPath);

        return document
            .Descendants()
            .Where(e => e.Name.LocalName == "Compile")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v) && !v!.Contains('*') && !v.Contains('?'))
            .Select(v =>
            {
                string resolved = Path.GetFullPath(Path.Combine(projectDir, v!));
                return NormalizeRepoRelativePath(Path.GetRelativePath(RepoRoot, resolved));
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static void AssertLinkedCompileSetsMatch(
        string projectName,
        HashSet<string> actual,
        HashSet<string> documented)
    {
        Assert.NotEmpty(actual);
        Assert.NotEmpty(documented);

        List<string> missingFromDoc = actual.Except(documented, StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> extraInDoc = documented.Except(actual, StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        Assert.True(
            missingFromDoc.Count == 0 && extraInDoc.Count == 0,
            $"docs/CODEBASE_MAP.md linked-compile list for {projectName} is out of sync."
            + (missingFromDoc.Count > 0 ? Environment.NewLine + "  Missing from CODEBASE_MAP.md: " + string.Join(", ", missingFromDoc) : string.Empty)
            + (extraInDoc.Count > 0 ? Environment.NewLine + "  Stale in CODEBASE_MAP.md: " + string.Join(", ", extraInDoc) : string.Empty));
    }

    private static string NormalizeRepoRelativePath(string path)
        => path.Trim().Replace('\\', '/');

    private static string ExtractMethodBody(string strippedCode, string signaturePrefix)
    {
        int signatureIdx = strippedCode.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.True(signatureIdx >= 0, $"Expected method signature starting with '{signaturePrefix}'.");

        int openBraceIdx = strippedCode.IndexOf('{', signatureIdx);
        Assert.True(openBraceIdx >= 0, $"Expected opening '{{' for method '{signaturePrefix}'.");

        int depth = 0;
        bool inChar = false;
        bool inString = false;
        bool inVerbatimString = false;
        for (int i = openBraceIdx; i < strippedCode.Length; i++)
        {
            char c = strippedCode[i];
            if (inChar)
            {
                if (c == '\\' && i + 1 < strippedCode.Length) { i++; continue; }
                if (c == '\'') inChar = false;
                continue;
            }
            if (inVerbatimString)
            {
                if (c == '"')
                {
                    if (i + 1 < strippedCode.Length && strippedCode[i + 1] == '"') { i++; continue; }
                    inVerbatimString = false;
                }
                continue;
            }
            if (inString)
            {
                if (c == '\\' && i + 1 < strippedCode.Length) { i++; continue; }
                if (c == '"') inString = false;
                continue;
            }

            if (c == '\'') { inChar = true; continue; }
            if (c == '@' && i + 1 < strippedCode.Length && strippedCode[i + 1] == '"') { inVerbatimString = true; i++; continue; }
            if (c == '"') { inString = true; continue; }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return strippedCode[openBraceIdx..(i + 1)];
            }
        }

        throw new InvalidOperationException($"Unbalanced braces while extracting method '{signaturePrefix}'.");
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

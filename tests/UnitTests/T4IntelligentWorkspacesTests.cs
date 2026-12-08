using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using TabDock.Infrastructure;
using TabDock.Models;
using TabDock.Services;
using TabDock.UnitTests.TestInfrastructure;
using TabDock.ViewModels;
using Xunit;

namespace TabDock.UnitTests;

public sealed class T4IntelligentWorkspacesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TabDock-T4-" + Guid.NewGuid().ToString("N"));
    private readonly LoggingService _log;
    private readonly IconService _icons;
    private readonly WindowShepherdService _shepherd;
    private readonly PersistenceService _persistence;
    private readonly GroupManager _groups;

    public T4IntelligentWorkspacesTests()
    {
        Directory.CreateDirectory(_root);
        _log = new LoggingService(Path.Combine(_root, "logs"));
        _icons = new IconService(_log, _ => null);
        _shepherd = new WindowShepherdService(_log, Path.Combine(_root, "hidden-windows.json"));
        _persistence = new PersistenceService(_log, Path.Combine(_root, "state.json"));
        _groups = new GroupManager(_shepherd, _persistence, _log);
    }

    public void Dispose()
    {
        _log.Dispose();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    // -------------------------------------------------------------------------
    // Task 1.1: TemplatesService & templates.json v1
    // -------------------------------------------------------------------------

    [Fact]
    public void TemplatesService_SaveFromGroup_PersistsBlueprintWithoutLiveHwndsAndAllowLaunchFalse()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        var service = new TemplatesService(_log, templatesPath);
        service.Load();

        var group = new Group { Name = "Dev Stack", AccentColor = "#4CAF50" };
        group.PersistedTabs.Add(new PersistedTabMetadata
        {
            TabId = Guid.NewGuid(),
            ExePath = @"C:\Apps\Code.exe",
            WindowClass = "Chrome_WidgetWin_1",
            OriginalTitle = "TabDock - Visual Studio Code",
            CustomLabel = "Editor",
            IsPinned = true,
        });
        group.PersistedLayout = new PersistedLayoutState { Mode = "SplitVertical" };

        WorkspaceTemplate? saved = service.SaveFromGroup(group, "Dev Stack");
        Assert.NotNull(saved);
        Assert.Equal("Dev Stack", saved!.Name);
        Assert.Equal("#4CAF50", saved.AccentColor);
        Assert.Equal("SplitVertical", saved.PreferredLayoutPreset);
        Assert.Single(saved.Slots);
        Assert.False(saved.Slots[0].AllowLaunch);
        Assert.Equal("Editor", saved.Slots[0].CustomLabel);
        Assert.True(saved.Slots[0].IsPinned);

        string rawJson = File.ReadAllText(templatesPath);
        Assert.DoesNotContain("Hwnd", rawJson, StringComparison.OrdinalIgnoreCase);

        var reloaded = new TemplatesService(_log, templatesPath);
        reloaded.Load();
        IReadOnlyList<WorkspaceTemplate> templates = reloaded.GetTemplates();
        Assert.Single(templates);
        Assert.Equal("Dev Stack", templates[0].Name);
        Assert.False(templates[0].Slots[0].AllowLaunch);
    }

    [Fact]
    public void TemplatesService_Crud_CreateUpdateRenameDelete_PersistsAtomically()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        var service = new TemplatesService(_log, templatesPath);
        service.Load();

        WorkspaceTemplate? created = service.CreateTemplate(new WorkspaceTemplate
        {
            Name = "Research",
            AccentColor = "#9C27B0",
            Slots = new List<WorkspaceTemplateSlot>
            {
                new() { ExePath = @"C:\Apps\Browser.exe", WindowClass = "BrowserWnd", TitleHint = "Docs" },
            },
        });
        Assert.NotNull(created);

        Assert.True(service.RenameTemplate(created!.Id, "Deep Research"));
        Assert.Equal("Deep Research", service.GetTemplate(created.Id)!.Name);

        WorkspaceTemplate updated = service.GetTemplate(created.Id)!;
        updated.PreferredLayoutPreset = "SplitHorizontal";
        Assert.True(service.UpdateTemplate(updated));
        Assert.Equal("SplitHorizontal", service.GetTemplate(created.Id)!.PreferredLayoutPreset);

        Assert.True(service.DeleteTemplate(created.Id));
        Assert.Empty(service.GetTemplates());
    }

    [Fact]
    public void TemplatesService_ForwardSchemaVersion_RefusesOverwriteAndPreservesFile()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        string futureJson = "{\"Version\":99,\"Templates\":[{\"Name\":\"Future\"}]}";
        File.WriteAllText(templatesPath, futureJson);

        var service = new TemplatesService(_log, templatesPath);
        service.Load();

        Assert.True(service.SaveBlockedByUnsupportedVersion);
        Assert.Equal(99, service.UnsupportedSchemaVersion);
        Assert.Null(service.CreateTemplate(new WorkspaceTemplate { Name = "ShouldNotWrite" }));
        Assert.Equal(futureJson, File.ReadAllText(templatesPath));
    }

    [Fact]
    public void TemplatesService_ImportAndPartialSalvage_ForciblyResetAllowLaunchAndRuleEnabled()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        var service = new TemplatesService(_log, templatesPath);
        service.Load();

        string untrustedImport = """
        {
          "Version": 1,
          "Templates": [
            {
              "Name": "Imported Stack",
              "Slots": [
                {
                  "ExePath": "C:\\Windows\\System32\\notepad.exe",
                  "WindowClass": "Notepad",
                  "AllowLaunch": true
                }
              ]
            }
          ],
          "Rules": [
            {
              "Name": "Auto Capture Notepad",
              "ExePath": "notepad.exe",
              "Mode": "AutoGroup",
              "Enabled": true
            }
          ]
        }
        """;

        Assert.True(service.ImportFromJson(untrustedImport, out string? error), error);
        Assert.Single(service.GetTemplates());
        Assert.False(service.GetTemplates()[0].Slots[0].AllowLaunch);
        Assert.Single(service.GetRules());
        Assert.False(service.GetRules()[0].Enabled);

        // Partial salvage: one valid template with AllowLaunch=true, one corrupt template entry.
        string salvagePath = Path.Combine(_root, "templates-salvage.json");
        string partiallyDamaged = """
        {
          "Version": 1,
          "Templates": [
            {
              "Name": "Valid Entry",
              "Slots": [{ "ExePath": "C:\\Apps\\Tool.exe", "WindowClass": "ToolWnd", "AllowLaunch": true }]
            },
            "not-a-valid-template-object"
          ],
          "Rules": [
            { "Name": "Rule1", "ExePath": "tool.exe", "Enabled": true }
          ]
        }
        """;
        File.WriteAllText(salvagePath, partiallyDamaged);

        var salvagedService = new TemplatesService(_log, salvagePath);
        salvagedService.Load();

        Assert.Equal("partial-salvage", salvagedService.LoadStatus);
        Assert.Single(salvagedService.GetTemplates());
        Assert.False(salvagedService.GetTemplates()[0].Slots[0].AllowLaunch);
        Assert.Single(salvagedService.GetRules());
        Assert.False(salvagedService.GetRules()[0].Enabled);
        Assert.NotEmpty(Directory.GetFiles(_root, "templates-salvage.json.salvaged.*"));
    }

    [Fact]
    public void TemplatesService_CorruptPrimary_QuarantinesAndFallsBackToBackup()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        var service = new TemplatesService(_log, templatesPath);
        service.Load();
        service.CreateTemplate(new WorkspaceTemplate { Name = "First" });
        service.CreateTemplate(new WorkspaceTemplate { Name = "Second" }); // creates .bak with First

        File.WriteAllText(templatesPath, "{corrupt json!!!");

        var recovered = new TemplatesService(_log, templatesPath);
        recovered.Load();

        Assert.Equal("quarantined-recovered-backup", recovered.LoadStatus);
        Assert.Single(recovered.GetTemplates());
        Assert.Equal("First", recovered.GetTemplates()[0].Name);
        Assert.NotEmpty(Directory.GetFiles(_root, "templates.json.corrupt.*"));
    }

    // -------------------------------------------------------------------------
    // Task 2.1: Pure Deterministic WorkspaceWindowMatcher
    // -------------------------------------------------------------------------

    [Fact]
    public void Matcher_Tier1ExactAndTier2TitleDrift_Match1To1()
    {
        var slots = new List<WorkspaceTemplateSlot>
        {
            new() { ExePath = @"C:\Apps\Code.exe", WindowClass = "Chrome_WidgetWin_1", TitleHint = "TabDock - VS Code" },
            new() { ExePath = @"C:\Apps\wt.exe", WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS", TitleHint = "Old Terminal Title" },
        };
        var candidates = new List<WindowCaptureTarget>
        {
            new(new IntPtr(101), 1001, "Chrome_WidgetWin_1", "  TabDock   -   VS Code  ", @"c:\apps\code.exe"),
            new(new IntPtr(102), 1002, "CASCADIA_HOSTING_WINDOW_CLASS", "New Terminal Title (drifted)", @"C:\Apps\wt.exe"),
        };

        IReadOnlyList<WorkspaceSlotMatch> matches = WorkspaceWindowMatcher.Match(slots, candidates);

        Assert.Equal(2, matches.Count);
        Assert.Equal(WorkspaceMatchTier.Tier1Exact, matches[0].Tier);
        Assert.Equal(new IntPtr(101), matches[0].MatchedTarget!.Hwnd);
        Assert.Equal(WorkspaceMatchTier.Tier2UniqueExeClass, matches[1].Tier);
        Assert.Equal(new IntPtr(102), matches[1].MatchedTarget!.Hwnd);
    }

    [Fact]
    public void Matcher_AmbiguousMultiInstanceChrome_NeverSilentlyGuesses()
    {
        var slots = new List<WorkspaceTemplateSlot>
        {
            new() { ExePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe", WindowClass = "Chrome_WidgetWin_1", TitleHint = "Docs" },
        };
        var candidates = new List<WindowCaptureTarget>
        {
            new(new IntPtr(201), 2001, "Chrome_WidgetWin_1", "Inbox - Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
            new(new IntPtr(202), 2002, "Chrome_WidgetWin_1", "Calendar - Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
            new(new IntPtr(203), 2003, "Chrome_WidgetWin_1", "GitHub - Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
        };

        IReadOnlyList<WorkspaceSlotMatch> matches = WorkspaceWindowMatcher.Match(slots, candidates);

        Assert.Single(matches);
        Assert.Equal(WorkspaceMatchTier.Ambiguous, matches[0].Tier);
        Assert.Null(matches[0].MatchedTarget);
        Assert.Equal(3, matches[0].AmbiguousCandidates.Count);
    }

    [Fact]
    public void Matcher_TwoCompetingVsCodeSlotsWithDriftedTitles_BothAmbiguousZeroBipartiteCollision()
    {
        var slots = new List<WorkspaceTemplateSlot>
        {
            new() { ExePath = @"C:\Apps\Code.exe", WindowClass = "Chrome_WidgetWin_1", TitleHint = "RepoA" },
            new() { ExePath = @"C:\Apps\Code.exe", WindowClass = "Chrome_WidgetWin_1", TitleHint = "RepoB" },
        };
        var candidates = new List<WindowCaptureTarget>
        {
            new(new IntPtr(301), 3001, "Chrome_WidgetWin_1", "RepoA-renamed", @"C:\Apps\Code.exe"),
            new(new IntPtr(302), 3002, "Chrome_WidgetWin_1", "RepoB-renamed", @"C:\Apps\Code.exe"),
        };

        IReadOnlyList<WorkspaceSlotMatch> matches = WorkspaceWindowMatcher.Match(slots, candidates);

        Assert.All(matches, m =>
        {
            Assert.Equal(WorkspaceMatchTier.Ambiguous, m.Tier);
            Assert.Null(m.MatchedTarget);
            Assert.Equal(2, m.AmbiguousCandidates.Count);
        });
    }

    [Fact]
    public void Matcher_OneSingleHwndNeverMatchedToTwoSlots()
    {
        var slots = new List<WorkspaceTemplateSlot>
        {
            new() { ExePath = @"C:\Apps\Notepad.exe", WindowClass = "Notepad", TitleHint = "Notes" },
            new() { ExePath = @"C:\Apps\Notepad.exe", WindowClass = "Notepad", TitleHint = "Notes" },
        };
        var candidates = new List<WindowCaptureTarget>
        {
            new(new IntPtr(401), 4001, "Notepad", "Notes", @"C:\Apps\Notepad.exe"),
            new(new IntPtr(401), 4001, "Notepad", "Notes", @"C:\Apps\Notepad.exe"), // duplicate HWND
        };

        IReadOnlyList<WorkspaceSlotMatch> matches = WorkspaceWindowMatcher.Match(slots, candidates);

        // Two slots compete for the single candidate -> neither can claim unique 1:1.
        Assert.All(matches, m => Assert.Equal(WorkspaceMatchTier.Ambiguous, m.Tier));
        Assert.DoesNotContain(matches, m => m.MatchedTarget != null);
    }

    // -------------------------------------------------------------------------
    // Tasks 2.2 & 3.1: WorkspaceRestorationService & Opt-In Bounded Launching
    // -------------------------------------------------------------------------

    [Fact]
    public async Task RestorationService_MixedPartialRestore_ReportsHonestAttachedRefusedMissing()
    {
        var fakeLaunch = new FakeLaunchRuntime();
        var eligible = new WindowCaptureTarget(new IntPtr(501), 5001, "Notepad", "Notes", @"C:\Apps\notepad.exe");
        var elevated = new WindowCaptureTarget(new IntPtr(502), 5002, "AdminWnd", "Admin Tool", @"C:\Apps\admin.exe");

        var service = new WorkspaceRestorationService(
            _groups,
            _icons,
            _log,
            fakeLaunch,
            candidateSnapshotOverride: () => new[] { eligible, elevated });

        var slots = new List<WorkspaceTemplateSlot>
        {
            new() { ExePath = @"C:\Apps\notepad.exe", WindowClass = "Notepad", TitleHint = "Notes" },
            new() { ExePath = @"C:\Apps\admin.exe", WindowClass = "AdminWnd", TitleHint = "Admin Tool" },
            new() { ExePath = @"C:\Apps\missing.exe", WindowClass = "MissingWnd", TitleHint = "Absent" },
        };

        var vm = new WorkspaceRestoreViewModel(
            "Dev Stack",
            slots,
            service,
            () => false,
            target => target.Hwnd == elevated.Hwnd
                ? (false, "Cannot capture an elevated window. Run TabDock as administrator or choose a non-elevated window.")
                : (true, null));

        RestoreBatchResult? batch = await vm.ExecuteRestoreAsync();

        Assert.NotNull(batch);
        Assert.Equal(1, batch!.AttachedCount);
        Assert.Equal(1, batch.RefusedCount);
        Assert.Equal(1, batch.MissingCount);
        Assert.Equal(RestoreItemOutcome.Attached, vm.Items[0].Outcome);
        Assert.Equal(RestoreItemOutcome.Refused, vm.Items[1].Outcome);
        Assert.Equal(RestoreItemOutcome.Missing, vm.Items[2].Outcome);
        Assert.Equal(0, fakeLaunch.SpawnCalls);
    }

    [Fact]
    public async Task RestorationService_BoundedLaunch_EnforcesValidationCapTimeoutAndNeverKills()
    {
        var fakeLaunch = new FakeLaunchRuntime();
        string validExe = Path.Combine(_root, "app.exe");
        string scriptFile = Path.Combine(_root, "bad.bat");
        string reparseExe = Path.Combine(_root, "link.exe");
        string validDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(validDir);
        fakeLaunch.ExistingFiles.Add(validExe);
        fakeLaunch.ExistingFiles.Add(scriptFile);
        fakeLaunch.ExistingFiles.Add(reparseExe);
        fakeLaunch.ExistingDirectories.Add(validDir);
        fakeLaunch.Attributes[validExe] = FileAttributes.Normal;
        fakeLaunch.Attributes[scriptFile] = FileAttributes.Normal;
        fakeLaunch.Attributes[reparseExe] = FileAttributes.ReparsePoint;
        fakeLaunch.Attributes[validDir] = FileAttributes.Directory;

        var service = new WorkspaceRestorationService(
            _groups,
            _icons,
            _log,
            fakeLaunch,
            candidateSnapshotOverride: () => Array.Empty<WindowCaptureTarget>(),
            launchTimeout: TimeSpan.FromSeconds(10));

        // 1. Default OFF refuses even a valid exe.
        var validSlot = new WorkspaceTemplateSlot
        {
            ExePath = validExe,
            WindowClass = "AppWnd",
            AllowLaunch = true,
            LaunchArguments = new List<string> { "--profile", "dev" },
            WorkingDirectory = validDir,
        };
        Assert.False(service.ValidateLaunchTarget(validSlot, globalAllowLaunch: false).IsValid);
        Assert.False(service.ValidateLaunchTarget(new WorkspaceTemplateSlot { ExePath = validExe, AllowLaunch = false }, globalAllowLaunch: true).IsValid);

        // 2. Non-.exe, missing, relative, and reparse point are refused.
        Assert.False(service.ValidateLaunchTarget(new WorkspaceTemplateSlot { ExePath = scriptFile, AllowLaunch = true }, globalAllowLaunch: true).IsValid);
        Assert.False(service.ValidateLaunchTarget(new WorkspaceTemplateSlot { ExePath = reparseExe, AllowLaunch = true }, globalAllowLaunch: true).IsValid);
        Assert.False(service.ValidateLaunchTarget(new WorkspaceTemplateSlot { ExePath = @"relative\app.exe", AllowLaunch = true }, globalAllowLaunch: true).IsValid);
        Assert.True(service.ValidateLaunchTarget(validSlot, globalAllowLaunch: true).IsValid);

        // 3. Hard spawn cap (max 8) + timeout never kills user apps.
        fakeLaunch.ReturnAppearedWindow = pid => new WindowCaptureTarget(new IntPtr(700 + pid), pid, "AppWnd", "App", validExe);
        var nineRequests = Enumerable.Range(0, 9)
            .Select(_ => new RestoreItemRequest(validSlot.Clone(), null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing))
            .ToList();

        RestoreBatchResult capResult = await service.ExecuteRestoreAsync(
            nineRequests,
            globalAllowTemplateAppLaunch: true,
            _ => (true, null));

        Assert.Equal(WorkspaceRestorationService.MaxSpawnsPerRestoration, fakeLaunch.SpawnCalls);
        Assert.Equal(8, capResult.AttachedCount);
        Assert.Equal(1, capResult.RefusedCount);
        Assert.Equal(0, fakeLaunch.KillCalls);

        // 4. Timeout reports Failed and leaves launched app running (KillCalls == 0).
        fakeLaunch.SpawnCalls = 0;
        fakeLaunch.ReturnAppearedWindow = null;
        fakeLaunch.SimulateTimeout = true;

        var shortBudgetService = new WorkspaceRestorationService(
            _groups,
            _icons,
            _log,
            fakeLaunch,
            candidateSnapshotOverride: () => Array.Empty<WindowCaptureTarget>(),
            launchTimeout: TimeSpan.FromMilliseconds(80));

        RestoreBatchResult timeoutResult = await shortBudgetService.ExecuteRestoreAsync(
            new[] { new RestoreItemRequest(validSlot, null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing) },
            globalAllowTemplateAppLaunch: true,
            _ => (true, null));

        Assert.Equal(1, fakeLaunch.SpawnCalls);
        Assert.Equal(1, timeoutResult.FailedCount);
        Assert.Equal(0, fakeLaunch.KillCalls);
    }

    [Fact]
    public void RestorationService_ExecuteRestoreAsync_PreservesCallerSynchronizationContext()
    {
        var fakeLaunch = new FakeLaunchRuntime();
        string validExe = Path.Combine(_root, "app.exe");
        fakeLaunch.ExistingFiles.Add(validExe);
        fakeLaunch.Attributes[validExe] = FileAttributes.Normal;
        fakeLaunch.CompleteWaitOnBackgroundThread = true;
        fakeLaunch.ReturnAppearedWindow = pid => new WindowCaptureTarget(new IntPtr(700 + pid), pid, "AppWnd", "App", validExe);

        var service = new WorkspaceRestorationService(
            _groups,
            _icons,
            _log,
            fakeLaunch,
            candidateSnapshotOverride: () => Array.Empty<WindowCaptureTarget>(),
            launchTimeout: TimeSpan.FromSeconds(5));

        var slot1 = new WorkspaceTemplateSlot { ExePath = validExe, WindowClass = "AppWnd", AllowLaunch = true };
        var slot2 = new WorkspaceTemplateSlot { ExePath = validExe, WindowClass = "AppWnd", AllowLaunch = true };
        var requests = new[]
        {
            new RestoreItemRequest(slot1, null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing),
            new RestoreItemRequest(slot2, null, IsSelected: true, LaunchIfMissing: true, WorkspaceMatchTier.Missing),
        };

        var captureThreadIds = new List<int>();
        var captureSyncContexts = new List<SynchronizationContext?>();
        var startProcessThreadIds = new List<int>();
        var waitEntryThreadIds = new List<int>();
        fakeLaunch.OnStartProcess = () => startProcessThreadIds.Add(Environment.CurrentManagedThreadId);
        fakeLaunch.OnWaitEntry = () => waitEntryThreadIds.Add(Environment.CurrentManagedThreadId);

        int expectedThreadId = -1;
        SingleThreadSynchronizationContext? expectedSyncCtx = null;
        RestoreBatchResult? batch = null;
        Exception? failure = null;

        using var done = new ManualResetEventSlim(false);
        var uiThread = new Thread(() =>
        {
            expectedThreadId = Environment.CurrentManagedThreadId;
            using var syncCtx = new SingleThreadSynchronizationContext();
            expectedSyncCtx = syncCtx;
            SynchronizationContext.SetSynchronizationContext(syncCtx);

            try
            {
                Task<RestoreBatchResult> task = service.ExecuteRestoreAsync(
                    requests,
                    globalAllowTemplateAppLaunch: true,
                    _ =>
                    {
                        captureThreadIds.Add(Environment.CurrentManagedThreadId);
                        captureSyncContexts.Add(SynchronizationContext.Current);
                        return (true, null);
                    });

                task.ContinueWith(_ => syncCtx.Complete(), TaskScheduler.Default);
                syncCtx.RunPump();
                batch = task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
                done.Set();
            }
        });
        uiThread.IsBackground = true;
        uiThread.Start();

        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "Single-thread SynchronizationContext pump timed out.");
        if (failure != null)
            throw failure;

        Assert.NotNull(batch);
        Assert.Equal(2, batch!.AttachedCount);
        Assert.Equal(2, captureThreadIds.Count);
        Assert.All(captureThreadIds, tid => Assert.Equal(expectedThreadId, tid));
        Assert.All(captureSyncContexts, ctx => Assert.Same(expectedSyncCtx, ctx));
        Assert.Equal(2, startProcessThreadIds.Count);
        Assert.All(startProcessThreadIds, tid => Assert.Equal(expectedThreadId, tid));
        Assert.Equal(2, waitEntryThreadIds.Count);
        Assert.All(waitEntryThreadIds, tid => Assert.Equal(expectedThreadId, tid));
    }

    [Fact]
    public void RestorationService_ValidateLaunchTarget_RejectsUncPathsWithoutFilesystemProbes()
    {
        var fakeLaunch = new FakeLaunchRuntime();
        string validExe = Path.Combine(_root, "app.exe");
        fakeLaunch.ExistingFiles.Add(validExe);
        fakeLaunch.Attributes[validExe] = FileAttributes.Normal;

        var service = new WorkspaceRestorationService(
            _groups,
            _icons,
            _log,
            fakeLaunch,
            candidateSnapshotOverride: () => Array.Empty<WindowCaptureTarget>());

        // 1. UNC ExePath (backslash and forward-slash forms) must be refused before any filesystem probe.
        LaunchValidationResult uncBackslashExe = service.ValidateLaunchTarget(
            new WorkspaceTemplateSlot { ExePath = @"\\attacker\share\evil.exe", AllowLaunch = true },
            globalAllowLaunch: true);
        Assert.False(uncBackslashExe.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(uncBackslashExe.RefusalReason));
        Assert.Empty(fakeLaunch.FilesystemProbePaths);

        LaunchValidationResult uncForwardSlashExe = service.ValidateLaunchTarget(
            new WorkspaceTemplateSlot { ExePath = "//attacker/share/evil.exe", AllowLaunch = true },
            globalAllowLaunch: true);
        Assert.False(uncForwardSlashExe.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(uncForwardSlashExe.RefusalReason));
        Assert.Empty(fakeLaunch.FilesystemProbePaths);

        // 2. Valid local .exe with UNC WorkingDirectory (backslash and forward-slash forms) must be refused
        //    without probing the UNC working directory on the filesystem.
        LaunchValidationResult uncBackslashDir = service.ValidateLaunchTarget(
            new WorkspaceTemplateSlot
            {
                ExePath = validExe,
                WorkingDirectory = @"\\attacker\share\dir",
                AllowLaunch = true,
            },
            globalAllowLaunch: true);
        Assert.False(uncBackslashDir.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(uncBackslashDir.RefusalReason));
        Assert.Equal(0, fakeLaunch.DirectoryExistsCalls);
        Assert.DoesNotContain(fakeLaunch.FilesystemProbePaths, p => p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal));

        LaunchValidationResult uncForwardSlashDir = service.ValidateLaunchTarget(
            new WorkspaceTemplateSlot
            {
                ExePath = validExe,
                WorkingDirectory = "//attacker/share/dir",
                AllowLaunch = true,
            },
            globalAllowLaunch: true);
        Assert.False(uncForwardSlashDir.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(uncForwardSlashDir.RefusalReason));
        Assert.Equal(0, fakeLaunch.DirectoryExistsCalls);
        Assert.DoesNotContain(fakeLaunch.FilesystemProbePaths, p => p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // Task 3.2: WorkspaceRuleEngine & StartupRegistrationService
    // -------------------------------------------------------------------------

    [Fact]
    public void RuleEngine_DisabledOrPaused_InstallsZeroHooks_AndExclusionSetPreventsLoops()
    {
        var hookHost = new FakeRuleHookHost();
        var engine = new WorkspaceRuleEngine(
            _log,
            hookHost,
            isOwnOrCaptured: _ => false,
            isElevatedOrIndeterminate: pid => pid == 9999,
            isEligibleTopLevelWindow: _ => true);

        var rule = new WorkspaceRule
        {
            Name = "Group Editor",
            ExePath = @"C:\Apps\Code.exe",
            Mode = WorkspaceRuleMode.AutoGroup,
            Enabled = true,
        };

        // Disabled globally -> zero hooks!
        engine.Configure(globalEnabled: false, new[] { rule });
        Assert.False(engine.IsHookInstalled);
        Assert.Equal(0, hookHost.InstallCount);

        var target = new WindowCaptureTarget(new IntPtr(801), 8001, "Chrome_WidgetWin_1", "Code", @"C:\Apps\Code.exe");
        Assert.Equal(WorkspaceRuleDecision.IgnoredDisabled, engine.EvaluateCandidate(target).Decision);

        // Enable globally -> installs hook; pause -> immediately uninstalls hook.
        engine.Configure(globalEnabled: true, new[] { rule });
        Assert.True(engine.IsHookInstalled);
        Assert.Equal(1, hookHost.InstallCount);

        engine.SetPaused(true);
        Assert.False(engine.IsHookInstalled);
        engine.SetPaused(false);
        Assert.True(engine.IsHookInstalled);

        // Elevated & system shell windows are always refused.
        var elevated = new WindowCaptureTarget(new IntPtr(802), 9999, "Chrome_WidgetWin_1", "Admin", @"C:\Apps\Code.exe");
        Assert.Equal(WorkspaceRuleDecision.IgnoredElevatedOrSystem, engine.EvaluateCandidate(elevated).Decision);
        var shell = new WindowCaptureTarget(new IntPtr(803), 8003, "Shell_TrayWnd", "Taskbar", @"C:\Apps\Code.exe");
        Assert.Equal(WorkspaceRuleDecision.IgnoredElevatedOrSystem, engine.EvaluateCandidate(shell).Decision);

        // Manually detached/closed window is excluded for the session.
        engine.RecordManualDetachOrClose(target.Hwnd, target.ProcessId, target.ExePath);
        Assert.Equal(WorkspaceRuleDecision.IgnoredExcluded, engine.EvaluateCandidate(target).Decision);

        // Fresh window matches AutoGroup once, then loop-prevention blocks repeat.
        var fresh = new WindowCaptureTarget(new IntPtr(804), 8004, "Chrome_WidgetWin_1", "Fresh", @"C:\Apps\Code.exe");
        int autoGroupCount = 0;
        engine.AutoGroupRequested += (_, _) => autoGroupCount++;
        Assert.Equal(WorkspaceRuleDecision.AutoGroup, engine.EvaluateCandidate(fresh).Decision);
        Assert.Equal(1, autoGroupCount);
        Assert.Equal(WorkspaceRuleDecision.IgnoredExcluded, engine.EvaluateCandidate(fresh).Decision);

        engine.Dispose();
        Assert.False(engine.IsHookInstalled);
    }

    [Fact]
    public void StartupRegistrationService_BlockedInValidationRoot_AndReversibleInProduction()
    {
        var fakeRegistry = new FakeStartupRegistryStore();

        var blockedService = new StartupRegistrationService(
            _log,
            fakeRegistry,
            isValidationRoot: () => true,
            getExecutablePath: () => @"C:\Program Files\TabDock\TabDock.exe");

        Assert.True(blockedService.IsBlockedByValidationRoot);
        Assert.False(blockedService.IsRegistered());
        Assert.False(blockedService.SetRegistered(true, out string? blockedError));
        Assert.NotNull(blockedError);
        Assert.Equal(0, fakeRegistry.WriteCount);

        var prodService = new StartupRegistrationService(
            _log,
            fakeRegistry,
            isValidationRoot: () => false,
            getExecutablePath: () => @"C:\Program Files\TabDock\TabDock.exe");

        Assert.True(prodService.SetRegistered(true, out string? err1), err1);
        Assert.True(prodService.IsRegistered());
        Assert.Equal("\"C:\\Program Files\\TabDock\\TabDock.exe\"", fakeRegistry.Value);

        Assert.True(prodService.SetRegistered(false, out string? err2), err2);
        Assert.False(prodService.IsRegistered());
        Assert.Null(fakeRegistry.Value);
    }

    // -------------------------------------------------------------------------
    // Task 4.1 & 4.2: Dashboard Counts, Copy Command, and Off-Screen WPF Renders
    // -------------------------------------------------------------------------

    [Fact]
    public void Dashboard_LiveVsSavedPluralCountsAndRecoveryCommandCopy()
    {
        string templatesPath = Path.Combine(_root, "templates.json");
        var templates = new TemplatesService(_log, templatesPath);
        templates.Load();

        string? copied = null;
        var vm = new MainViewModel(_groups, templates, text => copied = text);

        Group restored = _groups.CreateGroup("Restored");
        restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\a.exe", WindowClass = "A" });
        restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\b.exe", WindowClass = "B" });
        restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\c.exe", WindowClass = "C" });
        restored.NotifyWorkspaceStatusChanged();

        Assert.Equal("3 saved", restored.WorkspaceStatusSummary);
        Assert.True(restored.HasSavedTabsToRestore);
        Assert.Equal("1 workspace", vm.WorkspacesCountText);

        Group empty = _groups.CreateGroup("Scratch");
        Assert.Equal("Empty", empty.WorkspaceStatusSummary);
        Assert.Equal("2 workspaces", vm.WorkspacesCountText);

        vm.SaveGroupAsTemplateCommand.Execute(restored);
        Assert.Single(vm.Templates);
        Assert.Equal("3 apps", vm.Templates[0].SlotCountSummary);

        vm.CopyRecoveryCommand.Execute(null);
        Assert.Equal(MainViewModel.PendingRecoveryInspectCommandText, copied);
        Assert.True(vm.RecoveryCommandCopied);
        Assert.Equal("Copied", vm.CopyRecoveryButtonText);
    }

    [Fact]
    public void T4_OffscreenWpfRenders_DashboardAndRestorePreview_HaveZeroBindingErrors()
    {
        RunOnSta(() =>
        {
            var bindingErrors = new StringWriter();
            var listener = new System.Diagnostics.TextWriterTraceListener(bindingErrors);
            System.Diagnostics.PresentationTraceSources.Refresh();
            System.Diagnostics.SourceLevels previousLevel = System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level;
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Warning;
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(listener);

            try
            {
                string templatesPath = Path.Combine(_root, "render-templates.json");
                var templates = new TemplatesService(_log, templatesPath);
                templates.Load();

                Group restored = _groups.CreateGroup("Dev Stack", "#4CAF50");
                restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\Code.exe", WindowClass = "Chrome_WidgetWin_1", OriginalTitle = "TabDock" });
                restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\wt.exe", WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS", OriginalTitle = "PowerShell" });
                restored.PersistedTabs.Add(new PersistedTabMetadata { ExePath = @"C:\Apps\chrome.exe", WindowClass = "Chrome_WidgetWin_1", OriginalTitle = "Docs" });
                restored.NotifyWorkspaceStatusChanged();
                templates.SaveFromGroup(restored, "Dev Stack");

                var mainVm = new MainViewModel(_groups, templates, _ => { });
                mainVm.SetPendingRecoveryAttention(new PendingRecoveryAttention(1, false, null));

                FrameworkElement dashboardRoot = FrontendInteractionRegressionTests.LoadLayout("Views/MainWindow.xaml");
                dashboardRoot.DataContext = mainVm;
                MeasureArrangeAndRender(dashboardRoot, 980, 640, "t4-dashboard-workspaces-980x640");

                mainVm.IsTemplatesView = true;
                MeasureArrangeAndRender(dashboardRoot, 980, 640, "t4-dashboard-templates-980x640");

                // Restore preview sheet inside ContainerWindow at 420x300 and 980x640.
                var fakeLaunch = new FakeLaunchRuntime();
                var restoration = new WorkspaceRestorationService(
                    _groups,
                    _icons,
                    _log,
                    fakeLaunch,
                    candidateSnapshotOverride: () => new[]
                    {
                        new WindowCaptureTarget(new IntPtr(901), 9001, "Chrome_WidgetWin_1", "TabDock", @"C:\Apps\Code.exe"),
                        new WindowCaptureTarget(new IntPtr(902), 9002, "Chrome_WidgetWin_1", "GitHub - Chrome", @"C:\Apps\chrome.exe"),
                        new WindowCaptureTarget(new IntPtr(903), 9003, "Chrome_WidgetWin_1", "Inbox - Chrome", @"C:\Apps\chrome.exe"),
                    });

                var restoreVm = new WorkspaceRestoreViewModel(
                    "Dev Stack",
                    templates.GetTemplates()[0].Slots,
                    restoration,
                    () => false,
                    _ => (true, null));

                FrameworkElement containerRoot = FrontendInteractionRegressionTests.LoadLayout("Views/ContainerWindow.xaml");
                var groupVm = new GroupViewModel(restored, _groups, _icons, _log);
                try
                {
                    containerRoot.DataContext = groupVm;
                    var restorePanel = (Border)containerRoot.FindName("RestorePanel");
                    restorePanel.DataContext = restoreVm;
                    restorePanel.Visibility = Visibility.Visible;

                    MeasureArrangeAndRender(containerRoot, 420, 300, "t4-restore-preview-420x300");
                    MeasureArrangeAndRender(containerRoot, 980, 640, "t4-restore-preview-980x640");
                }
                finally
                {
                    groupVm.Detach();
                    restoreVm.Dispose();
                }
            }
            finally
            {
                listener.Flush();
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = previousLevel;
                listener.Dispose();
            }

            string traceContent = bindingErrors.ToString();
            Assert.True(string.IsNullOrWhiteSpace(traceContent), "Unexpected WPF binding errors:\n" + traceContent);
        });
    }

    private static void MeasureArrangeAndRender(FrameworkElement root, double width, double height, string renderName)
    {
        root.Width = width;
        root.Height = height;
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        FrontendInteractionRegressionTests.RenderIfRequested(root, renderName);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally { done.Set(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "STA thread timed out.");
        if (failure != null)
            throw failure;
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
            }
        }

        public void RunPump()
        {
            foreach ((SendOrPostCallback callback, object? state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Complete() => _queue.CompleteAdding();

        public void Dispose() => _queue.Dispose();
    }

    private sealed class FakeLaunchRuntime : IProcessLaunchRuntime
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ExistingDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, FileAttributes> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> FilesystemProbePaths { get; } = new();
        public int DirectoryExistsCalls { get; private set; }
        public int SpawnCalls { get; set; }
        public int KillCalls { get; set; }
        public bool SimulateTimeout { get; set; }
        public bool CompleteWaitOnBackgroundThread { get; set; }
        public Action? OnStartProcess { get; set; }
        public Action? OnWaitEntry { get; set; }
        public Func<uint, WindowCaptureTarget?>? ReturnAppearedWindow { get; set; }

        public bool FileExists(string path)
        {
            FilesystemProbePaths.Add(path);
            return ExistingFiles.Contains(path);
        }

        public bool DirectoryExists(string path)
        {
            DirectoryExistsCalls++;
            FilesystemProbePaths.Add(path);
            return ExistingDirectories.Contains(path);
        }

        public FileAttributes GetAttributes(string path)
        {
            FilesystemProbePaths.Add(path);
            return Attributes.TryGetValue(path, out FileAttributes attrs) ? attrs : FileAttributes.Directory;
        }

        public uint StartProcess(string canonicalExePath, IReadOnlyList<string> arguments, string? workingDirectory)
        {
            OnStartProcess?.Invoke();
            SpawnCalls++;
            return (uint)(6000 + SpawnCalls);
        }

        public async Task<WindowCaptureTarget?> WaitForEligibleWindowAsync(
            uint processId,
            string expectedExePath,
            string expectedWindowClass,
            Func<uint, WindowCaptureTarget?> probeExistingWindow,
            CancellationToken cancellationToken)
        {
            OnWaitEntry?.Invoke();
            if (SimulateTimeout)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return null;
            }
            if (CompleteWaitOnBackgroundThread)
            {
                return await Task.Run(async () =>
                {
                    await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                    return ReturnAppearedWindow?.Invoke(processId);
                }, cancellationToken).ConfigureAwait(false);
            }
            await Task.Yield();
            return ReturnAppearedWindow?.Invoke(processId);
        }
    }

    private sealed class FakeRuleHookHost : IRuleWinEventHookHost
    {
        public bool IsInstalled { get; private set; }
        public int InstallCount { get; private set; }
        public int UninstallCount { get; private set; }

        public bool Install(Action<IntPtr> onWindowShown)
        {
            IsInstalled = true;
            InstallCount++;
            return true;
        }

        public void Uninstall()
        {
            if (IsInstalled)
            {
                IsInstalled = false;
                UninstallCount++;
            }
        }

        public void Dispose() => Uninstall();
    }

    private sealed class FakeStartupRegistryStore : IStartupRegistryStore
    {
        public string? Value { get; private set; }
        public int WriteCount { get; private set; }

        public string? ReadRunValue(string valueName) => Value;

        public void WriteRunValue(string valueName, string commandLine)
        {
            WriteCount++;
            Value = commandLine;
        }

        public void DeleteRunValue(string valueName)
        {
            Value = null;
        }
    }
}

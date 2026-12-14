using System;
using System.IO;
using System.Linq;
using TabDock.Models;
using TabDock.Services;
using TabDock.ViewModels;
using TabDock.Views;
using Xunit;
using ThemeMode = TabDock.Models.ThemeMode;

namespace TabDock.UnitTests;

public sealed class StudioRebootTests
{
    [Fact]
    public void MainViewModel_StudioSectionsAndThemeCycle_WorkEndToEnd()
    {
        string root = Path.Combine(Path.GetTempPath(), "TabDock-studio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var log = new LoggingService(Path.Combine(root, "logs"));
            var shepherd = new WindowShepherdService(log, Path.Combine(root, "journal.json"));
            var persistence = new PersistenceService(log, Path.Combine(root, "state.json"));
            var manager = new GroupManager(shepherd, persistence, log);
            var templates = new TemplatesService(log, Path.Combine(root, "templates.json"));
            var settings = new SettingsService(log, Path.Combine(root, "settings.json"));
            var icons = new IconService(log, _ => null);

            Group g1 = manager.CreateGroup("Design");
            var vm = new MainViewModel(manager, templates, settings, icons, log);

            Assert.Equal(StudioSection.Workspaces, vm.ActiveSection);
            Assert.Same(g1, vm.SelectedGroup);

            vm.ShowTemplatesCommand.Execute(null);
            Assert.Equal(StudioSection.Templates, vm.ActiveSection);
            Assert.True(vm.IsTemplatesView);

            vm.ShowRulesCommand.Execute(null);
            Assert.Equal(StudioSection.Rules, vm.ActiveSection);
            Assert.Same(g1, vm.RuleTargetGroup);

            // Cycle theme Dark -> Light -> System -> Dark
            settings.Update(s => s.Appearance.ThemeMode = ThemeMode.Dark);
            vm.RefreshSettingsProjection();
            Assert.Equal("Theme: Dark", vm.ActiveThemeLabel);

            vm.CycleThemeCommand.Execute(null);
            Assert.Equal(ThemeMode.Light, settings.Current.Appearance.ThemeMode);
            Assert.Equal("Theme: Light", vm.ActiveThemeLabel);

            vm.CycleThemeCommand.Execute(null);
            Assert.Equal(ThemeMode.System, settings.Current.Appearance.ThemeMode);
            Assert.Equal("Theme: System", vm.ActiveThemeLabel);

            // Accent swatch update (both raw hex and AccentSwatchOption)
            vm.SetGroupAccentCommand.Execute("#3E8E7E");
            Assert.Equal("#3E8E7E", g1.AccentColor);
            Assert.True(vm.AccentSwatches.Single(s => s.Hex == "#3E8E7E").IsSelected);
            Assert.Equal("Verdigris", vm.AccentSwatches.Single(s => s.Hex == "#3E8E7E").Name);

            AccentSwatchOption cobalt = vm.AccentSwatches.Single(s => s.Name == "Drafting Cobalt");
            vm.SetGroupAccentCommand.Execute(cobalt);
            Assert.Equal(cobalt.Hex, g1.AccentColor);
            Assert.True(cobalt.IsSelected);

            // Rule CRUD + null target guard
            vm.RuleNameDraft = "VS Code";
            vm.RuleExeDraft = "Code.exe";
            vm.RuleTitleDraft = "TabDock";
            vm.RuleTargetGroup = null;
            Assert.False(vm.AddRuleCommand.CanExecute(null));
            vm.RuleTargetGroup = g1;
            Assert.True(vm.AddRuleCommand.CanExecute(null));
            vm.AddRuleCommand.Execute(null);
            Assert.Single(vm.Rules);
            Assert.Equal("Code.exe", vm.Rules[0].ExePath);
            Assert.True(vm.Rules[0].Enabled);

            vm.ToggleRuleEnabledCommand.Execute(vm.Rules[0]);
            Assert.False(vm.Rules[0].Enabled);

            vm.DeleteRuleCommand.Execute(vm.Rules[0]);
            Assert.Empty(vm.Rules);

            // Filtered-empty projections & rename cancellation on section switch
            vm.BeginRename(g1);
            Assert.True(vm.IsRenaming);
            vm.ShowWorkspacesCommand.Execute(null);
            Assert.False(vm.IsRenaming);

            vm.UpdateFilterEmptyStates(groupsEmpty: true, templatesEmpty: true, rulesEmpty: true);
            Assert.True(vm.IsFilteredGroupsEmpty);
            Assert.False(vm.IsFilteredTemplatesEmpty); // 0 templates total
            Assert.False(vm.IsFilteredRulesEmpty);     // 0 rules total
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WorkspaceTemplateSlot_DisplayLabel_FallsBackCleanly()
    {
        var custom = new WorkspaceTemplateSlot { CustomLabel = "Editor", TitleHint = "Code", ExePath = @"C:\Apps\Code.exe" };
        Assert.Equal("Editor", custom.DisplayLabel);

        var hintOnly = new WorkspaceTemplateSlot { CustomLabel = "", TitleHint = "Terminal", ExePath = @"C:\Apps\wt.exe" };
        Assert.Equal("Terminal", hintOnly.DisplayLabel);

        var exeOnly = new WorkspaceTemplateSlot { CustomLabel = "", TitleHint = "", ExePath = @"C:\Apps\notepad.exe" };
        Assert.Equal("notepad.exe", exeOnly.DisplayLabel);
    }

    [Fact]
    public void QuickSwitcherPopup_ConstructsWithoutApplicationResources()
    {
        StaDispatcherFixture.Run(_ =>
        {
            var popup = new QuickSwitcherPopup();
            Assert.NotNull(popup);
        });
    }

    [Fact]
    public void MainViewModel_RailMetricsAndInspectorTitle_UpdateLiveAcrossAllGroups()
    {
        string root = Path.Combine(Path.GetTempPath(), "TabDock-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var log = new LoggingService(Path.Combine(root, "logs"));
            var shepherd = new WindowShepherdService(log, Path.Combine(root, "journal.json"));
            var persistence = new PersistenceService(log, Path.Combine(root, "state.json"));
            var manager = new GroupManager(shepherd, persistence, log);

            Group g1 = manager.CreateGroup("Alpha");
            Group g2 = manager.CreateGroup("Beta");
            var vm = new MainViewModel(manager);
            vm.SelectedGroup = g1;

            int railNotifications = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.RailMetricsText))
                    railNotifications++;
            };

            // Add member to NON-selected group g2 -> RailMetricsText must update live.
            var foreignMember = new CapturedWindow { Hwnd = new IntPtr(0x2001), OriginalTitle = "Foreign" };
            g2.Members.Add(foreignMember);
            Assert.Equal("2 SPACES · 1 LIVE", vm.RailMetricsText);
            Assert.True(railNotifications >= 1);

            // Add member to selected group g1 -> InspectorMemberItem title updates live on RefreshFromMember.
            var selectedMember = new CapturedWindow { Hwnd = new IntPtr(0x1001), OriginalTitle = "Initial" };
            g1.Members.Add(selectedMember);
            Assert.Single(vm.SelectedGroupMembers);
            Assert.Equal("Initial", vm.SelectedGroupMembers[0].Title);

            selectedMember.CustomLabel = "Renamed Tab";
            vm.RefreshSelectedGroupMemberTitles();
            Assert.Equal("Renamed Tab", vm.SelectedGroupMembers[0].Title);

            vm.DisposeDesktopRadar();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ContainerWindow_HandleF2Rename_ChecksTabsListBoxBeforeWorkspaceControlsStrip()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string tabMgmtPath = Path.Combine(repoRoot, "Views", "ContainerWindow.TabManagement.cs");
        string source = File.ReadAllText(tabMgmtPath);

        int f2Index = source.IndexOf("private bool HandleF2Rename()", StringComparison.Ordinal);
        Assert.True(f2Index >= 0, "HandleF2Rename must exist.");
        string body = source.Substring(f2Index, Math.Min(900, source.Length - f2Index));

        int tabsIdx = body.IndexOf("ContainerFromElement(TabsListBox", StringComparison.Ordinal);
        int stripIdx = body.IndexOf("IsDescendantOf(focused, WorkspaceControlsStrip)", StringComparison.Ordinal);
        Assert.True(tabsIdx > 0, "HandleF2Rename must check TabsListBox.");
        Assert.True(stripIdx > 0, "HandleF2Rename must scope workspace rename to WorkspaceControlsStrip.");
        Assert.True(tabsIdx < stripIdx, "TabsListBox F2 check must precede WorkspaceControlsStrip check so F2 on a tab renames the tab.");
    }
}

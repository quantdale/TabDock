using System;
using System.IO;
using Xunit;

namespace TabDock.UnitTests;

public sealed class CaptionCenteringTests
{
    private static string RepoRoot => FindRepoRoot();
    private static string Read(string relative) => File.ReadAllText(Path.Combine(RepoRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void CaptionUsesUnifiedSingleRowChromeLayout()
    {
        string xaml = Read("Views/ContainerWindow.xaml");
        Assert.Contains("x:Name=\"CaptionBand\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"WorkspaceControlsStrip\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding Name}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxWidth=\"140\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RenameBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"TabsListBox\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CaptionTitleSupportsDoubleClickRenameWithoutBlockingMenu()
    {
        string xaml = Read("Views/ContainerWindow.xaml");
        Assert.Contains("MouseLeftButtonDown=\"TitleText_MouseLeftButtonDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"GroupButton_Click\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MouseDoubleClick=\"TitleText_MouseLeftButtonDown\"", xaml, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10; i++)
        {
            if (File.Exists(Path.Combine(dir, "TabDock.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("repo root not found");
        }
        throw new InvalidOperationException("repo root not found");
    }
}

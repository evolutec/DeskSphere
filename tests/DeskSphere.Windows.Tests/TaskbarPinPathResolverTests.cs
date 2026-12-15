using DeskSphere.Windows;
using Xunit;

namespace DeskSphere.Windows.Tests;

/// <summary>
/// Régression « No items could be resolved -- aborting » : un profil stockait le .lnk
/// volatile de User Pinned\TaskBar, supprimé par le premier unpin venu ; le pin suivant
/// ne trouvait plus aucun fichier. Le résolveur bascule vers une source stable.
/// </summary>
public sealed class TaskbarPinPathResolverTests
{
    private static string VolatileLnk(string fileName) =>
        System.IO.Path.Combine(TaskbarPinPathResolver.UserPinnedTaskBarFolder(), fileName);

    [Fact]
    public void IsVolatilePinnedShortcut_DetectsUserPinnedLnkOnly()
    {
        Assert.True(TaskbarPinPathResolver.IsVolatilePinnedShortcut(VolatileLnk("SaaSFlexiHub.lnk")));
        Assert.False(TaskbarPinPathResolver.IsVolatilePinnedShortcut(
            @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Accessories\Remote Desktop Connection.lnk"));
        Assert.False(TaskbarPinPathResolver.IsVolatilePinnedShortcut(VolatileLnk("chrome.exe")));
        Assert.False(TaskbarPinPathResolver.IsVolatilePinnedShortcut("notepad"));
        Assert.False(TaskbarPinPathResolver.IsVolatilePinnedShortcut(null));
    }

    [Fact]
    public void ResolveStableSource_LeavesNonVolatileInputsUnchanged()
    {
        Assert.Equal("notepad", TaskbarPinPathResolver.ResolveStableSource("notepad"));
        Assert.Equal(@"C:\Apps\*.lnk", TaskbarPinPathResolver.ResolveStableSource(@"C:\Apps\*.lnk"));
        Assert.Equal(@"C:\Tools\app.exe", TaskbarPinPathResolver.ResolveStableSource(@"C:\Tools\app.exe"));
        string startMenu = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Accessories\Remote Desktop Connection.lnk";
        Assert.Equal(startMenu, TaskbarPinPathResolver.ResolveStableSource(startMenu));
    }

    [Fact]
    public void ResolveForPin_MissingVolatileLnkWithoutStableMatch_ReturnsOriginal()
    {
        string missing = VolatileLnk("DeskSphereTestAbsent-" + System.Guid.NewGuid().ToString("N") + ".lnk");
        Assert.Equal(missing, TaskbarPinPathResolver.ResolveForPin(missing));
        Assert.Equal(missing, TaskbarPinPathResolver.ResolveStableSource(missing));
    }

    [Fact]
    public void ResolveForPin_LeavesBareNamesAndShellAumidsUnchanged()
    {
        Assert.Equal("SaaSFlexiHub", TaskbarPinPathResolver.ResolveForPin("SaaSFlexiHub"));
        Assert.Equal("shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App",
            TaskbarPinPathResolver.ResolveForPin("shell:AppsFolder\\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
    }

    [Fact]
    public void SummarizeScriptOutput_ExtractsNotFoundLineWithoutTimestamp()
    {
        string stdout = string.Join("\n",
            "[08:27:37.550] --- PIN operation starting ---",
            "[08:27:37.554] Input : C:\\Users\\evolu\\AppData\\Roaming\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\SaaSFlexiHub.lnk (1 parsed item(s))",
            "[08:27:37.582] [!] Not found : C:\\Users\\evolu\\AppData\\Roaming\\Microsoft\\Internet Explorer\\Quick Launch\\User Pinned\\TaskBar\\SaaSFlexiHub.lnk",
            "[08:27:37.582] [resolve] Total resolved pin targets : 0",
            "  [X] No items found to pin",
            "[08:27:37.584] No items could be resolved -- aborting");

        string summary = TaskbarPinService.SummarizeScriptOutput(stdout, "");

        Assert.Contains("Not found", summary);
        Assert.Contains("SaaSFlexiHub.lnk", summary);
        Assert.DoesNotContain("\n", summary);
        Assert.DoesNotContain("08:27:37", summary);
    }

    [Fact]
    public void SummarizeScriptOutput_EmptyOutput_FallsBackToScriptName()
    {
        Assert.Equal("Pin-Taskbar", TaskbarPinService.SummarizeScriptOutput("", ""));
    }
}

using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class UninstallPlanTests
{
    private const string Local = @"C:\Users\me\AppData\Local";
    private const string Start = @"C:\Users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs";
    private const string Desktop = @"C:\Users\me\Desktop";
    private const string Temp = @"C:\Users\me\AppData\Local\Temp";
    private const string DataDir = Local + @"\NETFORGE";
    private const string InstallDir = Local + @"\Programs\NETFORGE";

    private static UninstallPlan Plan(string? exe) => UninstallPlanner.Build(exe, Local, Start, Desktop, Temp);

    [Fact]
    public void Installed_RemovesTheInstallFolder_AndDoesNotListTheExeSeparately()
    {
        var plan = Plan(InstallDir + @"\NETFORGE.exe");
        Assert.Contains(InstallDir, plan.Folders);
        Assert.Contains(DataDir, plan.Folders);
        Assert.DoesNotContain(plan.Files, f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Portable_RemovesOnlyTheExe_NeverItsFolder()
    {
        var plan = Plan(@"C:\Users\me\Downloads\NETFORGE.exe");
        Assert.Contains(@"C:\Users\me\Downloads\NETFORGE.exe", plan.Files);
        Assert.DoesNotContain(plan.Folders, f => f.Contains("Downloads"));
    }

    [Fact]
    public void RenamedCopy_IsStillRemoved()
    {
        var plan = Plan(@"C:\Tools\NETFORGE-1.3.0.exe");
        Assert.Contains(@"C:\Tools\NETFORGE-1.3.0.exe", plan.Files);
    }

    [Fact]
    public void RunningFromSource_NeverDeletesDotnet()
    {
        var plan = Plan(@"C:\Program Files\dotnet\dotnet.exe");
        Assert.DoesNotContain(plan.Files, f => f.Contains("dotnet", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Folders, f => f.Contains("dotnet", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NoExePath_StillCleansDataAndShortcuts()
    {
        var plan = Plan(null);
        Assert.Contains(DataDir, plan.Folders);
        Assert.Equal(2, plan.Files.Count);
    }

    [Fact]
    public void EveryFolder_IsAFolderNamedNETFORGE()
    {
        var plan = Plan(@"C:\Users\me\Downloads\NETFORGE.exe");
        Assert.All(plan.Folders, f => Assert.Equal("NETFORGE", Path.GetFileName(f)));
    }

    [Fact]
    public void EveryFile_IsNamedNETFORGE()
    {
        var plan = Plan(@"C:\Users\me\Downloads\NETFORGE.exe");
        Assert.All(plan.Files, f => Assert.StartsWith("NETFORGE", Path.GetFileName(f), StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE\Backups\x.zip", true)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE", true)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE2\x.zip", false)]
    [InlineData(@"C:\Users\me\Documents\x.zip", false)]
    public void IsInside_DetectsExportsThatWouldBeDeleted(string path, bool expected) =>
        Assert.Equal(expected, UninstallPlanner.IsInside(path, DataDir));

    [Theory]
    [InlineData(@"C:\x\NETFORGE.exe", true)]
    [InlineData(@"C:\x\netforge-v2.EXE", true)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", false)]
    [InlineData(@"C:\x\NETFORGE.dll", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsNetforgeExe(string? path, bool expected) => Assert.Equal(expected, UninstallPlanner.IsNetforgeExe(path));

    [Fact]
    public void Script_WaitsForTheProcess_ThenDeletesEveryPlannedPath()
    {
        var plan = Plan(@"C:\Users\me\Downloads\NETFORGE.exe");
        string script = UninstallPlanner.BuildScript(plan, 4321, 638000000000000000);
        Assert.Contains("$appPid = 4321", script);
        Assert.Contains("$appTicks = 638000000000000000", script);
        Assert.Contains("if (Alive) { exit 1 }", script);          // never deletes while NETFORGE is still running
        Assert.DoesNotContain("$pid ", script);                      // $pid is read-only in PowerShell
        foreach (string path in plan.Folders.Concat(plan.Files))
            Assert.Contains("'" + path + "'", script);
    }

    [Fact]
    public void Script_DoublesQuotesInPaths()
    {
        var plan = UninstallPlanner.Build(@"C:\Users\O'Brien\Downloads\NETFORGE.exe", @"C:\Users\O'Brien\AppData\Local",
            Start, Desktop, Temp);
        string script = UninstallPlanner.BuildScript(plan, 1, 1);
        Assert.Contains(@"'C:\Users\O''Brien\Downloads\NETFORGE.exe'", script);
        Assert.DoesNotContain(@"O'Brien", script);
    }
}

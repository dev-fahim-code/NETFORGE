using System.Text;
using NETFORGE;
using Xunit;

namespace NetForge.Tests;

/// <summary>
/// The clean uninstall deletes folders recursively. These tests check that every target is validated and, with a real
/// PowerShell (Windows PowerShell 5.1 on Windows), that a junction or symbolic link inside a NETFORGE folder is removed
/// as a link and its target is left alone.
/// </summary>
public class UninstallSafetyTests
{
    // ---------------------------------------------------------------- target validation (pure)

    [Theory]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\NETFORGE", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\.net\NETFORGE", true)]
    [InlineData(@"C:\Users\me\AppData\Local\netforge", true)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE\", true)]
    [InlineData(@"C:\", false)]
    [InlineData(@"C:\Users\me", false)]
    [InlineData(@"C:\Users\me\Documents", false)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE\Backups", false)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE-old", false)]
    [InlineData(@"C:\Users\me\AppData\Local\NETFORGE\..", false)]
    [InlineData(@"\\server\share\NETFORGE", false)]
    [InlineData("//server/share/NETFORGE", false)]
    [InlineData("NETFORGE", false)]
    [InlineData(@"..\NETFORGE", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void FolderTargets_MustBeLocalRootedAndEndInNetforge(string? path, bool expected) =>
        Assert.Equal(expected, UninstallPlanner.IsSafeFolderTarget(path));

    [Theory]
    [InlineData(@"C:\Users\me\Desktop\NETFORGE.lnk", true)]
    [InlineData(@"C:\Users\me\Desktop\netforge.LNK", true)]
    [InlineData(@"C:\Tools\NETFORGE.exe", true)]
    [InlineData(@"C:\Tools\NETFORGE-1.3.1.exe", true)]
    [InlineData(@"C:\Windows\System32\dotnet.exe", false)]
    [InlineData(@"C:\Users\me\Desktop\Other.lnk", false)]
    [InlineData(@"C:\Users\me\Documents\NETFORGE.docx", false)]
    [InlineData(@"\\server\share\NETFORGE.exe", false)]
    [InlineData("NETFORGE.exe", false)]
    [InlineData(null, false)]
    public void FileTargets_MustBeNetforgeShortcutsOrPrograms(string? path, bool expected) =>
        Assert.Equal(expected, UninstallPlanner.IsSafeFileTarget(path));

    [Fact]
    public void BuildScript_RefusesAFolderThatIsNotANetforgeFolder()
    {
        var plan = new UninstallPlan(new[] { @"C:\Users\me\Documents" }, Array.Empty<string>(), @"C:\Users\me\AppData\Local\Temp");
        Assert.Throws<InvalidOperationException>(() => UninstallPlanner.BuildScript(plan, 1, 1));
    }

    [Fact]
    public void BuildScript_RefusesAFileThatIsNotANetforgeFile()
    {
        var plan = new UninstallPlan(Array.Empty<string>(), new[] { @"C:\Users\me\Documents\thesis.docx" }, @"C:\Users\me\AppData\Local\Temp");
        Assert.Throws<InvalidOperationException>(() => UninstallPlanner.BuildScript(plan, 1, 1));
    }

    [Fact]
    public void BuildScript_NeverUsesRemoveItemRecurse()
    {
        var plan = UninstallPlanner.Build(null, @"C:\Users\me\AppData\Local", @"C:\Start", @"C:\Desktop", @"C:\Users\me\AppData\Local\Temp");
        string script = UninstallPlanner.BuildScript(plan, 1, 1);
        Assert.DoesNotContain("Remove-Item", script);
        Assert.DoesNotContain("-Recurse", script);
        Assert.Contains("Remove-NfTree", script);
    }

    [Fact]
    public void Build_ListsTheFoldersThatMustNotBeLinks()
    {
        var plan = UninstallPlanner.Build(null, @"C:\Users\me\AppData\Local", @"C:\Start", @"C:\Desktop", @"C:\Users\me\AppData\Local\Temp");
        Assert.Equal(2, plan.LinkFreeParents.Count);
        Assert.Contains(plan.LinkFreeParents, p => p.EndsWith("Programs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(plan.LinkFreeParents, p => p.EndsWith(".net", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- uninstall.ps1 stays in step with the app

    private static string? FindRepoFile(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string Lf(string s) => s.Replace("\r\n", "\n");

    [Fact]
    public void UninstallScript_UsesTheSameDeleteHelpersAsTheApp()
    {
        string? path = FindRepoFile("uninstall.ps1");
        Assert.NotNull(path);
        string text = Lf(File.ReadAllText(path!));
        Assert.Contains(Lf(UninstallPlanner.SafeDeleteFunctions), text);
        Assert.DoesNotContain("Remove-Item", text);
        Assert.DoesNotContain("-Recurse", text);
    }

    [Fact]
    public void UninstallScript_ParsesWithoutErrors()
    {
        string? exe = TestPowerShell.Find();
        string? path = FindRepoFile("uninstall.ps1");
        if (exe == null || path == null) return;

        string script = "$e = $null; $t = $null; [void][System.Management.Automation.Language.Parser]::ParseFile('" +
                        path.Replace("'", "''") + "', [ref]$t, [ref]$e); if ($e.Count -gt 0) { $e | ForEach-Object { $_.Message }; exit 3 } else { 'OK' }";
        var (code, output) = TestPowerShell.RunScript(exe, script);
        Assert.True(code == 0, output);
        Assert.Contains("OK", output);
    }

    // ---------------------------------------------------------------- real deletes, links included

    private static string RunDelete(string exe, string body)
    {
        var (code, output) = TestPowerShell.RunScript(exe, UninstallPlanner.SafeDeleteFunctions + "\n" + body);
        Assert.True(code == 0, output);
        return output;
    }

    private static string Q(string p) => "'" + p.Replace("'", "''") + "'";

    private static void Touch(string path, string text = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void RemoveNfTree_DoesNotFollowADirectoryLinkInsideTheTree()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        string outside = t.Sub("outside"), root = t.Sub("Local", "NETFORGE");
        Touch(Path.Combine(outside, "precious.txt"));
        Touch(Path.Combine(outside, "deep", "also-precious.txt"));
        Touch(Path.Combine(root, "settings.json"));
        Directory.CreateDirectory(Path.Combine(root, "Backups"));
        if (!TestPowerShell.TryCreateDirectoryLink(Path.Combine(root, "Backups", "link"), outside)) return;

        RunDelete(exe, "Remove-NfTree " + Q(root));

        Assert.False(Directory.Exists(root), "the NETFORGE folder should be gone");
        Assert.True(File.Exists(Path.Combine(outside, "precious.txt")), "a file behind the link was deleted");
        Assert.True(File.Exists(Path.Combine(outside, "deep", "also-precious.txt")), "a nested file behind the link was deleted");
    }

    [Fact]
    public void RemoveNfTree_WhenTheRootItselfIsALink_RemovesOnlyTheLink()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        string outside = t.Sub("outside"), root = t.Sub("Local", "NETFORGE");
        Touch(Path.Combine(outside, "precious.txt"));
        Directory.CreateDirectory(t.Sub("Local"));
        if (!TestPowerShell.TryCreateDirectoryLink(root, outside)) return;

        RunDelete(exe, "Remove-NfTree " + Q(root));

        Assert.False(Directory.Exists(root));
        Assert.True(File.Exists(Path.Combine(outside, "precious.txt")));
    }

    [Fact]
    public void RemoveNfTree_RemovesAFileLinkWithoutTouchingItsTarget()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        string target = t.Sub("outside", "precious.txt"), root = t.Sub("Local", "NETFORGE");
        Touch(target);
        Directory.CreateDirectory(root);
        if (!TestPowerShell.TryCreateFileLink(Path.Combine(root, "link.txt"), target)) return;

        RunDelete(exe, "Remove-NfTree " + Q(root));

        Assert.False(Directory.Exists(root));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void RemoveNfTree_RemovesNestedFoldersAndReadOnlyFiles()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        string root = t.Sub("Local", "NETFORGE");
        string ro = Path.Combine(root, "a", "b", "c", "readonly.txt");
        Touch(ro);
        Touch(Path.Combine(root, "a", "x.txt"));
        File.SetAttributes(ro, FileAttributes.ReadOnly);

        RunDelete(exe, "Remove-NfTree " + Q(root));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void RemoveNfTree_OnAPathThatDoesNotExist_DoesNothingAndDoesNotFail()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        RunDelete(exe, "Remove-NfTree " + Q(t.Sub("nope", "NETFORGE")) + "\n'finished'");
    }

    [Fact]
    public void RemoveNfTree_LeavesSiblingFoldersAlone()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var t = new TempFolder();
        string root = t.Sub("Local", "NETFORGE"), sibling = t.Sub("Local", "NETFORGE2", "keep.txt");
        Touch(Path.Combine(root, "a.txt"));
        Touch(sibling);

        RunDelete(exe, "Remove-NfTree " + Q(root));
        Assert.True(File.Exists(sibling));
    }

    // ---------------------------------------------------------------- the whole generated cleanup script

    private sealed class Layout : IDisposable
    {
        public readonly TempFolder T = new();
        public string Local => T.Sub("Local");
        public string Start => T.Sub("Start");
        public string Desktop => T.Sub("Desktop");
        public string Temp => T.Sub("Temp");
        public string Outside => T.Sub("outside");
        public string Data => Path.Combine(Local, "NETFORGE");
        public string Install => Path.Combine(Local, "Programs", "NETFORGE");
        public string Unpacked => Path.Combine(Temp, ".net", "NETFORGE");
        public string StartLnk => Path.Combine(Start, "NETFORGE.lnk");
        public string DesktopLnk => Path.Combine(Desktop, "NETFORGE.lnk");
        public string OurTempFile => Path.Combine(Temp, "netforge_" + new string('a', 32) + ".ps1");

        public Layout()
        {
            Touch(Path.Combine(Data, "settings.json"));
            Touch(Path.Combine(Data, "Backups", "NETFORGE_netsh_20260101_120000_000.txt"));
            Touch(Path.Combine(Install, "NETFORGE.exe"));
            Touch(Path.Combine(Local, "Programs", "OtherApp", "keep.txt"));
            Touch(Path.Combine(Unpacked, "x", "lib.dll"));
            Touch(StartLnk);
            Touch(DesktopLnk);
            Touch(OurTempFile);
            Touch(Path.Combine(Temp, "netforge_notes.txt"));      // starts with the prefix but is not one of ours
            Touch(Path.Combine(Temp, "other.txt"));
            Touch(Path.Combine(Outside, "precious.txt"));
            Touch(Path.Combine(Outside, "sub", "precious2.txt"));
        }

        public string Script() =>
            UninstallPlanner.BuildScript(UninstallPlanner.Build(null, Local, Start, Desktop, Temp), 2_000_000_000, 1);

        public void Dispose() => T.Dispose();
    }

    [Fact]
    public void FullCleanup_RemovesEverythingInThePlan_AndNothingElse()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var l = new Layout();

        var (code, output) = TestPowerShell.RunScript(exe, l.Script());
        Assert.True(code == 0, output);

        Assert.False(Directory.Exists(l.Data));
        Assert.False(Directory.Exists(l.Install));
        Assert.False(Directory.Exists(l.Unpacked));
        Assert.False(File.Exists(l.StartLnk));
        Assert.False(File.Exists(l.DesktopLnk));
        Assert.False(File.Exists(l.OurTempFile));

        Assert.True(File.Exists(Path.Combine(l.Local, "Programs", "OtherApp", "keep.txt")), "another app's folder was deleted");
        Assert.True(File.Exists(Path.Combine(l.Temp, "netforge_notes.txt")), "an unrelated temp file was deleted");
        Assert.True(File.Exists(Path.Combine(l.Temp, "other.txt")));
        Assert.True(File.Exists(Path.Combine(l.Outside, "precious.txt")));
    }

    [Fact]
    public void FullCleanup_DoesNotFollowJunctionsOrSymlinksPlantedInsideNetforgeFolders()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var l = new Layout();
        bool a = TestPowerShell.TryCreateDirectoryLink(Path.Combine(l.Data, "Backups", "to-docs"), l.Outside);
        bool b = TestPowerShell.TryCreateDirectoryLink(Path.Combine(l.Install, "to-docs"), l.Outside);
        bool c = TestPowerShell.TryCreateDirectoryLink(Path.Combine(l.Unpacked, "to-docs"), l.Outside);
        if (!(a && b && c)) return;

        var (code, output) = TestPowerShell.RunScript(exe, l.Script());
        Assert.True(code == 0, output);

        Assert.False(Directory.Exists(l.Data));
        Assert.False(Directory.Exists(l.Install));
        Assert.False(Directory.Exists(l.Unpacked));
        Assert.True(File.Exists(Path.Combine(l.Outside, "precious.txt")), "the cleanup followed a link and deleted its target");
        Assert.True(File.Exists(Path.Combine(l.Outside, "sub", "precious2.txt")));
    }

    [Fact]
    public void FullCleanup_WhenTheDataFolderIsReplacedByALink_RemovesTheLinkOnly()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var l = new Layout();
        Directory.Delete(l.Data, true);
        if (!TestPowerShell.TryCreateDirectoryLink(l.Data, l.Outside)) return;

        var (code, output) = TestPowerShell.RunScript(exe, l.Script());
        Assert.True(code == 0, output);

        Assert.False(Directory.Exists(l.Data));
        Assert.True(File.Exists(Path.Combine(l.Outside, "precious.txt")));
    }

    [Fact]
    public void FullCleanup_WhenProgramsIsALink_LeavesTheFolderBehindItAlone()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;
        using var l = new Layout();
        string elsewhere = l.T.Sub("elsewhere");
        Touch(Path.Combine(elsewhere, "NETFORGE", "somebody-elses.txt"));
        string programs = Path.Combine(l.Local, "Programs");
        Directory.Delete(programs, true);
        if (!TestPowerShell.TryCreateDirectoryLink(programs, elsewhere)) return;

        var (code, output) = TestPowerShell.RunScript(exe, l.Script());
        Assert.True(code == 0, output);

        Assert.True(File.Exists(Path.Combine(elsewhere, "NETFORGE", "somebody-elses.txt")), "a NETFORGE folder behind a linked Programs folder was deleted");
        Assert.False(Directory.Exists(l.Data));
    }
}

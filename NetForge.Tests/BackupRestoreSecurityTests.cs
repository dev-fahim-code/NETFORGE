using System.Text;
using NETFORGE;
using Xunit;

namespace NetForge.Tests;

/// <summary>
/// The backup folder is writable by any program running as the user, so a restore must refuse a file that was changed,
/// planted, linked or made up. These tests drive the real NetOps code (with a stand-in for the HKLM ledger); nothing here
/// starts PowerShell or asks for administrator rights.
/// </summary>
public class BackupRestoreSecurityTests : IDisposable
{
    private readonly TempFolder _t = new();
    private readonly FakeLedger _ledger = new();
    private static readonly Encoding Ansi = Encoding.Latin1;

    private const string GoodDump =
        "pushd interface ipv4\r\nset address name=\"Ethernet\" source=dhcp\r\nset dnsservers name=\"Ethernet\" source=static address=1.1.1.1 register=primary validate=no\r\npopd\r\n";
    private const string Stamp = "20260101_120000_000";
    private static string Header => BackupValidator.CsvHeader;

    public void Dispose() => _t.Dispose();

    private string BackupDir => _t.Sub("Backups");

    private string WriteDump(string text, string stamp = Stamp, bool record = true, string kind = "netsh")
    {
        Directory.CreateDirectory(BackupDir);
        string path = Path.Combine(BackupDir, $"NETFORGE_{kind}_{stamp}.txt");
        File.WriteAllBytes(path, Ansi.GetBytes(text));
        if (record) _ledger.Record(path);
        return path;
    }

    private string WriteCsv(string text, string stamp = Stamp, bool record = true)
    {
        Directory.CreateDirectory(BackupDir);
        string path = Path.Combine(BackupDir, BackupFiles.CsvNameFor(stamp));
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text));
        if (record) _ledger.Record(path);
        return path;
    }

    private string Build(string path, bool allowUnverified = false) =>
        NetOps.BuildRestoreScript(path, allowUnverified, _ledger, BackupDir);

    private static string CsvRow(string name, string keyword, string value) =>
        $"\"{name}\",\"Speed\",\"Auto\",\"{keyword}\",\"{value}\",\"Auto | 10 Mbps\"";

    // ---------------------------------------------------------------- a genuine backup still restores

    [Fact]
    public void VerifiedBackup_ProducesAScriptThatEmbedsExactlyTheCheckedBytes()
    {
        string file = WriteDump(GoodDump);
        string script = Build(file);

        Assert.Contains(Convert.ToBase64String(Ansi.GetBytes(GoodDump)), script);
        Assert.Contains("netsh.exe exec", script);
        // netsh runs a private copy of the checked bytes, never the file in the user-writable folder.
        Assert.DoesNotContain(Path.GetFileName(file), script);
        Assert.DoesNotContain(file, script);
    }

    [Fact]
    public void VerifiedBackup_WithVerifiedCsv_AddsTheAdapterSection()
    {
        string file = WriteDump(GoodDump);
        WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n");
        string script = Build(file);

        Assert.Contains("Checking adapter driver settings", script);
        Assert.Contains("[WildcardPattern]::Escape", script);
        Assert.Contains("ValidRegistryValues", script);
    }

    [Fact]
    public void RestoreScript_RecordsASafetyBackupFingerprintInHklm()
    {
        string script = Build(WriteDump(GoodDump));
        Assert.Contains(@"HKLM:\SOFTWARE\NETFORGE\Backups", script);
        Assert.Contains("NETFORGE_prerestore_", script);
    }

    [Fact]
    public void CsvSection_NeverPassesFileValuesAsCmdletIdentifiers()
    {
        string file = WriteDump(GoodDump);
        WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n");
        string script = Build(file);

        // Identifiers handed to Set-/Get- come from the live objects ($ad, $cur), and file values are only compared.
        Assert.DoesNotContain("-Name $r.Name", script);
        Assert.DoesNotContain("-RegistryKeyword $r.RegistryKeyword -RegistryValue", script);
        Assert.Contains("$_.Name -eq $r.Name", script);
        Assert.Contains("-RegistryKeyword $cur.RegistryKeyword", script);
    }

    // ---------------------------------------------------------------- tampering

    [Fact]
    public void FileEditedAfterTheBackup_IsRefused()
    {
        string file = WriteDump(GoodDump);
        // Still a perfectly valid netsh dump, so only the fingerprint can tell it was changed.
        File.WriteAllBytes(file, Ansi.GetBytes(GoodDump.Replace("1.1.1.1", "6.6.6.6")));

        var ex = Assert.Throws<InvalidOperationException>(() => Build(file, allowUnverified: true));
        Assert.Contains("changed after NETFORGE saved it", ex.Message);
        Assert.Contains("Nothing was changed", ex.Message);
    }

    [Fact]
    public void ModifiedFile_IsRefused_EvenIfTheCallerAllowsUnverified()
    {
        string file = WriteDump(GoodDump);
        File.AppendAllText(file, "# extra\r\n");
        Assert.Throws<InvalidOperationException>(() => Build(file, allowUnverified: true));
        Assert.Equal(BackupTrustState.Modified, NetOps.GetBackupTrustFor(file, _ledger));
    }

    [Fact]
    public void FileWithNoRecord_IsRefusedUnlessTheUserWasWarned()
    {
        string file = WriteDump(GoodDump, record: false);
        var ex = Assert.Throws<InvalidOperationException>(() => Build(file));
        Assert.Contains("no record", ex.Message);

        Assert.Contains("netsh.exe exec", Build(file, allowUnverified: true));   // after an explicit warning
        Assert.Equal(BackupTrustState.Unknown, NetOps.GetBackupTrustFor(file, _ledger));
    }

    [Fact]
    public void VerifiedDump_WithAChangedCsv_IsRefused()
    {
        string file = WriteDump(GoodDump);
        string csv = WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n");
        File.WriteAllText(csv, Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "2") + "\r\n");

        var ex = Assert.Throws<InvalidOperationException>(() => Build(file));
        Assert.Contains("adapter_properties", ex.Message);
    }

    [Fact]
    public void VerifiedDump_WithAPlantedCsvThatHasNoRecord_IsRefused()
    {
        string file = WriteDump(GoodDump);
        WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n", record: false);
        Assert.Throws<InvalidOperationException>(() => Build(file));
    }

    [Fact]
    public void VerifiedDump_WithNoCsv_RestoresWithoutAnAdapterSection()
    {
        string script = Build(WriteDump(GoodDump));
        Assert.DoesNotContain("Checking adapter driver settings", script);
    }

    // ---------------------------------------------------------------- hostile content is refused even with a record

    [Theory]
    [InlineData("pushd interface\r\nadd helper C:\\evil.dll\r\npopd\r\n")]
    [InlineData("pushd interface\r\nexec C:\\other.txt\r\npopd\r\n")]
    [InlineData("pushd interface ipv4\r\nset interface interface=\"Ethernet\" ^\r\nadd helper x\r\npopd\r\n")]
    [InlineData("!calc\r\n")]
    public void HostileDump_IsRefused_EvenWhenAFingerprintExists(string text)
    {
        string file = WriteDump(text, record: true);
        Assert.Throws<InvalidOperationException>(() => Build(file));
        Assert.Throws<InvalidOperationException>(() => Build(file, allowUnverified: true));
    }

    [Theory]
    [InlineData("not a header\r\nrow\r\n")]
    [InlineData("HEADER\r\n\"Ethernet\",\"a\",\"b\",\"x; calc\",\"1\",\"c\"\r\n")]
    public void HostileCsv_IsRefused(string text)
    {
        string file = WriteDump(GoodDump);
        WriteCsv(text.Replace("HEADER", Header));
        Assert.Throws<InvalidOperationException>(() => Build(file));
    }

    [Fact]
    public void CsvValueThatIsFarTooLong_IsRefused()
    {
        string file = WriteDump(GoodDump);
        WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", new string('9', 300)) + "\r\n");
        Assert.Throws<InvalidOperationException>(() => Build(file));
    }

    // ---------------------------------------------------------------- file names, paths and links

    [Theory]
    [InlineData("NETFORGE_netsh_20260101_120000_000.txt.exe")]
    [InlineData("NETFORGE_netsh_20260101_120000_000.TXT.bak")]
    [InlineData("evil.txt")]
    [InlineData("NETFORGE_netsh_2026.txt")]
    [InlineData("NETFORGE_other_20260101_120000_000.txt")]
    [InlineData("netforge_netsh_20260101_120000_000_x.txt")]
    public void WrongFileName_IsRefused(string name)
    {
        string path = Path.Combine(_t.Path, name);
        File.WriteAllBytes(path, Ansi.GetBytes(GoodDump));
        Assert.Throws<InvalidOperationException>(() => BackupFiles.RequireUsableFile(path));
    }

    [Theory]
    [InlineData(@"\\attacker\share\NETFORGE_netsh_20260101_120000_000.txt")]
    [InlineData("//attacker/share/NETFORGE_netsh_20260101_120000_000.txt")]
    [InlineData(@"\\?\C:\x\NETFORGE_netsh_20260101_120000_000.txt")]
    [InlineData(@"\\.\pipe\NETFORGE_netsh_20260101_120000_000.txt")]
    public void NetworkAndDevicePaths_AreRefused(string path)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => BackupFiles.RequireUsableFile(path));
        Assert.Contains("network shares or device paths", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C:\\x\\NETFORGE_netsh_20260101_120000_000.txt\0")]
    [InlineData("a\nb")]
    public void EmptyOrControlCharacterPaths_AreRefused(string path) =>
        Assert.Throws<InvalidOperationException>(() => BackupFiles.RequireUsableFile(path));

    [Fact]
    public void MissingFile_ThrowsFileNotFound() =>
        Assert.Throws<FileNotFoundException>(() => BackupFiles.RequireUsableFile(Path.Combine(_t.Path, "NETFORGE_netsh_20260101_120000_000.txt")));

    [Fact]
    public void FolderWithABackupName_IsRefused()
    {
        string dir = Path.Combine(_t.Path, "NETFORGE_netsh_20260101_120000_000.txt");
        Directory.CreateDirectory(dir);
        Assert.ThrowsAny<Exception>(() => BackupFiles.RequireUsableFile(dir));
    }

    [Fact]
    public void FileThatIsReallyALink_IsRefused()
    {
        string real = Path.Combine(_t.Path, "secret.txt");
        File.WriteAllText(real, "not a backup");
        string link = Path.Combine(_t.Path, "NETFORGE_netsh_20260101_120000_000.txt");
        if (!TestPowerShell.TryCreateFileLink(link, real)) return;   // this account cannot create symbolic links here

        var ex = Assert.Throws<InvalidOperationException>(() => BackupFiles.RequireUsableFile(link));
        Assert.Contains("link", ex.Message);
    }

    [Fact]
    public void CsvThatIsReallyALink_IsRefused()
    {
        string file = WriteDump(GoodDump);
        string real = Path.Combine(_t.Path, "other.csv");
        File.WriteAllText(real, Header + "\r\n");
        string link = Path.Combine(BackupDir, BackupFiles.CsvNameFor(Stamp));
        if (!TestPowerShell.TryCreateFileLink(link, real)) return;
        _ledger.Record(link);

        Assert.Throws<InvalidOperationException>(() => Build(file));
    }

    [Fact]
    public void FileLargerThanABackupShouldBe_IsRefused()
    {
        string path = Path.Combine(BackupDir, $"NETFORGE_netsh_{Stamp}.txt");
        Directory.CreateDirectory(BackupDir);
        File.WriteAllBytes(path, new byte[BackupValidator.MaxFileBytes + 1]);
        Assert.Throws<InvalidOperationException>(() => Build(path, allowUnverified: true));
    }

    // ---------------------------------------------------------------- Undo only offers backups NETFORGE can vouch for

    [Fact]
    public void LatestBackup_SkipsAPlantedNewerFile_AndReturnsTheGenuineOne()
    {
        string genuine = WriteDump(GoodDump, "20260101_120000_000");
        WriteDump(GoodDump.Replace("1.1.1.1", "6.6.6.6"), "20260301_120000_000", record: false);   // planted, newest name

        var set = NetOps.LatestBackup(BackupDir, _ledger);
        Assert.NotNull(set);
        Assert.Equal(genuine, set!.NetshPath);
    }

    [Fact]
    public void LatestBackup_SkipsAFileThatWasEditedAfterTheBackup()
    {
        string older = WriteDump(GoodDump, "20260101_120000_000");
        string newer = WriteDump(GoodDump, "20260201_120000_000");
        File.WriteAllBytes(newer, Ansi.GetBytes(GoodDump.Replace("1.1.1.1", "6.6.6.6")));

        Assert.Equal(older, NetOps.LatestBackup(BackupDir, _ledger)!.NetshPath);
    }

    [Fact]
    public void LatestBackup_SkipsASetWhoseCsvWasChanged()
    {
        string older = WriteDump(GoodDump, "20260101_120000_000");
        WriteDump(GoodDump, "20260201_120000_000");
        string csv = WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n", "20260201_120000_000");
        File.WriteAllText(csv, Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "9") + "\r\n");

        Assert.Equal(older, NetOps.LatestBackup(BackupDir, _ledger)!.NetshPath);
    }

    [Fact]
    public void LatestBackup_IsNullWhenNothingIsVerified()
    {
        WriteDump(GoodDump, record: false);
        Assert.Null(NetOps.LatestBackup(BackupDir, _ledger));
    }

    [Fact]
    public void LatestBackup_IgnoresSafetyBackupsFromRestores()
    {
        WriteDump(GoodDump, "20260101_120000_000", kind: "prerestore");
        Assert.Null(NetOps.LatestBackup(BackupDir, _ledger));
    }

    [Fact]
    public void LatestBackup_ReturnsTheNewestVerifiedSet_WithItsCsv()
    {
        WriteDump(GoodDump, "20260101_120000_000");
        string newest = WriteDump(GoodDump, "20260201_120000_000");
        string csv = WriteCsv(Header + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n", "20260201_120000_000");

        var set = NetOps.LatestBackup(BackupDir, _ledger)!;
        Assert.Equal(newest, set.NetshPath);
        Assert.Equal(csv, set.CsvPath);
    }

    // ---------------------------------------------------------------- the ledger rules themselves

    [Fact]
    public void Fingerprint_IsLowerCaseHexSha256()
    {
        string fp = BackupFiles.Fingerprint(Encoding.ASCII.GetBytes("abc"));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", fp);
    }

    [Fact]
    public void Evaluate_ComparesCaseInsensitively_AndTreatsABrokenLedgerAsUnknown()
    {
        var l = new FakeLedger();
        byte[] data = Encoding.ASCII.GetBytes("x");
        l.Entries["a.txt"] = BackupFiles.Fingerprint(data).ToUpperInvariant();
        Assert.Equal(BackupTrustState.Verified, BackupFiles.Evaluate("a.txt", data, l));
        Assert.Equal(BackupTrustState.Modified, BackupFiles.Evaluate("a.txt", Encoding.ASCII.GetBytes("y"), l));
        Assert.Equal(BackupTrustState.Unknown, BackupFiles.Evaluate("missing.txt", data, l));
        Assert.Equal(BackupTrustState.Unknown, BackupFiles.Evaluate("a.txt", data, new ThrowingLedger()));
    }

    private sealed class ThrowingLedger : IBackupLedger
    {
        public string? GetFingerprint(string fileName) => throw new InvalidOperationException("registry unavailable");
    }

    [Theory]
    [InlineData("NETFORGE_netsh_20260101_120000_000.txt", true)]
    [InlineData("NETFORGE_netsh_20260101_120000.txt", true)]
    [InlineData("NETFORGE_prerestore_20260101_120000_000.txt", true)]
    [InlineData("NETFORGE_adapter_properties_20260101_120000_000.csv", true)]
    [InlineData("NETFORGE_adapter_properties_20260101_120000_000.txt", false)]
    [InlineData("NETFORGE_export_20260101_120000.zip", false)]
    [InlineData("NETFORGE_notes.docx", false)]
    [InlineData("NETFORGE_netsh_20260101_120000_000.txt\n", false)]
    [InlineData("..\\NETFORGE_netsh_20260101_120000_000.txt", false)]
    public void AnyBackupName_OnlyMatchesTheExactNamesNetforgeMakes(string name, bool expected) =>
        Assert.Equal(expected, BackupFiles.AnyBackupNameRx.IsMatch(name));
}

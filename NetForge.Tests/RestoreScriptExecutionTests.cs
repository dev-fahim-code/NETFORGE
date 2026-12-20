using System.Text;
using NETFORGE;
using Xunit;

namespace NetForge.Tests;

/// <summary>
/// Runs the script that NetOps generates for a restore in a real PowerShell (Windows PowerShell 5.1 on Windows) with the
/// Windows-only commands replaced by recording stand-ins. Nothing touches the network, the registry or an adapter.
/// It checks what the elevated side would actually do: which netsh file it executes, which adapter settings it changes
/// and which fingerprints it records.
/// </summary>
public class RestoreScriptExecutionTests : IDisposable
{
    private readonly TempFolder _t = new();
    private readonly FakeLedger _ledger = new();
    private static readonly Encoding Ansi = Encoding.Latin1;
    private const string Stamp = "20260101_120000_000";

    private const string GoodDump =
        "pushd interface ipv4\r\nset address name=\"Ethernet\" source=dhcp\r\nset dnsservers name=\"Ethernet\" source=static address=1.1.1.1 register=primary validate=no\r\npopd\r\n";

    public void Dispose() => _t.Dispose();

    private string BackupDir => _t.Sub("Backups");

    private string Write(string name, byte[] bytes)
    {
        Directory.CreateDirectory(BackupDir);
        string p = Path.Combine(BackupDir, name);
        File.WriteAllBytes(p, bytes);
        _ledger.Record(p);
        return p;
    }

    private static string CsvRow(string name, string keyword, string value) =>
        $"\"{name}\",\"Setting\",\"Shown\",\"{keyword}\",\"{value}\",\"a | b\"";

    private static string PsQ(string s) => "'" + s.Replace("'", "''") + "'";

    // Stand-ins for the Windows-only commands. Each records what it was asked to do in $global:Log.
    private string Prelude(string dumpToReturn) => @"
$global:Log = New-Object System.Collections.ArrayList
$global:Reg = @{}
$global:RegKey = $false
$env:SystemRoot = " + PsQ(_t.Sub("sysroot")) + @"
New-Item -ItemType Directory -Force -Path (Join-Path $env:SystemRoot 'Temp') | Out-Null
$global:DumpText = " + PsQ(dumpToReturn) + @"
function netsh.exe {
  if ($args[0] -eq 'interface' -and $args[1] -eq 'dump') { $global:DumpText -split ""`r?`n""; $global:LASTEXITCODE = 0; return }
  if ($args[0] -eq 'exec') { [void]$global:Log.Add('NETSH-EXEC-CONTENT:' + [IO.File]::ReadAllText($args[1])); $global:LASTEXITCODE = 0; 'netsh ok'; return }
  $global:LASTEXITCODE = 1
}
function Get-NetAdapter { [pscustomobject]@{ Name = 'Ethernet' }; [pscustomobject]@{ Name = 'Wi*Fi' } }
function Get-NetAdapterAdvancedProperty {
  param($Name, $ErrorAction)
  $w = New-Object System.Management.Automation.WildcardPattern($Name, 'IgnoreCase')
  foreach ($adapter in @('Ethernet', 'Wi*Fi')) {
    if (-not $w.IsMatch($adapter)) { continue }
    [pscustomobject]@{ Name = $adapter; DisplayName = 'Speed'; DisplayValue = 'Auto'; RegistryKeyword = '*SpeedDuplex'; RegistryValue = @('0'); ValidRegistryValues = @('0','1','2'); ValidDisplayValues = @('Auto','10M','100M') }
    [pscustomobject]@{ Name = $adapter; DisplayName = 'Jumbo'; DisplayValue = 'Off'; RegistryKeyword = '*JumboPacket'; RegistryValue = @('1514'); ValidRegistryValues = @(); ValidDisplayValues = @() }
  }
}
function Set-NetAdapterAdvancedProperty {
  param($Name, $RegistryKeyword, $RegistryValue, [switch]$NoRestart, $ErrorAction)
  [void]$global:Log.Add('SET|' + $Name + '|' + $RegistryKeyword + '|' + ($RegistryValue -join ','))
}
function Test-Path {
  param($LiteralPath, $Path)
  if ($LiteralPath -like 'HKLM:*') { return $global:RegKey }
  Microsoft.PowerShell.Management\Test-Path @PSBoundParameters
}
function New-Item {
  param($Path, $ItemType, [switch]$Force, $ErrorAction)
  if ($Path -like 'HKLM:*') { $global:RegKey = $true; [void]$global:Log.Add('NEWKEY|' + $Path); return [pscustomobject]@{} }
  Microsoft.PowerShell.Management\New-Item @PSBoundParameters
}
function New-ItemProperty {
  param($LiteralPath, $Name, $Value, $PropertyType, [switch]$Force, $ErrorAction)
  $global:Reg[$Name] = $Value
}
";

    private const string Epilogue = @"
'@@REG@@'
foreach ($k in $global:Reg.Keys) { $k + '=' + $global:Reg[$k] }
'@@LOG@@'
$global:Log
";

    private (int Code, string Output) Run(string exe, string script, string dumpToReturn = GoodDump) =>
        TestPowerShell.RunScript(exe, Prelude(dumpToReturn) + "\n" + script + "\n" + Epilogue);

    private static string[] Section(string output, string marker)
    {
        var lines = output.Replace("\r", "").Split('\n');
        int start = Array.IndexOf(lines, marker);
        Assert.True(start >= 0, "marker " + marker + " missing in:\n" + output);
        return lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("@@")).Where(l => l.Length > 0).ToArray();
    }

    [Fact]
    public void WholeScript_ExecutesTheCheckedBytes_AndRecordsFingerprintsOfItsOwnSafetyBackup()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        string file = Write($"NETFORGE_netsh_{Stamp}.txt", Ansi.GetBytes(GoodDump));
        string script = NetOps.BuildRestoreScript(file, false, _ledger, BackupDir);

        var (code, output) = Run(exe, script);
        Assert.True(code == 0, output);

        // netsh ran the staged copy of exactly the bytes that were checked.
        string log = string.Join("\n", Section(output, "@@LOG@@"));
        Assert.Contains("NETSH-EXEC-CONTENT:pushd interface ipv4", log);
        Assert.Contains("set dnsservers name=\"Ethernet\" source=static address=1.1.1.1", log);
        Assert.Contains("Restoring network configuration...", output);
        Assert.Contains("Done.", output);

        // The safety backup it just made is registered with the same fingerprint the app later checks.
        var reg = Section(output, "@@REG@@").Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        string dump = Directory.GetFiles(BackupDir, "NETFORGE_prerestore_*.txt").Single();
        string props = Directory.GetFiles(BackupDir, "NETFORGE_adapter_properties_*.csv").Single(f => !f.EndsWith(Stamp + ".csv"));
        Assert.Equal(BackupFiles.Fingerprint(File.ReadAllBytes(dump)), reg[Path.GetFileName(dump)]);
        Assert.Equal(BackupFiles.Fingerprint(File.ReadAllBytes(props)), reg[Path.GetFileName(props)]);

        // ...and the app accepts those files as genuine, as a restore point it made itself.
        var ledger = new FakeLedger();
        foreach (var kv in reg) ledger.Entries[kv.Key] = kv.Value;
        Assert.Equal(BackupTrustState.Verified, BackupFiles.Evaluate(Path.GetFileName(dump), File.ReadAllBytes(dump), ledger));
        Assert.True(BackupValidator.ValidateNetshDump(File.ReadAllBytes(dump), Ansi).Ok);
    }

    [Fact]
    public void AdapterSection_ChangesOnlyWhatTheDriverReports_AndNeverUsesFileValuesAsWildcards()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        string file = Write($"NETFORGE_netsh_{Stamp}.txt", Ansi.GetBytes(GoodDump));
        string csv = BackupValidator.CsvHeader + "\r\n" + string.Join("\r\n", new[]
        {
            CsvRow("Ethernet", "*SpeedDuplex", "2"),          // valid change                         -> set
            CsvRow("Ethernet", "*JumboPacket", "9014"),       // driver lists no choices              -> set
            CsvRow("Ethernet", "*SpeedDuplex", "77"),         // not one of the driver's own values   -> skipped
            CsvRow("Ethernet", "*NoSuchSetting", "1"),        // the driver has no such setting       -> ignored
            CsvRow("Ethernet", "*Speed*", "2"),               // wildcard in the setting name         -> not matched
            CsvRow("*", "*SpeedDuplex", "2"),                 // wildcard adapter name: every adapter -> not an adapter
            CsvRow("Missing Adapter", "*SpeedDuplex", "2"),   // adapter not present                   -> skipped
            CsvRow("Wi*Fi", "*SpeedDuplex", "1"),             // real name containing a star           -> that adapter only
            CsvRow("Ethernet", "*SpeedDuplex", "0"),          // already the current value            -> nothing to do
        }) + "\r\n";
        Write(BackupFiles.CsvNameFor(Stamp), new UTF8Encoding(false).GetBytes(csv));
        string script = NetOps.BuildRestoreScript(file, false, _ledger, BackupDir);

        var (code, output) = Run(exe, script);
        Assert.True(code == 0, output);
        var sets = Section(output, "@@LOG@@").Where(l => l.StartsWith("SET|")).ToArray();

        Assert.Equal(3, sets.Length);
        Assert.Contains("SET|Ethernet|*SpeedDuplex|2", sets);
        Assert.Contains("SET|Ethernet|*JumboPacket|9014", sets);
        Assert.Contains(sets, s => s.StartsWith("SET|Wi") && s.EndsWith("|*SpeedDuplex|1") && s.Contains("Fi"));
        Assert.DoesNotContain(sets, s => s.StartsWith("SET|*|"));
        Assert.DoesNotContain("|77", string.Join("\n", sets));

        Assert.Contains("SKIP: adapter not found: *", output);
        Assert.Contains("SKIP: adapter not found: Missing Adapter", output);
        Assert.Contains("the driver does not accept that value", output);
    }

    [Fact]
    public void AdapterSection_WhenNothingDiffers_SaysSo()
    {
        string? exe = TestPowerShell.Find();
        if (exe == null) return;

        string file = Write($"NETFORGE_netsh_{Stamp}.txt", Ansi.GetBytes(GoodDump));
        Write(BackupFiles.CsvNameFor(Stamp), new UTF8Encoding(false).GetBytes(
            BackupValidator.CsvHeader + "\r\n" + CsvRow("Ethernet", "*SpeedDuplex", "0") + "\r\n"));
        var (code, output) = Run(exe, NetOps.BuildRestoreScript(file, false, _ledger, BackupDir));
        Assert.True(code == 0, output);
        Assert.Contains("Adapter driver settings already match the backup.", output);
        Assert.DoesNotContain(Section(output, "@@LOG@@"), l => l.StartsWith("SET|"));
    }
}

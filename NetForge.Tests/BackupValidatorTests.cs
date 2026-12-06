using System.Text;
using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class NetshDumpTests
{
    private static readonly Encoding Ansi = Encoding.Latin1;

    // The test file may be checked out with LF or CRLF line endings; make the input CRLF either way.
    internal static string Crlf(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static BackupCheck Check(string text, Encoding? enc = null)
    {
        enc ??= Ansi;
        return BackupValidator.ValidateNetshDump(enc.GetBytes(Crlf(text)), enc);
    }

    // Reconstructed from the structure of "netsh interface dump". Real files are checked in RealBackupFilesTests.
    private const string TypicalDump = @"#========================
# Interface configuration
#========================
pushd interface


popd

# End of interface configuration

# ----------------------------------
# IPHTTPS Configuration
# ----------------------------------
pushd interface httpstunnel

reset

popd

# ----------------------------------
# ISATAP Configuration
# ----------------------------------
pushd interface isatap

set state state=default
set router name=default

popd

# ----------------------------------
# Teredo Configuration
# ----------------------------------
pushd interface teredo

set state type=default servername=teredo.ipv6.microsoft.com. refreshinterval=default clientport=default servervirtualip=0.0.0.0

popd

# ----------------------------------
# Portproxy Configuration
# ----------------------------------
pushd interface portproxy

reset
add v4tov4 listenport=8080 listenaddress=0.0.0.0 connectport=80 connectaddress=127.0.0.1

popd

# ----------------------------------
# IPv4 Configuration
# ----------------------------------
pushd interface ipv4

reset
set global icmpredirects=enabled
set interface interface=""Ethernet"" forwarding=enabled advertise=enabled nud=enabled ignoredefaultroutes=disabled
add address name=""Ethernet"" address=192.168.1.20 mask=255.255.255.0
add route prefix=0.0.0.0/0 interface=""Ethernet"" nexthop=192.168.1.1 publish=No
add dnsservers name=""Ethernet"" address=1.1.1.1 index=1 validate=no
add dnsservers name=""Ethernet"" address=8.8.8.8 index=2 validate=no

popd

# ----------------------------------
# IPv6 Configuration
# ----------------------------------
pushd interface ipv6

reset
set global randomizeidentifiers=enabled
set privacy state=enabled
add route prefix=::/0 interface=""Ethernet"" nexthop=fe80::1 siteprefixlength=0 metric=256 publish=No
add dnsservers name=""Ethernet"" address=2606:4700:4700::1111 index=1 validate=no

popd
";

    [Fact]
    public void TypicalDump_IsAccepted() => Assert.True(Check(TypicalDump).Ok, Check(TypicalDump).Message);

    [Fact]
    public void Keywords_AreCaseInsensitive() =>
        Assert.True(Check("PUSHD interface ipv4\nSET global icmpredirects=enabled\nPOPD\n").Ok);

    [Fact]
    public void NonAsciiAdapterName_InsideQuotes_IsAccepted()
    {
        var r = Check("pushd interface ipv4\nset interface interface=\"以太网\" metric=25\npopd\n", Encoding.UTF8);
        Assert.True(r.Ok, r.Message);
    }

    [Fact]
    public void BareWordArgument_IsAccepted() =>
        Assert.True(Check("pushd interface ipv4\nset dynamicport tcp start=49152 num=16384\npopd\n").Ok);

    // ---- everything below must be refused

    public static IEnumerable<object[]> Malicious => new[]
    {
        new object[] { "helper inside a context", "pushd interface\nadd helper C:\\evil.dll\npopd\n" },
        new object[] { "helper at root", "add helper C:\\evil.dll\n" },
        new object[] { "exec", "pushd interface\nexec C:\\other.txt\npopd\n" },
        new object[] { "set file (log to a file)", "pushd interface\nset file open C:\\x.txt\npopd\n" },
        new object[] { "set machine", "pushd interface ipv4\nset machine remote\npopd\n" },
        new object[] { "ampersand", "pushd interface ipv4\nadd dnsservers name=\"Ethernet\" address=1.1.1.1 & calc\npopd\n" },
        new object[] { "pipe in unquoted value", "pushd interface ipv4\nadd dnsservers name=Ethernet address=1.1.1.1|calc\npopd\n" },
        new object[] { "caret continuation", "pushd interface ipv4\nset interface interface=\"Ethernet\" ^\nadd helper x\npopd\n" },
        new object[] { "comment ending in caret", "pushd interface ipv4\n# sneaky ^\nset global a=b\npopd\n" },
        new object[] { "unknown context", "pushd wlan\npopd\n" },
        new object[] { "extra popd", "pushd interface\npopd\npopd\n" },
        new object[] { "unclosed pushd", "pushd interface\n" },
        new object[] { "bang line", "!calc\n" },
        new object[] { "reset with arguments", "pushd interface\nreset now\npopd\n" },
        new object[] { "command outside pushd", "set global a=b\n" },
        new object[] { "verb with junk suffix", "pushd interface ipv4\nsetx global a=b\npopd\n" },
        new object[] { "unterminated quote", "pushd interface ipv4\nset interface interface=\"Eth metric=1\npopd\n" },
        new object[] { "text after closing quote", "pushd interface ipv4\nset interface interface=\"Eth\"x metric=1\npopd\n" },
        new object[] { "Kelvin sign pretending to be K", "pushd interface ipv4\nset \u212Aeep a=b\npopd\n" },
    };

    [Theory]
    [MemberData(nameof(Malicious))]
    public void TamperedDump_IsRejected(string why, string text)
    {
        var r = Check(text, Encoding.UTF8);
        Assert.False(r.Ok, "accepted: " + why);
        Assert.False(string.IsNullOrEmpty(r.Message));
    }

    [Fact]
    public void NonAsciiOutsideQuotes_IsRejected() =>
        Assert.False(Check("pushd interface ipv4\nset interface interface=Ét metric=1\npopd\n").Ok);

    [Fact]
    public void LoneCarriageReturn_IsRejected() =>
        Assert.False(BackupValidator.ValidateNetshDump(Encoding.ASCII.GetBytes("pushd interface\rset global a=b\r\npopd\r\n"), Ansi).Ok);

    [Fact]
    public void CtrlZ_IsRejected() =>
        Assert.False(BackupValidator.ValidateNetshDump(Encoding.ASCII.GetBytes("pushd interface\r\npopd\r\n\x1a"), Ansi).Ok);

    [Fact]
    public void Utf16File_IsRejected() =>
        Assert.False(BackupValidator.ValidateNetshDump(Encoding.Unicode.GetBytes("pushd interface\r\npopd\r\n"), Ansi).Ok);

    [Fact]
    public void EmptyFile_IsRejected() =>
        Assert.False(BackupValidator.ValidateNetshDump(Array.Empty<byte>(), Ansi).Ok);

    [Fact]
    public void OversizedFile_IsRejected() =>
        Assert.False(BackupValidator.ValidateNetshDump(new byte[BackupValidator.MaxFileBytes + 1], Ansi).Ok);

    [Fact]
    public void Rejection_ReportsTheLine()
    {
        var r = Check("pushd interface\n\nadd helper C:\\evil.dll\npopd\n");
        Assert.False(r.Ok);
        Assert.Equal(3, r.Line);
    }
}

public class AdapterCsvTests
{
    private const string Header = BackupValidator.CsvHeader;
    private const string Row = "\"Ethernet\",\"Flow Control\",\"Disabled\",\"*FlowControl\",\"0\",\"Disabled | Rx Enabled | Tx Enabled\"";

    private static BackupCheck Check(string text, out string? result, bool bom = true)
    {
        var bytes = new UTF8Encoding(bom).GetPreamble().Concat(Encoding.UTF8.GetBytes(NetshDumpTests.Crlf(text))).ToArray();
        return BackupValidator.ValidateAdapterCsv(bytes, out result);
    }

    [Fact]
    public void ValidCsv_IsAccepted_AndBomIsRemoved()
    {
        var r = Check(Header + "\n" + Row + "\n", out var text);
        Assert.True(r.Ok, r.Message);
        Assert.NotNull(text);
        Assert.False(text![0] == '\uFEFF');
    }

    // Real rows from a NETFORGE backup: a null DisplayValue is written as ,, with no quotes.
    [Fact]
    public void NullFields_WrittenAsBareCommas_AreAccepted()
    {
        var rows = "\"Ethernet\",\"Gigabit Lite\",\"Disabled\",\"GigaLite\",\"0\",\"Disabled | Enabled\"\n"
                 + "\"Ethernet\",\"Network Address\",,\"NetworkAddress\",\"\",\"\"\n"
                 + "\"Ethernet\",\"Power Saving Mode\",\"Disabled\",\"PowerSavingMode\",\"0\",\"Disabled | Enabled\"\n";
        var r = Check(Header + "\n" + rows, out var text);
        Assert.True(r.Ok, r.Message + " line " + r.Line);
        Assert.NotNull(text);
    }

    [Fact]
    public void NullLastField_IsAccepted() =>
        Assert.True(Check(Header + "\n\"Ethernet\",\"a\",\"b\",\"*K\",\"0\",\n", out _).Ok);

    [Fact]
    public void HeaderOnly_IsAccepted() => Assert.True(Check(Header + "\n", out _).Ok);

    [Fact]
    public void NoPropertiesPlaceholder_IsAccepted_WithNothingToRestore()
    {
        var r = BackupValidator.ValidateAdapterCsv(Encoding.ASCII.GetBytes("No adapter advanced properties found.\r\n"), out var text);
        Assert.True(r.Ok);
        Assert.Null(text);
    }

    [Theory]
    [InlineData("wrong header", "\"A\",\"B\"\n")]
    [InlineData("extra column", Header + "\n\"Ethernet\",\"a\",\"b\",\"*K\",\"0\",\"v\",\"extra\"\n")]
    [InlineData("missing column", Header + "\n\"Ethernet\",\"a\",\"b\",\"*K\",\"0\"\n")]
    [InlineData("unterminated quote", Header + "\n\"Ethernet,\"a\",\"b\",\"*K\",\"0\",\"v\"\n")]
    [InlineData("keyword with space", Header + "\n\"Ethernet\",\"a\",\"b\",\"bad key\",\"0\",\"v\"\n")]
    [InlineData("keyword with semicolon", Header + "\n\"Ethernet\",\"a\",\"b\",\"K;calc\",\"0\",\"v\"\n")]
    [InlineData("empty adapter name", Header + "\n\"\",\"a\",\"b\",\"*K\",\"0\",\"v\"\n")]
    [InlineData("unquoted field", Header + "\nEthernet,\"a\",\"b\",\"*K\",\"0\",\"v\"\n")]
    public void TamperedCsv_IsRejected(string why, string text)
    {
        var r = Check(text, out var result);
        Assert.False(r.Ok, "accepted: " + why);
        Assert.Null(result);
    }

    [Fact]
    public void ControlCharacter_IsRejected() =>
        Assert.False(Check(Header + "\n" + Row.Replace("Disabled |", "Dis\u0007abled |") + "\n", out _).Ok);

    [Fact]
    public void InvalidUtf8_IsRejected() =>
        Assert.False(BackupValidator.ValidateAdapterCsv(new byte[] { 0xFF, 0xFE, 0xFD }, out _).Ok);
}

/// <summary>
/// Runs the validator over real backups dropped into TestData/real-dumps (see the README there).
/// With no files present this passes without checking anything.
/// </summary>
public class RealBackupFilesTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "TestData", "real-dumps");

    [Fact]
    public void RealNetshBackups_AreAccepted()
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var f in Directory.GetFiles(Dir, "NETFORGE_*.txt"))
        {
            // Latin1 decoding is enough here: structure is ASCII, other characters only matter inside quotes.
            var r = BackupValidator.ValidateNetshDump(File.ReadAllBytes(f), Encoding.Latin1);
            Assert.True(r.Ok, $"{Path.GetFileName(f)} line {r.Line}: {r.Message}");
        }
    }

    [Fact]
    public void RealAdapterCsvBackups_AreAccepted()
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var f in Directory.GetFiles(Dir, "NETFORGE_adapter_properties_*.csv"))
        {
            var r = BackupValidator.ValidateAdapterCsv(File.ReadAllBytes(f), out _);
            Assert.True(r.Ok, $"{Path.GetFileName(f)} line {r.Line}: {r.Message}");
        }
    }
}

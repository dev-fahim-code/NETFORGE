using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NETFORGE;

public record AdapterInfo(string Name, string Description, string Status, string Speed,
    string? Gateway, bool IsVirtual, bool IsWireless, int IfIndex);

public record DnsPlan(bool IsDhcp, string[] V4, string[] V6, string Label, bool Doh = false, string? DohTemplate = null);

/// <summary>How much a DNS provider blocks. The speed test never auto-selects a provider above Malware.</summary>
public enum DnsFilter { None, Malware, Ads, Family }

/// <summary>One built-in DNS provider: addresses, optional DoH template and a short "best for" note.</summary>
public record DnsProviderInfo(string Key, string BestFor, string[] V4, string[] V6, string? DohTemplate,
    DnsFilter Filter, string Note)
{
    /// <summary>Text shown in the Provider dropdown: the name plus what it is best for.</summary>
    public string Label => $"{Key}  ·  Best for {BestFor}";
}

/// <summary>What the Overview shows for one active network adapter (bound to the adapter cards).</summary>
public record AdapterDetail(string Name, string Subtitle, bool IsPrimary, bool IsVirtual, string Ip, string Gateway,
    string Speed, string Dns4, string Dns6, string? FirstDns);

public record ProfileTarget(string[] Names, string[] Values);

/// <summary>The DNS servers an adapter uses right now. StaticV4/StaticV6: true = typed in by hand, false = handed out by the router (DHCP), null = could not tell.</summary>
public record ActiveDnsInfo(string Adapter, string[] V4, string[] V6, bool? StaticV4, bool? StaticV6);

public record DnsBenchResult(string Name, string Ip, int Sent, int Ok, double MedianMs, double AvgMs, double PingMs);

public record RegionResult(string Name, string Host, int Tries, int Ok, double MedianMs, double MinMs);

public record BackupSet(string NetshPath, string? CsvPath, DateTime Time);

public static class NetOps
{
    static NetOps()
    {
        // Needed so netsh/ipconfig output (OEM code page) can be decoded on .NET 10.
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
    }

    // ------------------------------------------------------------------ paths / helpers

    public static string BackupDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NETFORGE", "Backups");

    private static string PowerShellExe =>
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private static string SystemExe(string name) => Path.Combine(Environment.SystemDirectory, name);

    public static bool IsAdmin()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// True when this copy of NETFORGE.exe sits in a folder ordinary users cannot write to (Program Files, Windows).
    /// Only then is "Restart as administrator" safe to offer; see <see cref="ElevationPolicy"/>.
    /// </summary>
    public static bool CanOfferSelfElevation() => ElevationPolicy.IsProtectedLocation(Environment.ProcessPath, new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.Windows)
    });

    /// <summary>Windows 11 (build 22000+) supports DNS over HTTPS through PowerShell.</summary>
    public static bool SupportsDoh() => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Escape text for use inside a PowerShell single-quoted string (incl. curly quotes).</summary>
    public static string Q(string s) => ElevatedScript.Quote(s);

    /// <summary>
    /// Strict dotted-quad IPv4 check. Returns the canonical text (so forms like 0x08.8.8.8, which
    /// IPAddress.TryParse accepts but PowerShell rejects, never reach the elevated script) and rejects
    /// addresses that can never be a DNS server: 0.x.x.x, multicast and broadcast/reserved (224+).
    /// Loopback stays allowed because a local resolver (Pi-hole, dnscrypt-proxy) is a valid setup.
    /// </summary>
    public static bool TryNormalizeIPv4(string value, out string normalized)
    {
        normalized = "";
        if (value.Count(c => c == '.') != 3) return false;
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 0 || b[0] >= 224) return false;
        normalized = ip.ToString();
        return true;
    }

    public static bool ValidIPv4(string value) => TryNormalizeIPv4(value, out _);

    /// <summary>
    /// Strict IPv6 check. Returns the canonical (compressed) text. Rejects zone ids (fe80::1%12), brackets,
    /// prefix lengths, "::" (unspecified), multicast and IPv4-mapped forms, none of which can be a DNS server.
    /// Loopback (::1) stays allowed for a local resolver.
    /// </summary>
    public static bool TryNormalizeIPv6(string value, out string normalized)
    {
        normalized = "";
        value = value.Trim();
        if (value.Length == 0 || !value.Contains(':') || value.IndexOfAny(new[] { '%', '/', '[', ']', ' ' }) >= 0) return false;
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (ip.IsIPv4MappedToIPv6 || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6Multicast) return false;
        normalized = ip.ToString();
        return true;
    }

    public static bool ValidIPv6(string value) => TryNormalizeIPv6(value, out _);

    public static bool ValidHost(string h) =>
        h.Length is > 0 and <= 253 && h[0] != '-' &&
        h.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '_');

    /// <summary>Tidy what a person typed as a ping target: trims, drops "https://" and any "/path" or ":port".</summary>
    public static string CleanHostInput(string text)
    {
        string s = (text ?? "").Trim();
        int scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        // "host:443" -> "host" (but keep IPv6 literals, which contain several colons)
        if (s.Count(c => c == ':') == 1) s = s[..s.IndexOf(':')];
        return s.Trim();
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

    // Must stay a method (not a static field): static field initializers run before the static
    // constructor registers the code-page provider.
    private static Encoding OemEncoding()
    {
        // The OEM code page is a system-wide setting; the user's culture can differ from it.
        try { return Encoding.GetEncoding((int)GetOEMCP()); }
        catch { return Encoding.UTF8; }
    }

    // Windows PowerShell's "-Encoding Default" (used for the netsh dump) is the system ANSI code page.
    private static Encoding AnsiEncoding()
    {
        try { return Encoding.GetEncoding((int)GetACP()); }
        catch { return Encoding.Latin1; }
    }

    /// <summary>Index of the IPv4 interface Windows would really use to reach the internet, or -1.</summary>
    private static int BestRouteIndex()
    {
        try { return GetBestInterface(0x01010101 /* 1.1.1.1, byte-order neutral */, out uint idx) == 0 ? (int)idx : -1; }
        catch { return -1; }
    }

    private static string PsList(IEnumerable<string> items) => string.Join(",", items.Select(i => "'" + Q(i) + "'"));

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToList();
        int m = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2.0;
    }

    // ------------------------------------------------------------------ adapters

    private static readonly Regex VirtualRx = new(
        @"Hyper-V|vEthernet|VMware|VirtualBox|Virtual|TAP-|TAP |VPN|WireGuard|Wintun|Npcap|Bluetooth|Pseudo|ZeroTier|Tailscale|Miniport|Teredo|isatap",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<AdapterInfo> GetAdapters()
    {
        var list = new List<AdapterInfo>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

            string speed = "—";
            string? gateway = null;
            try { if (n.Speed > 0) speed = $"{n.Speed / 1_000_000.0:0.#} Mbps"; } catch { }
            try
            {
                gateway = n.GetIPProperties().GatewayAddresses
                    .Select(g => g.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any))
                    .Select(a => a.ToString())
                    .FirstOrDefault();
            }
            catch { }

            int ifIndex = -1;
            try { ifIndex = n.GetIPProperties().GetIPv4Properties().Index; } catch { } // throws when IPv4 is not bound

            bool virt = VirtualRx.IsMatch(n.Description) || VirtualRx.IsMatch(n.Name);
            list.Add(new AdapterInfo(n.Name, n.Description, n.OperationalStatus.ToString(), speed, gateway,
                virt, n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211, ifIndex));
        }
        return list.OrderBy(a => a.IsVirtual).ToList(); // physical adapters first (stable sort)
    }

    /// <summary>Pick the adapter that most likely carries internet traffic.</summary>
    public static AdapterInfo? PickPrimary(IEnumerable<AdapterInfo> adapters)
    {
        var up = adapters.Where(a => a.Status == "Up").ToList();
        int best = BestRouteIndex(); // with Ethernet + Wi-Fi both up, this is the one actually carrying traffic
        return up.FirstOrDefault(a => a.IfIndex == best && a.Gateway != null && !a.IsVirtual)
            ?? up.FirstOrDefault(a => a.Gateway != null && !a.IsVirtual)
            ?? up.FirstOrDefault(a => a.Gateway != null)
            ?? up.FirstOrDefault(a => !a.IsVirtual)
            ?? up.FirstOrDefault();
    }

    private static string KindOf(NetworkInterfaceType t) => t switch
    {
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => "Ethernet",
        NetworkInterfaceType.Ppp or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => "Mobile / PPP",
        _ => t.ToString()
    };

    /// <summary>
    /// Everything the Overview shows for every adapter that is currently connected (Status = Up): addresses,
    /// gateway, speed and the IPv4 and IPv6 DNS servers kept apart. One pass over the network interfaces.
    /// </summary>
    public static List<AdapterDetail> DescribeActive(IEnumerable<AdapterInfo> adapters, AdapterInfo? primary)
    {
        var nics = new Dictionary<string, NetworkInterface>();
        try { foreach (var n in NetworkInterface.GetAllNetworkInterfaces()) nics.TryAdd(n.Name, n); } catch { }

        var result = new List<AdapterDetail>();
        foreach (var a in adapters.Where(a => a.Status == "Up"))
        {
            string ip = "—", dns4 = "None found", dns6 = "None";
            string? first = null;
            string kind = "";
            if (nics.TryGetValue(a.Name, out var nic))
            {
                kind = KindOf(nic.NetworkInterfaceType);
                try
                {
                    var props = nic.GetIPProperties();
                    var v4 = props.UnicastAddresses.FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (v4 != null) ip = v4.Address.ToString();

                    var d4 = props.DnsAddresses.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).ToList();
                    var d6 = props.DnsAddresses
                        .Where(d => d.AddressFamily == AddressFamily.InterNetworkV6 && !d.IsIPv6SiteLocal)   // fec0:: = placeholder, not a real server
                        .Select(d => d.ToString())
                        .Select(t => t.Contains('%') ? t[..t.IndexOf('%')] : t)                              // drop the zone id (fe80::1%12)
                        .ToList();
                    if (d4.Count > 0) dns4 = string.Join(", ", d4);
                    if (d6.Count > 0) dns6 = string.Join(", ", d6);
                    first = d4.FirstOrDefault() ?? d6.FirstOrDefault();
                }
                catch { }
            }

            string subtitle = kind.Length > 0 && !string.Equals(kind, a.Name, StringComparison.OrdinalIgnoreCase)
                ? a.Description + "  ·  " + kind
                : a.Description;
            result.Add(new AdapterDetail(a.Name, subtitle, primary != null && a.Name == primary.Name, a.IsVirtual,
                ip, a.Gateway ?? "Not detected", a.Speed, dns4, dns6, first));
        }
        // Real adapters first, and the one carrying the internet before the others.
        return result.OrderBy(d => d.IsVirtual).ThenBy(d => !d.IsPrimary).ToList();
    }

    // ------------------------------------------------------------------ process runners

    /// <summary>Run a program without elevation and capture stdout + stderr (no deadlocks).</summary>
    public static string Run(string exe, string args, int timeoutMs = 30000)
    {
        var enc = OemEncoding();
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exe);
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException(Path.GetFileName(exe) + " timed out.");
        }
        Task.WaitAll(so, se);
        return (so.Result + Environment.NewLine + se.Result).Trim();
    }

    /// <summary>Run a PowerShell script without elevation (read-only queries).</summary>
    public static string Ps(string script)
    {
        string full = "$ProgressPreference='SilentlyContinue'\n$ErrorActionPreference='Stop'\ntry {\n" + script +
                      "\n} catch { 'ERROR: ' + $_.Exception.Message; exit 1 }";
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        return Run(PowerShellExe,
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand {encoded}", 60000);
    }

    /// <summary>
    /// Run a PowerShell script with administrator rights and capture its output; throws if it failed.
    /// Normal mode: one UAC prompt per call (declining throws Win32Exception 1223).
    /// If NETFORGE itself was started as administrator, no prompt is shown at all.
    ///
    /// Only the script runs elevated, never NETFORGE.exe: the elevated process is Windows PowerShell from the
    /// system folder, started with a tiny command line that carries the SHA-256 of the script file (see
    /// <see cref="ElevatedScript"/>). Results come back through a private named pipe, so the elevated side never
    /// writes to a path in a user-writable folder.
    /// </summary>
    public static string RunElevated(string body, int timeoutMs = 180000)
    {
        string ps1 = Path.Combine(Path.GetTempPath(), $"netforge_{Guid.NewGuid():N}.ps1");
        using var pipe = new ElevatedOutputPipe();   // listening before the elevated process exists
        try
        {
            var launch = ElevatedScript.Prepare(body, ps1, pipe.Name);
            // CreateNew: never write through a file or link that already exists at this path.
            using (var fs = new FileStream(ps1, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                fs.Write(launch.ScriptBytes, 0, launch.ScriptBytes.Length);

            ProcessStartInfo psi;
            if (IsAdmin())
                psi = new ProcessStartInfo(PowerShellExe, launch.Arguments) { UseShellExecute = false, CreateNoWindow = true };
            else
                psi = new ProcessStartInfo(PowerShellExe, launch.Arguments)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
            if (!p.WaitForExit(timeoutMs))
                throw new TimeoutException("The operation timed out. It may still be running; check the result before retrying.");

            string text = pipe.Finish();
            if (p.ExitCode == ElevatedScript.ExitIntegrity)
                throw new InvalidOperationException("The elevated script failed its integrity check, so it was not run. Nothing was changed.");
            if (p.ExitCode == ElevatedScript.ExitNoChannel)
                throw new InvalidOperationException("NETFORGE could not open its private result channel to the elevated step, so the step was not run. Nothing was changed.");
            if (p.ExitCode != 0)
                throw new InvalidOperationException(text.Length > 0 ? text : $"The operation failed (exit code {p.ExitCode}).");
            return text;
        }
        finally
        {
            TryDelete(ps1);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    // ------------------------------------------------------------------ backup / restore / undo

    private const string BackupTemplate = @"
New-Item -ItemType Directory -Force -Path '@@DIR@@' -ErrorAction Stop | Out-Null
netsh.exe interface dump | Out-File -LiteralPath '@@DUMP@@' -Encoding Default -Width 4096 -ErrorAction Stop
if ($LASTEXITCODE -ne 0) { throw 'netsh interface dump failed.' }
$rows = @(foreach ($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue)) { Get-NetAdapterAdvancedProperty -Name $a.Name -ErrorAction SilentlyContinue })
if ($rows.Count -gt 0) {
  $rows | Select-Object Name,DisplayName,DisplayValue,RegistryKeyword,@{n='RegistryValue';e={$_.RegistryValue -join ','}},@{n='ValidValues';e={$_.ValidDisplayValues -join ' | '}} | Export-Csv -LiteralPath '@@PROPS@@' -NoTypeInformation -Encoding UTF8 -ErrorAction Stop
} else {
  'No adapter advanced properties found.' | Out-File -LiteralPath '@@PROPS@@' -Encoding Default -ErrorAction Stop
}
# Record a fingerprint of both files where only administrators can write (HKLM). Undo and restore use it to
# tell a file NETFORGE made from one that was edited, replaced or planted afterwards.
try {
  $lk = 'HKLM:\SOFTWARE\NETFORGE\Backups'
  if (-not (Test-Path -LiteralPath $lk)) { New-Item -Path $lk -Force -ErrorAction Stop | Out-Null }
  foreach ($bf in @('@@DUMP@@', '@@PROPS@@')) {
    $fp = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes($bf))).Replace('-','').ToLowerInvariant()
    New-ItemProperty -LiteralPath $lk -Name ([IO.Path]::GetFileName($bf)) -Value $fp -PropertyType String -Force -ErrorAction Stop | Out-Null
  }
} catch { 'WARNING: could not record a fingerprint for this backup (' + $_.Exception.Message + '). It can still be restored with Restore backup file, after a warning.' }
'Backup created:'
'  @@DUMP@@'
'  @@PROPS@@'
''
";

    /// <summary>Script text that writes a backup pair (netsh dump + adapter-property CSV). prefix = netsh or prerestore.</summary>
    private static string BackupScript(string prefix = "netsh", string? dir = null)
    {
        dir ??= BackupDir;
        Directory.CreateDirectory(dir); // created as the normal user so the folder stays user-owned
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        string dump = Path.Combine(dir, $"NETFORGE_{prefix}_{stamp}.txt");
        string props = Path.Combine(dir, $"NETFORGE_adapter_properties_{stamp}.csv");
        return BackupTemplate
            .Replace("@@DIR@@", Q(dir))
            .Replace("@@DUMP@@", Q(dump))
            .Replace("@@PROPS@@", Q(props));
    }

    public static string CreateBackup() => RunElevated(BackupScript());

    private static IBackupLedger Ledger => new RegistryBackupLedger();

    /// <summary>
    /// The newest automatic backup (made right before the last change) that NETFORGE can prove it made: its
    /// fingerprint is recorded and still matches, and so is the adapter-settings CSV if there is one. Files that were
    /// changed, planted or made by an older version are skipped. Safety backups from restores are ignored.
    /// </summary>
    public static BackupSet? LatestBackup() => LatestBackup(BackupDir, Ledger);

    internal static BackupSet? LatestBackup(string backupDir, IBackupLedger ledger)
    {
        try
        {
            if (!Directory.Exists(backupDir)) return null;
            foreach (var file in new DirectoryInfo(backupDir).GetFiles("NETFORGE_netsh_*.txt")
                         .Where(f => BackupFiles.NetshNameRx.IsMatch(f.Name))
                         .OrderByDescending(f => f.Name)
                         .Take(200))   // bounded, but far more than a normal folder holds
            {
                if (!BackupFiles.IsRegularFile(file) || file.Length > BackupValidator.MaxFileBytes) continue;
                if (BackupFiles.Evaluate(file.Name, File.ReadAllBytes(file.FullName), ledger) != BackupTrustState.Verified) continue;

                string stamp = BackupFiles.NetshNameRx.Match(file.Name).Groups["stamp"].Value;
                var csv = new FileInfo(Path.Combine(backupDir, BackupFiles.CsvNameFor(stamp)));
                string? csvPath = null;
                if (csv.Exists)
                {
                    // Same rule RestoreBackup applies: a CSV that cannot be verified makes the whole set unusable.
                    if (!BackupFiles.IsRegularFile(csv) || csv.Length > BackupValidator.MaxFileBytes) continue;
                    if (BackupFiles.Evaluate(csv.Name, File.ReadAllBytes(csv.FullName), ledger) != BackupTrustState.Verified) continue;
                    csvPath = csv.FullName;
                }
                return new BackupSet(file.FullName, csvPath, file.LastWriteTime);
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// How far the given backup file can be trusted (see <see cref="BackupTrustState"/>). Throws
    /// InvalidOperationException with a plain message for a path that is not an acceptable backup file at all.
    /// </summary>
    public static BackupTrustState GetBackupTrust(string netshPath) => GetBackupTrustFor(netshPath, Ledger);

    internal static BackupTrustState GetBackupTrustFor(string netshPath, IBackupLedger ledger)
    {
        string full = BackupFiles.RequireUsableFile(netshPath);
        return BackupFiles.Evaluate(Path.GetFileName(full), ReadBackupFile(full), ledger);
    }

    private const string CsvRestoreTemplate = @"
''
'Checking adapter driver settings...'
$restored = 0
$issues = 0
$csv = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('@@CSV@@'))
# Names and keywords from the file are only compared as plain text, never used as wildcards, and the identifiers
# handed to the cmdlets come from the live adapter and property objects, not from the file. A value the driver
# itself lists as the allowed choices must be one of them.
$physical = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue)
foreach ($r in @($csv | ConvertFrom-Csv)) {
  if ([string]::IsNullOrEmpty($r.RegistryKeyword) -or [string]::IsNullOrEmpty($r.RegistryValue)) { continue }
  $ad = $physical | Where-Object { $_.Name -eq $r.Name } | Select-Object -First 1
  if (-not $ad) { 'SKIP: adapter not found: ' + $r.Name; $issues++; continue }
  $esc = [WildcardPattern]::Escape($ad.Name)
  $cur = Get-NetAdapterAdvancedProperty -Name $esc -ErrorAction SilentlyContinue | Where-Object { $_.RegistryKeyword -eq $r.RegistryKeyword } | Select-Object -First 1
  if (-not $cur) { continue }
  if (($cur.RegistryValue -join ',') -eq $r.RegistryValue) { continue }
  $new = @($r.RegistryValue -split ',')
  $allowed = @($cur.ValidRegistryValues | Where-Object { $null -ne $_ })
  if ($allowed.Count -gt 0 -and @($new | Where-Object { $allowed -notcontains $_ }).Count -gt 0) {
    'SKIP: ' + $ad.Name + ' / ' + $cur.DisplayName + ' - the driver does not accept that value.'; $issues++; continue
  }
  try {
    Set-NetAdapterAdvancedProperty -Name $esc -RegistryKeyword $cur.RegistryKeyword -RegistryValue $new -NoRestart -ErrorAction Stop
    'RESTORED: ' + $ad.Name + ' / ' + $cur.DisplayName + ' = ' + $r.DisplayValue
    $restored++
  } catch { 'FAIL: ' + $ad.Name + ' / ' + $cur.DisplayName + ' - ' + $_.Exception.Message; $issues++ }
}
if ($restored -eq 0 -and $issues -eq 0) { 'Adapter driver settings already match the backup.' }
";

    /// <summary>
    /// Restore a backup: network configuration (netsh dump) plus any adapter settings that changed since
    /// (from the matching CSV). A safety backup of the current state is made first.
    ///
    /// The backup folder is writable by any program running as the user, so the files are never trusted on their
    /// own. Four independent checks, all before any UAC prompt, and a failure of any one changes nothing:
    ///  1. the path must be a local, regular file with an exact NETFORGE backup name (no links, no network paths);
    ///  2. the file must match the fingerprint the elevated backup step recorded in HKLM (administrator-only
    ///     writable). A file that was changed is refused; one with no record (older version, another PC) is refused
    ///     unless the caller passes allowUnverified after warning the user;
    ///  3. <see cref="BackupValidator"/> allows only an explicit list of netsh commands and adapter properties;
    ///  4. exactly the bytes that passed are embedded in the elevated script (verified by SHA-256 in
    ///     <see cref="ElevatedScript"/>) and nothing is executed from the original path.
    /// </summary>
    public static string RestoreBackup(string netshPath, bool allowUnverified = false) =>
        RunElevated(BuildRestoreScript(netshPath, allowUnverified, Ledger, BackupDir));

    /// <summary>
    /// All of the checks described on <see cref="RestoreBackup"/> plus the text of the elevated script. Nothing is
    /// run here, so the refusal rules can be unit tested; it throws before any UAC prompt when a file is not trusted.
    /// </summary>
    internal static string BuildRestoreScript(string netshPath, bool allowUnverified, IBackupLedger ledger, string backupDir)
    {
        string full = BackupFiles.RequireUsableFile(netshPath);
        string name = Path.GetFileName(full);
        byte[] netshBytes = ReadBackupFile(full);

        var trust = BackupFiles.Evaluate(name, netshBytes, ledger);
        if (trust == BackupTrustState.Modified) throw ModifiedBackup(name);
        if (trust == BackupTrustState.Unknown && !allowUnverified)
            throw new InvalidOperationException(
                $"Restore cancelled: NETFORGE has no record of making '{name}' on this PC, so it cannot confirm the file is unchanged. Nothing was changed.");

        var check = BackupValidator.ValidateNetshDump(netshBytes, AnsiEncoding());
        if (!check.Ok) throw RejectedBackup(full, check);

        string? csvText = null;
        string stamp = BackupFiles.NetshNameRx.Match(name).Groups["stamp"].Value;
        string csvPath = Path.Combine(Path.GetDirectoryName(full) ?? backupDir, BackupFiles.CsvNameFor(stamp));
        if (File.Exists(csvPath))
        {
            BackupFiles.RequireRegularFile(csvPath);
            byte[] csvBytes = ReadBackupFile(csvPath);
            var csvTrust = BackupFiles.Evaluate(Path.GetFileName(csvPath), csvBytes, ledger);
            // The two files of a set are recorded together, so a verified dump must come with a verified CSV.
            if (csvTrust == BackupTrustState.Modified || (trust == BackupTrustState.Verified && csvTrust != BackupTrustState.Verified))
                throw ModifiedBackup(Path.GetFileName(csvPath));
            var csvCheck = BackupValidator.ValidateAdapterCsv(csvBytes, out csvText);
            if (!csvCheck.Ok) throw RejectedBackup(csvPath, csvCheck);
        }

        var sb = new StringBuilder(BackupScript("prerestore", backupDir));
        sb.AppendLine("'Restoring network configuration...'");
        // The checked bytes are written to a new file under C:\Windows\Temp (users cannot modify files an
        // administrator creates there) and that copy is what netsh runs.
        sb.AppendLine("$bytes = [Convert]::FromBase64String('" + Convert.ToBase64String(netshBytes) + "')");
        sb.AppendLine("$f = Join-Path $env:SystemRoot ('Temp\\netforge_restore_' + [guid]::NewGuid().ToString('N') + '.txt')");
        sb.AppendLine("try {");
        sb.AppendLine("  try {");
        sb.AppendLine("    $fs = [IO.File]::Open($f, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)");
        sb.AppendLine("    try { $fs.Write($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }");
        sb.AppendLine("  } catch { throw ('Could not stage the checked backup file: ' + $_.Exception.Message) }");
        sb.AppendLine("  $o = (& netsh.exe exec $f 2>&1 | Out-String).Trim()");
        sb.AppendLine("  if ($LASTEXITCODE -ne 0) { throw ('netsh exec failed: ' + $o) }");
        sb.AppendLine("  if ($o) { $o }");
        sb.AppendLine("} finally { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue }");
        if (csvText != null)
            sb.Append(CsvRestoreTemplate.Replace("@@CSV@@", Convert.ToBase64String(new UTF8Encoding(false).GetBytes(csvText))));
        sb.AppendLine("''");
        sb.AppendLine("'Done. If an adapter setting does not take effect, disconnect/reconnect the adapter or restart Windows.'");
        return sb.ToString();
    }

    private static byte[] ReadBackupFile(string path)
    {
        var fi = new FileInfo(path);
        if (fi.Length > BackupValidator.MaxFileBytes)
            throw new InvalidOperationException($"Restore cancelled: '{fi.Name}' is larger than a NETFORGE backup should be. Nothing was changed.");
        return File.ReadAllBytes(path);
    }

    private static InvalidOperationException ModifiedBackup(string name)
    {
        AppLog.Error($"Restore refused for {name}: it no longer matches the fingerprint NETFORGE recorded.");
        return new InvalidOperationException(
            $"Restore cancelled: '{name}' was changed after NETFORGE saved it, so it is not trusted. Nothing was changed.");
    }

    private static InvalidOperationException RejectedBackup(string path, BackupCheck check)
    {
        string name = Path.GetFileName(path);
        string where = check.Line > 0 ? $" (line {check.Line})" : "";
        AppLog.Error($"Restore refused for {name}: {check.Message}{where}");
        return new InvalidOperationException(
            $"Restore cancelled: '{name}' is not an unmodified NETFORGE backup{where}. {check.Message} Nothing was changed.");
    }

    /// <summary>Keep only the newest <paramref name="keepSets"/> backup sets (txt + csv). Returns how many sets were deleted.</summary>
    public static int PruneBackups(int keepSets)
    {
        try
        {
            if (!Directory.Exists(BackupDir)) return 0;
            // Only files with exactly the names NETFORGE gives its backups; nothing else in the folder is touched.
            var nameRx = new Regex(
                @"^NETFORGE_(?:(?:netsh|prerestore)_(?<s>\d{8}_\d{6}(?:_\d{3})?)\.txt|adapter_properties_(?<s>\d{8}_\d{6}(?:_\d{3})?)\.csv)\z",
                RegexOptions.CultureInvariant);
            var groups = new DirectoryInfo(BackupDir).GetFiles("NETFORGE_*")
                .Select(f => (File: f, M: nameRx.Match(f.Name)))
                .Where(x => x.M.Success)
                .GroupBy(x => x.M.Groups["s"].Value)
                .OrderByDescending(g => g.Key)
                .Skip(Math.Max(0, keepSets))
                .ToList();
            int deleted = 0;
            foreach (var g in groups)
            {
                foreach (var x in g) TryDelete(x.File.FullName);
                deleted++;
            }
            return deleted;
        }
        catch { return 0; }
    }

    // ------------------------------------------------------------------ DNS

    /// <summary>
    /// The built-in DNS providers, in the order they appear in the dropdown. Addresses were checked against each
    /// provider's own documentation. Mullvad is deliberately missing: it shut its public DNS down on 2 Nov 2026.
    /// </summary>
    public static readonly DnsProviderInfo[] Providers =
    {
        // Fast, unfiltered
        new("Cloudflare", "fast everyday browsing",
            new[] { "1.1.1.1", "1.0.0.1" }, new[] { "2606:4700:4700::1111", "2606:4700:4700::1001" },
            "https://cloudflare-dns.com/dns-query", DnsFilter.None,
            "No filtering. One of the fastest resolvers in most countries."),
        new("Google", "reliability and compatibility",
            new[] { "8.8.8.8", "8.8.4.4" }, new[] { "2001:4860:4860::8888", "2001:4860:4860::8844" },
            "https://dns.google/dns-query", DnsFilter.None,
            "No filtering. Very reliable and works everywhere."),
        new("Control D", "fast, unfiltered and private",
            new[] { "76.76.2.0", "76.76.10.0" }, new[] { "2606:1a40::", "2606:1a40:1::" },
            "https://freedns.controld.com/p0", DnsFilter.None,
            "No filtering (Control D free resolver p0)."),
        new("DNS.SB", "privacy-focused, no filtering",
            new[] { "185.222.222.222", "45.11.45.11" }, new[] { "2a09::", "2a11::" },
            "https://doh.dns.sb/dns-query", DnsFilter.None,
            "No filtering. Privacy-focused public resolver."),
        new("NextDNS", "your own filter rules (free account)",
            new[] { "45.90.28.0", "45.90.30.0" }, new[] { "2a07:a8c0::", "2a07:a8c1::" },
            null, DnsFilter.None,
            "Works as a plain resolver with no account. For your own block lists, make a free profile at nextdns.io and enter the addresses it shows you under Custom. No encrypted (DoH) option here because that needs your own profile ID."),

        // Block malware / phishing only
        new("Quad9", "blocking malware, with privacy",
            new[] { "9.9.9.9", "149.112.112.112" }, new[] { "2620:fe::fe", "2620:fe::9" },
            "https://dns.quad9.net/dns-query", DnsFilter.Malware,
            "Blocks known malicious and phishing domains. Non-profit."),
        new("Cloudflare Security", "blocking malware and phishing",
            new[] { "1.1.1.2", "1.0.0.2" }, new[] { "2606:4700:4700::1112", "2606:4700:4700::1002" },
            "https://security.cloudflare-dns.com/dns-query", DnsFilter.Malware,
            "Cloudflare speed plus a malware filter (1.1.1.1 for Families, malware only)."),
        new("OpenDNS", "phishing protection and reliability",
            new[] { "208.67.222.222", "208.67.220.220" }, new[] { "2620:119:35::35", "2620:119:53::53" },
            "https://doh.opendns.com/dns-query", DnsFilter.Malware,
            "Cisco's long-running resolver. Blocks known phishing sites."),
        new("DNS4EU", "EU-based malware protection",
            new[] { "86.54.11.1", "86.54.11.201" }, new[] { "2a13:1001::86:54:11:1", "2a13:1001::86:54:11:201" },
            "https://protective.joindns4.eu/dns-query", DnsFilter.Malware,
            "European Union-funded resolver (Protective mode: blocks malware, phishing and command-and-control domains)."),

        // Block ads and trackers
        new("AdGuard", "blocking ads and trackers",
            new[] { "94.140.14.14", "94.140.15.15" }, new[] { "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff" },
            "https://dns.adguard-dns.com/dns-query", DnsFilter.Ads,
            "Blocks ads, trackers and phishing domains for every app on the PC."),
        new("Control D Ads", "blocking ads, trackers and malware",
            new[] { "76.76.2.2", "76.76.10.2" }, new[] { "2606:1a40::2", "2606:1a40:1::2" },
            "https://freedns.controld.com/p2", DnsFilter.Ads,
            "Control D free resolver p2: blocks malware, ads and trackers."),

        // Family filters
        new("Cloudflare Family", "keeping adult sites out",
            new[] { "1.1.1.3", "1.0.0.3" }, new[] { "2606:4700:4700::1113", "2606:4700:4700::1003" },
            "https://family.cloudflare-dns.com/dns-query", DnsFilter.Family,
            "Blocks malware and adult content."),
        new("AdGuard Family", "family-safe browsing",
            new[] { "94.140.14.15", "94.140.15.16" }, new[] { "2a10:50c0::bad1:ff", "2a10:50c0::bad2:ff" },
            "https://family.adguard-dns.com/dns-query", DnsFilter.Family,
            "Blocks ads, trackers and adult content, and turns on Safe Search."),
        new("OpenDNS FamilyShield", "blocking adult sites (IPv4 only)",
            new[] { "208.67.222.123", "208.67.220.123" }, Array.Empty<string>(),
            "https://doh.familyshield.opendns.com/dns-query", DnsFilter.Family,
            "Blocks adult content. OpenDNS publishes no IPv6 addresses for it, so your IPv6 DNS is left unchanged."),
        new("CleanBrowsing Family", "a strict family filter",
            new[] { "185.228.168.168", "185.228.169.168" }, new[] { "2a0d:2a00:1::", "2a0d:2a00:2::" },
            "https://doh.cleanbrowsing.org/doh/family-filter/", DnsFilter.Family,
            "Blocks adult content and proxy/VPN sites, and turns on Safe Search."),
    };

    public const string AutomaticKey = "Automatic (DHCP)";
    public const string CustomKey = "Custom";

    public static DnsProviderInfo? GetProvider(string key) => Providers.FirstOrDefault(p => p.Key == key);

    public static bool IsDnsPreset(string provider) => GetProvider(provider) != null;

    /// <summary>True when the provider has a free encrypted-DNS (DoH) address that Windows can use.</summary>
    public static bool HasDoh(string provider) => GetProvider(provider)?.DohTemplate != null;

    /// <summary>Validate DNS input BEFORE asking for elevation.</summary>
    public static DnsPlan PlanDns(string provider, string primary, string secondary, bool doh = false,
        string primary6 = "", string secondary6 = "")
    {
        if (provider == AutomaticKey) return new DnsPlan(true, Array.Empty<string>(), Array.Empty<string>(), provider);

        var info = GetProvider(provider);
        if (info != null)
        {
            if (!doh) return new DnsPlan(false, info.V4, info.V6, provider);
            if (!SupportsDoh())
                throw new ArgumentException("Encrypted DNS (DoH) needs Windows 11. Untick the DoH box to use normal DNS.");
            if (info.DohTemplate == null)
                throw new ArgumentException(provider + " has no free encrypted-DNS (DoH) address. Untick the DoH box to use it as normal DNS.");
            return new DnsPlan(false, info.V4, info.V6, provider + " (encrypted)", true, info.DohTemplate);
        }

        if (doh) throw new ArgumentException("Encrypted DNS (DoH) is only available with the built-in providers. Untick the DoH box for custom servers.");

        primary = (primary ?? "").Trim();
        secondary = (secondary ?? "").Trim();
        primary6 = (primary6 ?? "").Trim();
        secondary6 = (secondary6 ?? "").Trim();
        if (primary.Length == 0 && secondary.Length == 0 && primary6.Length == 0 && secondary6.Length == 0)
            throw new ArgumentException("Enter at least one DNS server: an IPv4 address (like 1.1.1.1), an IPv6 address (like 2606:4700:4700::1111), or both.");

        var v4 = new List<string>();
        if (primary.Length > 0)
        {
            if (primary.Contains(':')) throw new ArgumentException("That looks like an IPv6 address. Type it in the IPv6 boxes instead.");
            if (!TryNormalizeIPv4(primary, out string p1)) throw new ArgumentException("The custom primary IPv4 DNS is not a valid, usable address (like 1.1.1.1).");
            v4.Add(p1);
        }
        if (secondary.Length > 0)
        {
            if (primary.Length == 0) throw new ArgumentException("Enter the primary IPv4 DNS before the secondary one.");
            if (secondary.Contains(':')) throw new ArgumentException("That looks like an IPv6 address. Type it in the IPv6 boxes instead.");
            if (!TryNormalizeIPv4(secondary, out string p2)) throw new ArgumentException("The custom secondary IPv4 DNS is not a valid, usable address (leave it empty to skip).");
            if (!v4.Contains(p2)) v4.Add(p2);
        }

        var v6 = new List<string>();
        if (primary6.Length > 0)
        {
            if (primary6.Contains('.') && !primary6.Contains(':')) throw new ArgumentException("That looks like an IPv4 address. Type it in the IPv4 boxes instead.");
            if (!TryNormalizeIPv6(primary6, out string q1)) throw new ArgumentException("The custom primary IPv6 DNS is not a valid address (like 2606:4700:4700::1111). Do not add [brackets], /64 or %zone.");
            v6.Add(q1);
        }
        if (secondary6.Length > 0)
        {
            if (primary6.Length == 0) throw new ArgumentException("Enter the primary IPv6 DNS before the secondary one.");
            if (secondary6.Contains('.') && !secondary6.Contains(':')) throw new ArgumentException("That looks like an IPv4 address. Type it in the IPv4 boxes instead.");
            if (!TryNormalizeIPv6(secondary6, out string q2)) throw new ArgumentException("The custom secondary IPv6 DNS is not a valid address (leave it empty to skip).");
            if (!v6.Contains(q2)) v6.Add(q2);
        }
        return new DnsPlan(false, v4.ToArray(), v6.ToArray(), "Custom");
    }

    private const string DnsShowLines =
        "Get-DnsClientServerAddress -InterfaceAlias $n -ErrorAction Stop | ForEach-Object { $fam = if ($_.AddressFamily -eq 2) { 'IPv4' } else { 'IPv6' }; '  ' + $fam + ': ' + ($_.ServerAddresses -join ', ') }";

    private const string DohShowLines = @"
''
'Encrypted DNS (DoH) servers known to Windows:'
if (Get-Command Get-DnsClientDohServerAddress -ErrorAction SilentlyContinue) {
  $d = @(Get-DnsClientDohServerAddress -ErrorAction SilentlyContinue)
  if ($d.Count -eq 0) { '  (none)' }
  foreach ($x in $d) { '  ' + $x.ServerAddress + '  ->  ' + $x.DohTemplate + '   auto-upgrade: ' + $x.AutoUpgrade }
} else { '  (not supported on this Windows version)' }
";

    public static string ApplyDns(string adapter, DnsPlan plan)
    {
        var sb = new StringBuilder(BackupScript());
        sb.AppendLine("$n = '" + Q(adapter) + "'");
        if (plan.IsDhcp)
        {
            sb.AppendLine("Set-DnsClientServerAddress -InterfaceAlias $n -ResetServerAddresses -ErrorAction Stop");
            sb.AppendLine("'DNS reset to automatic (DHCP).'");
        }
        else
        {
            if (plan.V4.Length > 0)
            {
                sb.AppendLine("Set-DnsClientServerAddress -InterfaceAlias $n -ServerAddresses @(" + PsList(plan.V4) + ") -ErrorAction Stop");
                sb.AppendLine("'IPv4 DNS set: " + Q(string.Join(", ", plan.V4)) + "'");
            }
            else
            {
                sb.AppendLine("'IPv4 DNS left unchanged.'");
            }
            if (plan.V6.Length > 0)
            {
                // A custom IPv6-only change must not fail silently, so it is an error there; for a preset it is only a note.
                string onFail = plan.V4.Length > 0
                    ? "'NOTE: IPv6 DNS not changed (' + $_.Exception.Message + ')'"
                    : "throw $_";
                sb.AppendLine("try { Set-DnsClientServerAddress -InterfaceAlias $n -ServerAddresses @(" + PsList(plan.V6) +
                              ") -ErrorAction Stop; 'IPv6 DNS set: " + Q(string.Join(", ", plan.V6)) +
                              "' } catch { " + onFail + " }");
            }
            else
            {
                sb.AppendLine("'IPv6 DNS left unchanged.'");
            }
            if (plan.Doh && plan.DohTemplate != null)
            {
                sb.AppendLine("$tpl = '" + Q(plan.DohTemplate) + "'");
                sb.AppendLine("foreach ($s in @(" + PsList(plan.V4.Concat(plan.V6)) + ")) {");
                sb.AppendLine("  try {");
                sb.AppendLine("    if (-not (Get-DnsClientDohServerAddress -ServerAddress $s -ErrorAction SilentlyContinue)) {");
                sb.AppendLine("      Add-DnsClientDohServerAddress -ServerAddress $s -DohTemplate $tpl -AllowFallbackToUdp $true -AutoUpgrade $true -ErrorAction Stop | Out-Null");
                sb.AppendLine("      'Encrypted DNS (DoH) registered for ' + $s");
                sb.AppendLine("    } else {");
                sb.AppendLine("      Set-DnsClientDohServerAddress -ServerAddress $s -AutoUpgrade $true -ErrorAction Stop | Out-Null");
                sb.AppendLine("      'Encrypted DNS (DoH) enabled for ' + $s");
                sb.AppendLine("    }");
                sb.AppendLine("  } catch { 'NOTE: DoH not set up for ' + $s + ': ' + $_.Exception.Message }");
                sb.AppendLine("}");
            }
        }
        sb.AppendLine("ipconfig.exe /flushdns | Out-Null");
        sb.AppendLine("if ($LASTEXITCODE -eq 0) { 'DNS cache flushed.' } else { 'NOTE: DNS cache flush failed (the DNS servers were still changed).' }");
        sb.AppendLine("''");
        sb.AppendLine("'Resulting DNS servers:'");
        sb.AppendLine(DnsShowLines);
        return RunElevated(sb.ToString());
    }

    public static string ShowDns(string adapter) =>
        Ps("$n = '" + Q(adapter) + "'\n" + DnsShowLines + "\n" + DohShowLines);

    public static string FlushDns() => RunElevated(
        "$r = (ipconfig.exe /flushdns 2>&1 | Out-String).Trim()\n" +
        "if ($LASTEXITCODE -ne 0) { throw ('DNS cache flush failed: ' + $r) }\n" +
        "$r");

    // ------------------------------------------------------------------ repair (renew / full reset)

    private const string StepFunction = @"
function Step([string]$title, [scriptblock]$cmd, [bool]$strict) {
  $title
  $o = (& $cmd 2>&1 | Out-String).Trim()
  if ($strict -and $LASTEXITCODE -ne 0) { throw ($title + ' failed: ' + $o) }
  if ($o) { '  ' + ($o -replace '\r?\n', ' | ') }
}
";

    /// <summary>Flush DNS and renew the IP address. No settings are changed.</summary>
    public static string RenewConnection() => RunElevated(StepFunction + @"
Step 'Flushing DNS cache...' { ipconfig.exe /flushdns } $true
Step 'Releasing IP address...' { ipconfig.exe /release } $false
Step 'Renewing IP address...' { ipconfig.exe /renew } $false
''
'Done. Your connection may take a few seconds to come back.'
");

    /// <summary>Winsock + TCP/IP reset (needs a restart). A backup is made first so Undo can restore static IP settings.</summary>
    public static string FullNetworkReset() => RunElevated(BackupScript() + StepFunction + @"
Step 'Flushing DNS cache...' { ipconfig.exe /flushdns } $true
Step 'Resetting Winsock...' { netsh.exe winsock reset } $true
Step 'Resetting TCP/IP stack...' { netsh.exe int ip reset } $true
Step 'Renewing IP address...' { ipconfig.exe /renew } $false
''
'DONE. Restart Windows now to finish the reset.'
'If something looks wrong afterwards, use Undo last change.'
");

    // ------------------------------------------------------------------ adapter tuning

    private static readonly ProfileTarget[] EthernetTargets =
    {
        new(new[] { "Speed & Duplex" }, new[] { "Auto Negotiation" }), // never force 1 Gbps
        new(new[] { "Energy-Efficient Ethernet", "Energy Efficient Ethernet" }, new[] { "Disabled" }),
        new(new[] { "Green Ethernet" }, new[] { "Disabled" }),
        new(new[] { "Gigabit Lite" }, new[] { "Disabled" }),
        new(new[] { "Auto Disable Gigabit" }, new[] { "Disabled" }),
        new(new[] { "WOL & Shutdown Link Speed" }, new[] { "Not Speed Down" }),
        new(new[] { "IPv4 Checksum Offload" }, new[] { "Rx & Tx Enabled" }),
        new(new[] { "TCP Checksum Offload (IPv4)" }, new[] { "Rx & Tx Enabled" }),
        new(new[] { "UDP Checksum Offload (IPv4)" }, new[] { "Rx & Tx Enabled" }),
        new(new[] { "Large Send Offload v2 (IPv4)" }, new[] { "Enabled" }),
    };

    private static readonly ProfileTarget[] WifiTargets =
    {
        new(new[] { "Roaming Aggressiveness" }, new[] { "1. Lowest", "Lowest" }),
        new(new[] { "Transmit Power" }, new[] { "5. Highest", "Highest" }),
        new(new[] { "MIMO Power Save Mode" }, new[] { "No SMPS" }),
        new(new[] { "Packet Coalescing" }, new[] { "Disabled" }),
    };

    private static string TargetsLiteral(ProfileTarget[] targets) =>
        "@(" + string.Join(",", targets.Select(t =>
            "@{names=@(" + PsList(t.Names) + ");values=@(" + PsList(t.Values) + ")}")) + ")";

    private const string AdapterTemplate = @"
$n = '@@ADAPTER@@'
$apply = @@APPLY@@
$targets = @@TARGETS@@
$a = Get-NetAdapter -Name $n -ErrorAction Stop
'Adapter: ' + $a.Name + ' / ' + $a.InterfaceDescription
'Link speed: ' + $a.LinkSpeed
'Profile: @@PROFILE@@'
''
$cSet = 0; $cSame = 0; $cSkip = 0; $cFail = 0
foreach ($t in $targets) {
  $p = $null
  foreach ($name in $t.names) {
    $p = Get-NetAdapterAdvancedProperty -Name $n -DisplayName $name -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) { break }
  }
  if (-not $p) { 'SKIP: ' + $t.names[0] + ' (not supported by this driver)'; $cSkip++; continue }
  $target = $null
  foreach ($v in $t.values) { if ($p.ValidDisplayValues -contains $v) { $target = $v; break } }
  if ($null -eq $target) { 'SKIP: ' + $p.DisplayName + ' (wanted value unavailable; valid: ' + ($p.ValidDisplayValues -join ' | ') + ')'; $cSkip++; continue }
  if ($p.DisplayValue -eq $target) { 'SAME: ' + $p.DisplayName + ' = ' + $target; $cSame++; continue }
  if (-not $apply) { 'WOULD SET: ' + $p.DisplayName + ' : ' + $p.DisplayValue + ' -> ' + $target; $cSet++; continue }
  try {
    Set-NetAdapterAdvancedProperty -Name $n -DisplayName $p.DisplayName -DisplayValue $target -NoRestart -ErrorAction Stop
    'SET: ' + $p.DisplayName + ' : ' + $p.DisplayValue + ' -> ' + $target
    $cSet++
  } catch {
    'FAIL: ' + $p.DisplayName + ' - ' + $_.Exception.Message
    $cFail++
  }
}
''
'Summary: ' + $cSet + ' @@VERB@@, ' + $cSame + ' already set, ' + $cSkip + ' not supported by this driver, ' + $cFail + ' failed'
";

    private static string AdapterScript(string adapter, bool wifi, bool apply) =>
        AdapterTemplate
            .Replace("@@ADAPTER@@", Q(adapter))
            .Replace("@@APPLY@@", apply ? "$true" : "$false")
            .Replace("@@TARGETS@@", TargetsLiteral(wifi ? WifiTargets : EthernetTargets))
            .Replace("@@PROFILE@@", wifi ? "Wi-Fi performance" : "Conservative Ethernet")
            .Replace("@@VERB@@", apply ? "changed" : "would be changed");

    public static string PreviewAdapter(string adapter, bool wifi) =>
        Ps(AdapterScript(adapter, wifi, apply: false) + "\n''\n'Preview only - nothing was changed.'");

    public static string ApplyAdapterProfile(string adapter, bool wifi) =>
        RunElevated(BackupScript() + AdapterScript(adapter, wifi, apply: true) +
            "\n''\n'Settings staged. NETFORGE did not restart the adapter - disconnect/reconnect it or reboot if a change does not take effect.'");

    // ------------------------------------------------------------------ TCP / MTU

    private const string TcpTemplate = @"
function Nt($a) {
  $ErrorActionPreference = 'Continue'
  $o = (& netsh.exe int tcp set global $a 2>&1 | Out-String).Trim()
  if ($LASTEXITCODE -ne 0) { throw ('netsh failed for ' + $a + ': ' + $o) }
  'OK: ' + $a
}
@@CMDS@@
''
'Current TCP global settings:'
(& netsh.exe int tcp show global | Out-String).Trim()
";

    public static string TcpStatus() =>
        Run(SystemExe("netsh.exe"), "int tcp show global") + "\n\n" +
        Run(SystemExe("netsh.exe"), "int ipv4 show dynamicport tcp");

    public static string ApplyTcpSafe() => RunElevated(BackupScript() + TcpTemplate.Replace("@@CMDS@@",
        "Nt 'autotuninglevel=normal'\nNt 'rss=enabled'\nNt 'ecncapability=disabled'"));

    public static string ResetTcp() => RunElevated(BackupScript() + TcpTemplate.Replace("@@CMDS@@",
        "Nt 'autotuninglevel=normal'\nNt 'rss=default'\nNt 'ecncapability=default'"));

    public static string SetMtu(string adapter, int mtu)
    {
        if (mtu < 576 || mtu > 9000) throw new ArgumentException("MTU must be between 576 and 9000.");
        string script = BackupScript() + @"
$n = '" + Q(adapter) + @"'
Set-NetIPInterface -InterfaceAlias $n -AddressFamily IPv4 -NlMtuBytes " + mtu.ToString(CultureInfo.InvariantCulture) + @" -ErrorAction Stop
'IPv4 MTU is now: ' + (Get-NetIPInterface -InterfaceAlias $n -AddressFamily IPv4 -ErrorAction Stop).NlMtu
";
        return RunElevated(script);
    }

    // ------------------------------------------------------------------ DNS benchmark

    private static readonly string[] BenchDomains =
    {
        "google.com", "youtube.com", "facebook.com", "amazon.com",
        "wikipedia.org", "microsoft.com", "github.com", "cloudflare.com"
    };

    /// <summary>The built-in providers as (name, primary IPv4).</summary>
    public static IEnumerable<(string Name, string Ip)> PresetServers() =>
        Providers.Select(p => (p.Key, p.V4[0]));

    /// <summary>The built-in providers as (name + " (IPv6)", primary IPv6).</summary>
    public static IEnumerable<(string Name, string Ip)> PresetServersV6() =>
        Providers.Where(p => p.V6.Length > 0).Select(p => (p.Key + " (IPv6)", p.V6[0]));

    /// <summary>First IPv4 DNS server currently used by an adapter, or null.</summary>
    public static string? CurrentDnsV4(string adapter)
    {
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.Name != adapter) continue;
                return n.GetIPProperties().DnsAddresses
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// The DNS servers an adapter is really using (IPv4 and IPv6) and whether they were set by hand or come from the
    /// router. Reads only; needs no administrator rights. Returns null if the adapter cannot be found.
    /// </summary>
    public static ActiveDnsInfo? DetectDns(string adapter)
    {
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.Name != adapter) continue;
                var dns = n.GetIPProperties().DnsAddresses;
                string[] v4 = dns.Where(d => d.AddressFamily == AddressFamily.InterNetwork).Select(d => d.ToString()).ToArray();
                string[] v6 = dns
                    .Where(d => d.AddressFamily == AddressFamily.InterNetworkV6 && !d.IsIPv6SiteLocal)   // fec0:: = placeholder, not a real server
                    .Select(d => d.ToString())
                    .Select(t => t.Contains('%') ? t[..t.IndexOf('%')] : t)                              // drop the zone id (fe80::1%12)
                    .ToArray();
                return new ActiveDnsInfo(adapter, v4, v6, HasManualDns(n.Id, "Tcpip"), HasManualDns(n.Id, "Tcpip6"));
            }
        }
        catch (Exception ex) { AppLog.Error("Detect DNS: " + ex.Message); }
        return null;
    }

    /// <summary>
    /// True when DNS servers were typed in by hand for this adapter (Windows then stores them as "NameServer" under the
    /// adapter's id); false when they come from the router; null when the registry could not be read.
    /// </summary>
    private static bool? HasManualDns(string interfaceId, string stack)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\" + stack + @"\Parameters\Interfaces\" + interfaceId);
            if (key == null) return null;
            return !string.IsNullOrWhiteSpace(key.GetValue("NameServer") as string);
        }
        catch { return null; }
    }

    /// <summary>One ICMP echo; returns the round-trip time in ms, or null if there was no reply.</summary>
    public static async Task<long?> QuickPingAsync(string host, int timeoutMs = 1500)
    {
        try
        {
            using var ping = new Ping();
            for (int attempt = 0; attempt < 2; attempt++)   // one retry: a single lost echo is not an outage
            {
                var r = await ping.SendPingAsync(host, timeoutMs);
                if (r.Status == IPStatus.Success) return r.RoundtripTime;
            }
            return null;
        }
        catch { return null; }
    }

    public static byte[] BuildDnsQuery(ushort id, string domain)
    {
        var ms = new MemoryStream();
        ms.WriteByte((byte)(id >> 8)); ms.WriteByte((byte)(id & 0xFF));
        ms.WriteByte(0x01); ms.WriteByte(0x00);          // flags: recursion desired
        ms.WriteByte(0); ms.WriteByte(1);                // 1 question
        for (int i = 0; i < 6; i++) ms.WriteByte(0);     // no answer/authority/extra records
        foreach (string label in domain.Split('.'))
        {
            byte[] b = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)b.Length);
            ms.Write(b, 0, b.Length);
        }
        ms.WriteByte(0);
        ms.WriteByte(0); ms.WriteByte(1);                // type A
        ms.WriteByte(0); ms.WriteByte(1);                // class IN
        return ms.ToArray();
    }

    /// <summary>One real DNS lookup over UDP. Returns milliseconds, or null on timeout/error.</summary>
    private static async Task<double?> QueryDnsAsync(IPAddress server, string domain, int timeoutMs)
    {
        ushort id = (ushort)Random.Shared.Next(0, 65536);
        byte[] query = BuildDnsQuery(id, domain);
        UdpClient udp;
        // A PC with IPv6 switched off cannot even create an IPv6 socket: that is "no reply", not a crash.
        try { udp = new UdpClient(server.AddressFamily); }
        catch (SocketException) { return null; }
        using var cts = new CancellationTokenSource(timeoutMs);
        var sw = Stopwatch.StartNew();
        using (udp)
        try
        {
            await udp.SendAsync(query, query.Length, new IPEndPoint(server, 53));
            while (true)
            {
                var r = await udp.ReceiveAsync(cts.Token);
                byte[] buf = r.Buffer;
                if (buf.Length < 12 || buf[0] != (byte)(id >> 8) || buf[1] != (byte)(id & 0xFF)) continue;
                sw.Stop();
                bool isResponse = (buf[2] & 0x80) != 0;
                int rcode = buf[3] & 0x0F;
                int answers = (buf[6] << 8) | buf[7];
                if (isResponse && rcode == 0 && answers > 0) return sw.Elapsed.TotalMilliseconds;
                return null;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>
    /// Typical response time (median of 3 real lookups, after one warm-up) of one DNS server, in ms.
    /// Returns null when the server does not answer. Needs no administrator rights.
    /// </summary>
    public static async Task<double?> DnsLatencyAsync(string serverIp, int timeoutMs = 1500)
    {
        if (!IPAddress.TryParse(serverIp, out var ip)) return null;

        // Warm-up: the first lookup of a name can be a cache miss on the server and would inflate the figure.
        // All three names are warmed first, so the timed lookups below are answered from the server's cache.
        double? first = await QueryDnsAsync(ip, BenchDomains[0], timeoutMs);
        if (first == null) first = await QueryDnsAsync(ip, BenchDomains[0], timeoutMs); // one retry: a UDP packet can be lost
        if (first == null) return null;                                                 // not answering: stop early
        await QueryDnsAsync(ip, BenchDomains[1], timeoutMs);
        await QueryDnsAsync(ip, BenchDomains[2], timeoutMs);

        var times = new List<double>();
        for (int i = 0; i < 3; i++)
        {
            double? t = await QueryDnsAsync(ip, BenchDomains[i], timeoutMs);
            if (t.HasValue) times.Add(t.Value);
        }
        return times.Count > 0 ? Median(times) : null;
    }

    /// <summary>
    /// Tests each DNS server with real lookups (3 rounds x 8 popular sites) plus 3 pings.
    /// Needs no administrator rights. Call from the UI thread; <paramref name="log"/> and <paramref name="progress"/> run there too.
    /// <paramref name="progress"/> gets (servers finished, servers in total, the server about to be tested).
    /// </summary>
    public static async Task<List<DnsBenchResult>> BenchmarkDnsAsync(
        IEnumerable<(string Name, string Ip)> servers, Action<string> log, int rounds = 3, int timeoutMs = 2000,
        Action<int, int, string>? progress = null)
    {
        var list = servers.ToList();
        var results = new List<DnsBenchResult>();
        int v6InARow = 0;          // IPv6 servers in a row that did not answer at all
        bool skipV6 = false;
        int finished = 0;          // counted at the top of the loop, so the "continue" paths below need no bookkeeping
        foreach (var (name, ipText) in list)
        {
            progress?.Invoke(finished++, list.Count, name);
            var ip = IPAddress.Parse(ipText);
            bool isV6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
            if (isV6 && skipV6)
            {
                log($"Skipping {name}: your connection does not seem to reach IPv6 DNS servers.");
                results.Add(new DnsBenchResult(name, ipText, 0, 0, 0, 0, -1));
                continue;
            }
            log($"Testing {name} ({ipText}) ...");

            // Warm-up, not counted. Two tries: one lost UDP packet must not condemn a server.
            double? warm = await QueryDnsAsync(ip, BenchDomains[0], timeoutMs);
            if (warm == null) warm = await QueryDnsAsync(ip, BenchDomains[0], timeoutMs);
            if (warm == null)
            {
                // Not answering at all: do not wait for 24 more timeouts (that would take about a minute per server).
                results.Add(new DnsBenchResult(name, ipText, 2, 0, 0, 0, -1));
                if (isV6 && ++v6InARow >= 3) skipV6 = true;
                continue;
            }
            if (isV6) v6InARow = 0;

            var times = new List<double>();
            int sent = 0;
            for (int round = 0; round < rounds; round++)
            {
                foreach (string domain in BenchDomains)
                {
                    sent++;
                    double? t = await QueryDnsAsync(ip, domain, timeoutMs);
                    if (t.HasValue) times.Add(t.Value);
                }
            }

            var rtts = new List<long>();
            using (var ping = new Ping())
            {
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        var r = await ping.SendPingAsync(ip, 1000);
                        if (r.Status == IPStatus.Success) rtts.Add(r.RoundtripTime);
                    }
                    catch { }
                }
            }

            results.Add(new DnsBenchResult(name, ipText, sent, times.Count, Median(times),
                times.Count > 0 ? times.Average() : 0, rtts.Count > 0 ? rtts.Average() : -1));
        }
        progress?.Invoke(list.Count, list.Count, "");
        return results;
    }

    // ------------------------------------------------------------------ game region test

    /// <summary>
    /// AWS regional endpoints. Many games (Valorant among them) run on cloud servers, so these show which
    /// part of the world your connection reaches fastest. They are NOT the game's own servers.
    /// </summary>
    public static readonly (string Name, string Host)[] GameRegions =
    {
        ("Mumbai (India)", "dynamodb.ap-south-1.amazonaws.com"),
        ("Singapore", "dynamodb.ap-southeast-1.amazonaws.com"),
        ("Hong Kong", "dynamodb.ap-east-1.amazonaws.com"),
        ("Tokyo (Japan)", "dynamodb.ap-northeast-1.amazonaws.com"),
        ("Seoul (Korea)", "dynamodb.ap-northeast-2.amazonaws.com"),
        ("Sydney (Australia)", "dynamodb.ap-southeast-2.amazonaws.com"),
        ("Bahrain (Middle East)", "dynamodb.me-south-1.amazonaws.com"),
        ("Frankfurt (Germany)", "dynamodb.eu-central-1.amazonaws.com"),
        ("London (UK)", "dynamodb.eu-west-2.amazonaws.com"),
        ("N. Virginia (US East)", "dynamodb.us-east-1.amazonaws.com"),
        ("Oregon (US West)", "dynamodb.us-west-2.amazonaws.com"),
        ("Sao Paulo (Brazil)", "dynamodb.sa-east-1.amazonaws.com"),
    };

    /// <summary>Time to open a TCP connection (one round trip), in ms; null on timeout/error.</summary>
    private static async Task<double?> TcpConnectAsync(string host, int port, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var client = new TcpClient();
        var sw = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (OperationCanceledException) { return null; }
        catch (SocketException) { return null; }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary><paramref name="progress"/> gets (regions finished, regions in total, the region about to be tested).</summary>
    public static async Task<List<RegionResult>> TestRegionsAsync(Action<string> log, int attempts = 4, int timeoutMs = 1500,
        Action<int, int, string>? progress = null)
    {
        var results = new List<RegionResult>();
        int finished = 0;
        foreach (var (name, host) in GameRegions)
        {
            progress?.Invoke(finished++, GameRegions.Length, name);
            log($"Testing {name} ...");
            await TcpConnectAsync(host, 443, 3000); // warm-up: resolves the name, not counted

            var times = new List<double>();
            int tries = 0, fails = 0;
            for (int i = 0; i < attempts; i++)
            {
                tries++;
                double? t = await TcpConnectAsync(host, 443, timeoutMs);
                if (t.HasValue) times.Add(t.Value);
                else if (++fails >= 2 && times.Count == 0) break; // dead endpoint: don't wait for every attempt
            }
            results.Add(new RegionResult(name, host, tries, times.Count, Median(times),
                times.Count > 0 ? times.Min() : 0));
        }
        progress?.Invoke(GameRegions.Length, GameRegions.Length, "");
        return results;
    }

    // ------------------------------------------------------------------ diagnostics

    /// <summary>Ping once a second until cancelled. <paramref name="onSample"/> gets the round-trip ms, or null for a lost packet.</summary>
    public static async Task LivePingAsync(string host, Action<long?> onSample, CancellationToken ct,
        int intervalMs = 1000, int timeoutMs = 1500)
    {
        host = host.Trim();
        if (!ValidHost(host)) throw new ArgumentException("Enter a valid hostname or IP address.");

        using var ping = new Ping();
        bool everReplied = false;
        while (!ct.IsCancellationRequested)
        {
            long? rtt = null;
            try
            {
                var r = await ping.SendPingAsync(host, timeoutMs);
                if (r.Status == IPStatus.Success) { rtt = r.RoundtripTime; everReplied = true; }
            }
            catch (PingException ex) when (!everReplied)   // a bad host name still fails right away
            {
                throw new InvalidOperationException($"Could not ping '{host}': {ex.InnerException?.Message ?? ex.Message}");
            }
            catch (PingException) { }   // after the first reply, a failed name lookup or dropped network is a lost packet, not the end of the test
            if (ct.IsCancellationRequested) break;
            onSample(rtt);
            try { await Task.Delay(intervalMs, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>ICMP test using .NET (no external process). Must be called from the UI thread; <paramref name="log"/> runs there too.</summary>
    public static async Task PingAsync(string host, Action<string> log, int count = 20, int timeoutMs = 1500, int intervalMs = 500)
    {
        host = host.Trim();
        if (!ValidHost(host)) throw new ArgumentException("Enter a valid hostname or IP address.");

        using var ping = new Ping();
        int sent = 0, received = 0;
        var rtts = new List<long>();
        log($"Pinging {host} - {count} packets, {timeoutMs} ms timeout");

        for (int i = 0; i < count; i++)
        {
            sent++;
            try
            {
                var r = await ping.SendPingAsync(host, timeoutMs);
                if (r.Status == IPStatus.Success)
                {
                    received++;
                    rtts.Add(r.RoundtripTime);
                    log($"Reply from {r.Address}: time={r.RoundtripTime} ms");
                }
                else log($"No reply: {r.Status}");
            }
            catch (PingException ex)
            {
                throw new InvalidOperationException($"Could not ping '{host}': {ex.InnerException?.Message ?? ex.Message}");
            }
            if (i < count - 1) await Task.Delay(intervalMs);
        }

        double loss = (sent - received) * 100.0 / sent;
        log("");
        log($"Sent {sent}, received {received}, lost {sent - received} ({loss:0.#}% loss)");
        if (rtts.Count > 0)
        {
            double jitter = rtts.Count > 1
                ? Enumerable.Range(1, rtts.Count - 1).Average(i => Math.Abs(rtts[i] - rtts[i - 1]))
                : 0;
            log($"Min {rtts.Min()} ms / Avg {rtts.Average():0.#} ms / Max {rtts.Max()} ms / Jitter {jitter:0.#} ms");
        }
    }
}

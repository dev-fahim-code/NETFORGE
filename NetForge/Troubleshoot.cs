using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NETFORGE;

public record PathMtuResult(string Host, string Address, int? PathMtu, int? AdapterMtu);

public record TraceResult(string Host, string Address, List<TraceHop> Hops, bool Reached);

/// <summary>
/// The measuring side of the 1.3.0 troubleshooting tools. Everything here only reads: it needs no administrator rights,
/// changes no settings and talks only to the host you pick (or to 1.1.1.1 / 8.8.8.8 / example.com for the wizard).
/// The decisions about what the numbers mean live in NetAnalysis (pure, unit tested).
/// </summary>
public static class Troubleshoot
{
    public const string InternetProbeA = "1.1.1.1";
    public const string InternetProbeB = "8.8.8.8";
    public const string NameProbe = "example.com";

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        int m = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[m] : (sorted[m - 1] + sorted[m]) / 2.0;
    }

    private static async Task<IPAddress> ResolveV4Async(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == AddressFamily.InterNetwork
                ? ip
                : throw new InvalidOperationException("This test supports IPv4 addresses and names. Enter a name or an IPv4 address.");
        var addrs = await Dns.GetHostAddressesAsync(host, ct);
        return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"'{host}' has no IPv4 address to test.");
    }

    // ------------------------------------------------------------------ diagnose wizard

    /// <summary>
    /// Walks the chain adapter -> router -> internet -> DNS -> websites and reports each link. Returns the raw steps;
    /// run them through NetAnalysis.Normalize / Evaluate for the conclusion. <paramref name="progress"/> gets one line per check.
    /// </summary>
    public static async Task<List<DiagStep>> DiagnoseAsync(Action<string> progress)
    {
        var steps = new List<DiagStep>();

        progress("Checking your network adapter...");
        var adapters = await Task.Run(NetOps.GetAdapters);
        var primary = NetOps.PickPrimary(adapters);
        if (primary == null || primary.Status != "Up")
        {
            steps.Add(new("adapter", "Network adapter", StepState.Fail, "No connected network adapter was found."));
            foreach (var (key, title) in new[] { ("gateway", "Router"), ("internet", "Internet"), ("dns", "DNS"), ("web", "Websites") })
                steps.Add(new(key, title, StepState.Skipped, "Not tested: there is no connection."));
            return steps;
        }
        steps.Add(new("adapter", "Network adapter", StepState.Ok, $"{primary.Name} is connected ({primary.Speed})."));

        progress("Checking your router...");
        if (primary.Gateway == null)
            steps.Add(new("gateway", "Router", StepState.Fail, "This adapter has no default gateway, so it has no route to a router."));
        else
        {
            long? g = await NetOps.QuickPingAsync(primary.Gateway);
            steps.Add(g is long gm
                ? new("gateway", "Router", StepState.Ok, $"{primary.Gateway} answered in {gm} ms.")
                : new("gateway", "Router", StepState.Fail, $"{primary.Gateway} did not answer."));
        }

        progress("Checking the internet (by IP address)...");
        string via = InternetProbeA;
        long? net = await NetOps.QuickPingAsync(via);
        if (net == null) { via = InternetProbeB; net = await NetOps.QuickPingAsync(via); }
        steps.Add(net is long nm
            ? new("internet", "Internet", StepState.Ok, $"{via} answered in {nm} ms.")
            : new("internet", "Internet", StepState.Fail, "Neither 1.1.1.1 nor 8.8.8.8 answered."));

        progress("Checking DNS...");
        var details = await Task.Run(() => NetOps.DescribeActive(adapters, primary));
        string? server = details.FirstOrDefault(d => d.IsPrimary)?.FirstDns;
        double? serverMs = null;
        if (server != null)
        {
            try { serverMs = await NetOps.DnsLatencyAsync(server); }
            catch (Exception ex) { AppLog.Error("Diagnose DNS latency: " + ex.Message); }
        }
        var (sysOk, sysMs) = await SystemLookupAsync(NameProbe);
        DiagStep dns;
        if (sysOk && server == null)
            dns = new("dns", "DNS", StepState.Ok, $"Windows resolved {NameProbe} in {sysMs:0} ms.");
        else if (sysOk && serverMs is double sm)
            dns = sm > 150
                ? new("dns", "DNS", StepState.Warn, $"{server} is slow: {sm:0} ms per lookup. Find fastest DNS can pick a quicker one.")
                : new("dns", "DNS", StepState.Ok, $"{server} answers in {sm:0} ms; Windows resolved {NameProbe} in {sysMs:0} ms.");
        else if (sysOk)
            dns = new("dns", "DNS", StepState.Warn, $"Windows resolved {NameProbe}, but {server} did not answer a direct query (normal with encrypted DNS).");
        else if (serverMs is double)
            dns = new("dns", "DNS", StepState.Fail, $"{server} answers direct queries, but Windows could not look up {NameProbe}. A VPN, hosts file or DNS setting may be in the way.");
        else
            dns = new("dns", "DNS", StepState.Fail, server == null
                ? "No DNS server is set on this adapter, and Windows could not look up a name."
                : $"{server} did not answer, and Windows could not look up {NameProbe}.");
        steps.Add(dns);

        progress("Checking websites (HTTPS)...");
        string target = dns.State == StepState.Fail ? InternetProbeA : NameProbe;   // no name lookup when DNS is already known to be broken
        double? tcp = await TcpConnectAsync(target, 443, 4000);
        steps.Add(tcp is double t
            ? new("web", "Websites", StepState.Ok, $"Opened a secure connection to {target} in {t:0} ms.")
            : new("web", "Websites", StepState.Fail, $"Could not open a connection to {target} on port 443."));

        return steps;
    }

    private static async Task<(bool Ok, double Ms)> SystemLookupAsync(string host, int timeoutMs = 4000)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var addrs = await Dns.GetHostAddressesAsync(host, cts.Token);
            return (addrs.Length > 0, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return (false, 0); }
    }

    private static async Task<double?> TcpConnectAsync(string host, int port, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var client = new TcpClient();
        var sw = Stopwatch.StartNew();
        try
        {
            // IPv4 first: connecting by name may try IPv6 first, and a broken IPv6 route would eat the whole timeout
            // and make the wizard wrongly report "websites blocked".
            IPAddress? v4 = IPAddress.TryParse(host, out var literal)
                ? literal
                : (await Dns.GetHostAddressesAsync(host, cts.Token)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (v4 != null) await client.ConnectAsync(v4, port, cts.Token);
            else await client.ConnectAsync(host, port, cts.Token);   // IPv6-only network: fall back to the name
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (OperationCanceledException) { return null; }
        catch (SocketException) { return null; }
    }

    // ------------------------------------------------------------------ traceroute

    /// <summary>
    /// IPv4 traceroute with ICMP echo and rising TTL, 3 probes per hop. <paramref name="onHop"/> runs after each hop
    /// (on the caller's thread). Stops at the target, after 30 hops, after 6 silent hops in a row, or when cancelled.
    /// </summary>
    public static async Task<TraceResult> TracerouteAsync(string host, Action<TraceHop> onHop, CancellationToken ct,
        int maxHops = 30, int probes = 3, int timeoutMs = 1500)
    {
        host = host.Trim();
        if (!NetOps.ValidHost(host)) throw new ArgumentException("Enter a valid hostname or IP address.");
        var target = await ResolveV4Async(host, ct);

        var hops = new List<TraceHop>();
        using var ping = new Ping();
        var buffer = new byte[32];
        int silentRun = 0;
        bool reached = false;
        for (int ttl = 1; ttl <= maxHops && !reached; ttl++)
        {
            var times = new List<double>();
            string? addr = null;
            for (int p = 0; p < probes; p++)
            {
                ct.ThrowIfCancellationRequested();
                PingReply reply;
                try { reply = await ping.SendPingAsync(target, timeoutMs, buffer, new PingOptions(ttl, false)); }
                catch (PingException) { continue; }
                if (reply.Status is IPStatus.Success or IPStatus.TtlExpired)
                {
                    addr ??= reply.Address?.ToString();
                    times.Add(reply.RoundtripTime);
                    if (reply.Status == IPStatus.Success) reached = true;
                }
            }
            var hop = new TraceHop(ttl, addr, times.Count > 0 ? Median(times) : null, probes, times.Count);
            hops.Add(hop);
            onHop(hop);
            silentRun = times.Count == 0 ? silentRun + 1 : 0;
            if (silentRun >= 6) break;
        }
        return new TraceResult(host, target.ToString(), hops, reached);
    }

    // ------------------------------------------------------------------ path MTU

    /// <summary>The adapter's current IPv4 MTU, or null when it cannot be read.</summary>
    public static int? CurrentMtu(string adapter)
    {
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                if (n.Name == adapter) return n.GetIPProperties().GetIPv4Properties().Mtu;
        }
        catch { }
        return null;
    }

    /// <summary>Finds the largest packet that reaches <paramref name="host"/> without being split (don't-fragment pings). Read-only.</summary>
    public static async Task<PathMtuResult> FindPathMtuAsync(string host, string? adapter, CancellationToken ct = default)
    {
        host = host.Trim();
        if (!NetOps.ValidHost(host)) throw new ArgumentException("Enter a valid hostname or IP address.");
        var target = await ResolveV4Async(host, ct);
        using var ping = new Ping();
        int? mtu = await NetAnalysis.FindPathMtuAsync(size => ProbeAsync(ping, target, size, ct));
        return new PathMtuResult(host, target.ToString(), mtu, adapter != null ? CurrentMtu(adapter) : null);
    }

    private static async Task<bool> ProbeAsync(Ping ping, IPAddress target, int payload, CancellationToken ct)
    {
        var buffer = new byte[payload];
        var options = new PingOptions(128, true);   // true = do not fragment
        for (int attempt = 0; attempt < 2; attempt++)   // one retry: a single lost echo must not look like "too big"
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await ping.SendPingAsync(target, 1500, buffer, options);
                if (r.Status == IPStatus.Success) return true;
                if (r.Status == IPStatus.PacketTooBig) return false;
            }
            catch (PingException) { return false; }
        }
        return false;
    }

    // ------------------------------------------------------------------ bandwidth

    /// <summary>Total bytes received and sent by an adapter since Windows started counting, or null if unreadable.</summary>
    public static (long Rx, long Tx)? ReadBytes(string adapter)
    {
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.Name != adapter) continue;
                var s = n.GetIPv4Statistics();
                return (s.BytesReceived, s.BytesSent);
            }
        }
        catch { }
        return null;
    }
}

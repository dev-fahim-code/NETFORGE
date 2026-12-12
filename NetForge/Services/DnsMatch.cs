using System.Net;

namespace NETFORGE;

/// <summary>The addresses of one built-in DNS provider (kept free of WPF types so it can be unit tested).</summary>
public sealed record DnsPresetAddresses(string Key, IReadOnlyList<string> V4, IReadOnlyList<string> V6);

/// <summary>Works out which built-in provider (if any) matches the DNS servers an adapter is using right now.</summary>
public static class DnsMatch
{
    /// <summary>
    /// Returns the key of the provider whose addresses contain every DNS server the adapter uses, or null.
    /// IPv4 decides when the adapter has IPv4 DNS servers (routers often hand out their own IPv6 DNS even when the
    /// IPv4 side is a public provider); with no IPv4 servers the IPv6 ones decide.
    /// </summary>
    public static string? FindProvider(IEnumerable<string> activeV4, IEnumerable<string> activeV6,
        IEnumerable<DnsPresetAddresses> presets)
    {
        var a4 = Canon(activeV4);
        var a6 = Canon(activeV6);
        if (a4.Count == 0 && a6.Count == 0) return null;

        foreach (var preset in presets)
        {
            if (a4.Count > 0)
            {
                if (a4.IsSubsetOf(Canon(preset.V4))) return preset.Key;
            }
            else if (a6.IsSubsetOf(Canon(preset.V6))) return preset.Key;
        }
        return null;
    }

    /// <summary>Canonical text of each address (IPv6 compressed, zone id removed), so "2606:4700:4700:0:0:0:0:1111" equals "2606:4700:4700::1111".</summary>
    private static HashSet<string> Canon(IEnumerable<string> addresses)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in addresses)
        {
            string text = (raw ?? "").Trim();
            int zone = text.IndexOf('%');
            if (zone >= 0) text = text[..zone];
            if (text.Length == 0) continue;
            set.Add(IPAddress.TryParse(text, out var ip) ? ip.ToString() : text);
        }
        return set;
    }
}

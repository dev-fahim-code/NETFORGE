using System.Globalization;
using System.Net;
using System.Text;

namespace NETFORGE;

public enum StepState { Ok, Warn, Fail, Skipped }

/// <summary>One check in the "Diagnose my connection" wizard. Key is one of: adapter, gateway, internet, dns, web.</summary>
public record DiagStep(string Key, string Title, StepState State, string Detail);

/// <summary>What the wizard concluded. <see cref="BrokenKey"/> is the first step that is really broken, or null.</summary>
public record DiagVerdict(string Headline, string Advice, string? BrokenKey);

/// <summary>One line of a traceroute. Address and MedianMs are null when no router answered at that distance.</summary>
public record TraceHop(int Ttl, string? Address, double? MedianMs, int Sent, int Replies);

/// <summary>A titled block of plain lines in the health report.</summary>
public record ReportSection(string Title, IReadOnlyList<string> Lines);

/// <summary>
/// The decisions behind the 1.3.0 troubleshooting tools, as pure functions with no I/O, so they can be unit tested
/// on any machine (compiled straight into NetForge.Tests, like BackupValidator).
/// </summary>
public static class NetAnalysis
{
    // ------------------------------------------------------------------ diagnose wizard

    public static DiagStep? Find(IReadOnlyList<DiagStep> steps, string key) => steps.FirstOrDefault(s => s.Key == key);

    private static StepState StateOf(IReadOnlyList<DiagStep> steps, string key) => Find(steps, key)?.State ?? StepState.Skipped;

    /// <summary>
    /// Many routers ignore ping, and many networks block it. A failed ping is only a real failure when nothing
    /// else gets through, so it is downgraded to a note when the internet clearly works.
    /// </summary>
    public static List<DiagStep> Normalize(IReadOnlyList<DiagStep> steps)
    {
        bool internetWorks = StateOf(steps, "internet") != StepState.Fail && StateOf(steps, "internet") != StepState.Skipped;
        bool webWorks = StateOf(steps, "web") is StepState.Ok or StepState.Warn;
        var result = new List<DiagStep>(steps.Count);
        foreach (var s in steps)
        {
            if (s.Key == "gateway" && s.State == StepState.Fail && (internetWorks || webWorks))
                result.Add(s with { State = StepState.Warn, Detail = "The router does not answer ping, but your internet works (many routers ignore ping)." });
            else if (s.Key == "internet" && s.State == StepState.Fail && webWorks)
                result.Add(s with { State = StepState.Warn, Detail = "Ping is blocked on this network, but web connections work." });
            else
                result.Add(s);
        }
        return result;
    }

    /// <summary>Turns the (normalized) steps into one plain-language conclusion: where the chain breaks first.</summary>
    public static DiagVerdict Evaluate(IReadOnlyList<DiagStep> steps)
    {
        if (StateOf(steps, "adapter") == StepState.Fail)
            return new("No network connection",
                "Windows has no connected adapter. Check the cable, turn Wi-Fi on and connect to a network, then run the check again.", "adapter");
        if (StateOf(steps, "gateway") == StepState.Fail)
            return new("Your router is not answering",
                "This PC is connected but cannot reach its router. Restart the router, check the cable or Wi-Fi signal, then try again. If it keeps happening, use Renew connection on the Overview page.", "gateway");
        if (StateOf(steps, "internet") == StepState.Fail)
            return new("Your router works, but there is no internet behind it",
                "The problem is between your router and the internet: restart the modem and router, check the line lights, and contact your internet provider if it stays down.", "internet");
        if (StateOf(steps, "dns") == StepState.Fail)
            return new("The internet works, but names do not resolve (DNS)",
                "Connections by IP address work, but website names cannot be looked up. Use DNS Manager > Find fastest DNS and apply a working provider, or Restore automatic DNS.", "dns");
        if (StateOf(steps, "web") == StepState.Fail)
            return new("Names resolve, but websites do not connect",
                "Something is blocking web connections: a VPN, proxy, firewall or security program. Turn those off one at a time and test again.", "web");
        if (steps.Any(s => s.State == StepState.Warn))
            return new("Your connection works, with notes",
                "Every step that matters passed. The notes above explain what looked unusual; none of them stops you from getting online.", null);
        return new("No problem found", "Every step of the chain passed: adapter, router, internet, DNS and web.", null);
    }

    // ------------------------------------------------------------------ path MTU

    public const int IpIcmpOverhead = 28;   // 20-byte IPv4 header + 8-byte ICMP header

    /// <summary>
    /// Binary-searches the largest packet (in MTU terms) that gets through. <paramref name="probe"/> receives an ICMP
    /// payload size and says whether a don't-fragment ping of that size was answered. Returns null when even the
    /// smallest size fails (the target does not answer ping, so nothing can be measured). Returns
    /// <paramref name="maxMtu"/> when the largest size passes. Costs about 10 probes instead of one per size.
    /// </summary>
    public static async Task<int?> FindPathMtuAsync(Func<int, Task<bool>> probe, int minMtu = 576, int maxMtu = 1500)
    {
        int lo = minMtu - IpIcmpOverhead, hi = maxMtu - IpIcmpOverhead;
        if (!await probe(lo)) return null;
        if (await probe(hi)) return maxMtu;
        while (hi - lo > 1)   // invariant: probe(lo) passes, probe(hi) fails
        {
            int mid = lo + (hi - lo) / 2;
            if (await probe(mid)) lo = mid; else hi = mid;
        }
        return lo + IpIcmpOverhead;
    }

    /// <summary>What to tell the person about a measured path MTU. <paramref name="currentMtu"/> is the adapter's setting, if known.</summary>
    public static string MtuAdvice(int pathMtu, int? currentMtu)
    {
        if (pathMtu >= 1500)
            return currentMtu is int c && c != 1500
                ? $"The path carries full 1500-byte packets, but this adapter is set to {c}. Unless you changed it on purpose, no change is needed."
                : "The path carries full 1500-byte packets. Leave the MTU alone.";
        if (currentMtu is int cur && cur <= pathMtu)
            return $"The path limit is {pathMtu}, and the adapter MTU ({cur}) already fits under it. No change is needed.";
        return $"The path limit is {pathMtu}. An adapter MTU above that can make some sites stall or load only partly (common with PPPoE and VPNs). " +
               $"If you see that, an MTU of {pathMtu} is safe. If everything works, leave it alone.";
    }

    /// <summary>Warning shown before applying an MTU larger than the measured path limit, or null when it is fine.</summary>
    public static string? MtuWarning(int requested, int? measuredPathMtu) =>
        measuredPathMtu is int path && requested > path
            ? $"Your last path test found a limit of {path}, and {requested} is larger. Packets above {path} would be dropped, which can break some sites.\n\n"
            : null;

    // ------------------------------------------------------------------ traceroute

    /// <summary>
    /// Finds a hop where latency jumps by at least <paramref name="minJumpMs"/> over the previous answering hop AND the
    /// slowness continues to the end of the path. A single slow router in the middle is usually just a router that
    /// deprioritises replies, so it is not reported. Returns the hop number and the size of the jump, or null.
    /// </summary>
    public static (int Ttl, double JumpMs)? BiggestJump(IReadOnlyList<TraceHop> hops, double minJumpMs = 40)
    {
        var answered = hops.Where(h => h.MedianMs.HasValue).ToList();
        if (answered.Count < 2) return null;
        double last = answered[^1].MedianMs!.Value;
        (int Ttl, double JumpMs)? best = null;
        for (int i = 1; i < answered.Count; i++)
        {
            double jump = answered[i].MedianMs!.Value - answered[i - 1].MedianMs!.Value;
            bool persists = last >= answered[i].MedianMs!.Value * 0.8;
            if (jump >= minJumpMs && persists && (best == null || jump > best.Value.JumpMs))
                best = (answered[i].Ttl, jump);
        }
        return best;
    }

    // ------------------------------------------------------------------ bandwidth

    /// <summary>Bits per second between two counter readings. A counter that went backwards (adapter reset) counts as 0.</summary>
    public static double BitsPerSecond(long previousBytes, long currentBytes, double seconds)
    {
        if (seconds <= 0 || currentBytes < previousBytes) return 0;
        return (currentBytes - previousBytes) * 8.0 / seconds;
    }

    public static string FormatBits(double bps)
    {
        var ci = CultureInfo.InvariantCulture;
        if (bps >= 1e9) return (bps / 1e9).ToString("0.##", ci) + " Gbps";
        if (bps >= 1e6) return (bps / 1e6).ToString("0.##", ci) + " Mbps";
        if (bps >= 1e3) return (bps / 1e3).ToString("0.#", ci) + " Kbps";
        return bps.ToString("0", ci) + " bps";
    }

    public static string FormatBytes(double bytes)
    {
        var ci = CultureInfo.InvariantCulture;
        if (bytes >= 1024.0 * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", ci) + " GB";
        if (bytes >= 1024.0 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.##", ci) + " MB";
        if (bytes >= 1024.0) return (bytes / 1024.0).ToString("0.#", ci) + " KB";
        return bytes.ToString("0", ci) + " B";
    }

    // ------------------------------------------------------------------ health report

    /// <summary>
    /// One self-contained HTML file (no scripts, no external resources) with the verdict, the wizard steps and any
    /// other sections. Every piece of text is HTML-encoded. Follows the reader's light or dark preference.
    /// </summary>
    public static string BuildHealthReportHtml(string version, string machine, DateTime created,
        DiagVerdict verdict, IReadOnlyList<DiagStep> steps, IReadOnlyList<ReportSection> sections)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        string cls = verdict.BrokenKey != null ? "bad" : steps.Any(s => s.State == StepState.Warn) ? "warn" : "ok";

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
          .Append("<title>NETFORGE network health report</title>\n<style>\n")
          .Append(":root{--bg:#F1F3F9;--panel:#FFFFFF;--text:#151A2B;--muted:#5E6880;--border:#E2E6F0;--ok:#14A06A;--warn:#C98400;--bad:#D6404B;--okbg:#DDF5EA;--warnbg:#FFF1D6;--badbg:#FBE3E5}\n")
          .Append("@media (prefers-color-scheme:dark){:root{--bg:#0B0E14;--panel:#151A26;--text:#EDF0F7;--muted:#98A2B8;--border:#252C3F;--ok:#3DD68C;--warn:#F5B94A;--bad:#F0616D;--okbg:#153227;--warnbg:#3A2D12;--badbg:#3A1A20}}\n")
          .Append("body{margin:0;padding:32px;background:var(--bg);color:var(--text);font-family:'Segoe UI',Arial,sans-serif}\n")
          .Append(".wrap{max-width:900px;margin:0 auto}h1{font-size:22px;margin:0 0 4px}h2{font-size:15px;margin:0 0 10px}\n")
          .Append(".meta{color:var(--muted);font-size:12px;margin-bottom:18px}\n")
          .Append(".card{background:var(--panel);border:1px solid var(--border);border-radius:12px;padding:16px 18px;margin-bottom:14px}\n")
          .Append(".verdict{border-left:5px solid var(--ok);background:var(--okbg)}.verdict.warn{border-left-color:var(--warn);background:var(--warnbg)}.verdict.bad{border-left-color:var(--bad);background:var(--badbg)}\n")
          .Append(".verdict h2{font-size:18px;margin-bottom:6px}\n")
          .Append(".step{display:flex;gap:10px;padding:6px 0;border-top:1px solid var(--border)}.step:first-of-type{border-top:0}\n")
          .Append(".tag{flex:0 0 64px;font-weight:600;font-size:12px}.tag.ok{color:var(--ok)}.tag.warn{color:var(--warn)}.tag.bad{color:var(--bad)}.tag.skip{color:var(--muted)}\n")
          .Append(".detail{color:var(--muted);font-size:13px}\n")
          .Append("pre{font-family:'Cascadia Mono',Consolas,monospace;font-size:12.5px;line-height:1.5;margin:0;white-space:pre-wrap;word-break:break-word}\n")
          .Append("</style></head><body><div class=\"wrap\">\n")
          .Append("<h1>Network health report</h1>\n<div class=\"meta\">NETFORGE ").Append(E(version)).Append(" &middot; ")
          .Append(E(machine)).Append(" &middot; ").Append(E(created.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))).Append("</div>\n");

        sb.Append("<div class=\"card verdict ").Append(cls).Append("\"><h2>").Append(E(verdict.Headline)).Append("</h2><div>")
          .Append(E(verdict.Advice)).Append("</div></div>\n");

        sb.Append("<div class=\"card\"><h2>Connection check</h2>\n");
        foreach (var s in steps)
        {
            (string css, string label) = s.State switch
            {
                StepState.Ok => ("ok", "OK"),
                StepState.Warn => ("warn", "NOTE"),
                StepState.Fail => ("bad", "FAILED"),
                _ => ("skip", "SKIPPED")
            };
            sb.Append("<div class=\"step\"><span class=\"tag ").Append(css).Append("\">").Append(label).Append("</span><span><b>")
              .Append(E(s.Title)).Append("</b><div class=\"detail\">").Append(E(s.Detail)).Append("</div></span></div>\n");
        }
        sb.Append("</div>\n");

        foreach (var sec in sections)
        {
            if (sec.Lines.Count == 0) continue;
            sb.Append("<div class=\"card\"><h2>").Append(E(sec.Title)).Append("</h2><pre>")
              .Append(E(string.Join("\n", sec.Lines))).Append("</pre></div>\n");
        }
        sb.Append("<div class=\"meta\">Created locally by NETFORGE. Nothing was sent anywhere.</div>\n</div></body></html>");
        return sb.ToString();
    }
}

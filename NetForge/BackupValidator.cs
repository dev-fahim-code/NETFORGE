using System.Text;
using System.Text.RegularExpressions;

namespace NETFORGE;

/// <summary>Outcome of checking a backup file. <see cref="Line"/> is 1-based, or 0 when not tied to a line.</summary>
public readonly record struct BackupCheck(bool Ok, string Message, int Line)
{
    public static BackupCheck Pass() => new(true, "", 0);
    public static BackupCheck Fail(string message, int line = 0) => new(false, message, line);
}

/// <summary>
/// Strict checks for the two files NETFORGE restores with administrator rights.
///
/// The backup folder is writable by any program running as the user, so a backup can have been edited
/// since NETFORGE wrote it. "netsh exec" runs whatever commands a file contains (it can also load a DLL
/// into netsh), so a netsh dump is only accepted when every line is one of a small set of interface
/// configuration commands. Anything else rejects the whole file and nothing is restored.
///
/// What this does NOT do: it cannot tell a genuine "add dnsservers ..." line from one an attacker wrote.
/// It removes command execution; it does not prove the settings are the ones NETFORGE saved. For that the
/// backup folder itself must be writable only by administrators.
///
/// Pure functions with no I/O, so they can be unit tested on any machine.
/// </summary>
public static class BackupValidator
{
    public const int MaxFileBytes = 1_048_576;   // a real dump is a few KB; this is generous
    private const int MaxLines = 20_000;
    private const int MaxLineChars = 8_192;
    private const int MaxDepth = 4;
    private const int MaxCsvRows = 5_000;
    private const int MaxCsvField = 1_024;
    private const int MaxRegistryValue = 256;

    // Contexts "pushd" may enter. A dump that uses another context is rejected with a message that names it,
    // so a legitimate one can be added here after checking what it does.
    private static readonly HashSet<string> AllowedContexts = new(StringComparer.OrdinalIgnoreCase)
    {
        "interface", "interface ipv4", "interface ipv6", "interface httpstunnel", "interface isatap",
        "interface teredo", "interface 6to4", "interface portproxy", "interface tcp", "interface udp",
    };

    // What "set" / "add" may act on. Deliberately excludes root-level netsh commands such as
    // "add helper" (loads a DLL), "set file" (writes a log file), "set machine", "set mode" and "exec".
    private static readonly HashSet<string> AllowedNouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "route", "interface", "global", "subinterface", "dnsservers", "winsservers", "neighbors",
        "prefixpolicy", "privacy", "teredo", "state", "router", "relay", "routing",
        "v4tov4", "v4tov6", "v6tov4", "v6tov6", "excludedportrange", "dynamicport", "dynamicportrange",
        "supplemental", "heuristics", "security",
    };

    // No RegexOptions.IgnoreCase on purpose: .NET case folding lets some non-ASCII characters
    // (for example the Kelvin sign) match ASCII letters. Every class below is an explicit ASCII range.
    private const string Value = @"(?:""[^""\x00-\x1F\x7F]*""|[A-Za-z0-9_.:/*%+@,~-]*)";
    private const string Arg = @"(?:[A-Za-z][A-Za-z0-9_]*=" + Value + @"|[A-Za-z0-9_.:/*-]+)";

    private static readonly Regex CommandRx = new(
        @"^(?<verb>[Ss][Ee][Tt]|[Aa][Dd][Dd])[ \t]+(?<noun>[A-Za-z0-9]+)(?:[ \t]+" + Arg + @")*[ \t]*\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // ------------------------------------------------------------------ netsh dump

    /// <summary>
    /// Check the text of a "netsh interface dump" backup. <paramref name="ansi"/> is the encoding the file was
    /// written with (Windows PowerShell "-Encoding Default" = the system ANSI code page). Characters outside
    /// ASCII are only accepted inside quoted values (adapter names) and comments.
    /// </summary>
    public static BackupCheck ValidateNetshDump(byte[] data, Encoding ansi)
    {
        if (data.Length == 0) return BackupCheck.Fail("The file is empty.");
        if (data.Length > MaxFileBytes) return BackupCheck.Fail("The file is larger than a backup should be.");

        // Byte-level rules first, so validator and netsh cannot disagree about where a line ends.
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == 0) return BackupCheck.Fail("The file is binary or UTF-16, not a netsh text dump.");
            if (b == '\r')
            {
                if (i + 1 >= data.Length || data[i + 1] != '\n')
                    return BackupCheck.Fail("The file contains a stray carriage return.", LineAt(data, i));
            }
            else if ((b < 0x20 && b != '\t' && b != '\n') || b == 0x7F)
                return BackupCheck.Fail("The file contains a control character.", LineAt(data, i));
        }

        string text = ansi.GetString(data);
        string[] lines = text.Split('\n');
        if (lines.Length > MaxLines) return BackupCheck.Fail("The file has too many lines.");

        int depth = 0;
        for (int n = 0; n < lines.Length; n++)
        {
            int lineNo = n + 1;
            string raw = lines[n].TrimEnd('\r');
            if (raw.Length > MaxLineChars) return BackupCheck.Fail("A line is too long.", lineNo);

            string t = raw.Trim(' ', '\t');
            if (t.Length == 0) continue;

            if (t[0] == '#')
            {
                // A trailing caret is a line continuation in netsh scripts; no genuine comment ends with one.
                if (t[^1] == '^') return BackupCheck.Fail("A comment line ends with '^'.", lineNo);
                continue;
            }

            if (t.Equals("popd", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 0) return BackupCheck.Fail("'popd' without a matching 'pushd'.", lineNo);
                depth--;
                continue;
            }

            if (t.StartsWith("pushd", StringComparison.OrdinalIgnoreCase) && (t.Length == 5 || t[5] is ' ' or '\t'))
            {
                string ctx = Regex.Replace(t[5..].Trim(' ', '\t'), "[ \t]+", " ");
                if (!AllowedContexts.Contains(ctx))
                    return BackupCheck.Fail($"Unsupported context '{Shorten(ctx)}'.", lineNo);
                if (++depth > MaxDepth) return BackupCheck.Fail("Contexts are nested too deeply.", lineNo);
                continue;
            }

            if (depth == 0) return BackupCheck.Fail("A command appears outside any 'pushd interface' section.", lineNo);

            if (t.Equals("reset", StringComparison.OrdinalIgnoreCase)) continue;

            Match m;
            try { m = CommandRx.Match(t); }
            catch (RegexMatchTimeoutException) { return BackupCheck.Fail("A line could not be checked.", lineNo); }

            if (!m.Success) return BackupCheck.Fail($"Unsupported line: '{Shorten(t)}'.", lineNo);
            if (!AllowedNouns.Contains(m.Groups["noun"].Value))
                return BackupCheck.Fail($"Unsupported command: '{Shorten(t)}'.", lineNo);
        }

        if (depth != 0) return BackupCheck.Fail("A 'pushd' section is never closed with 'popd'.");
        return BackupCheck.Pass();
    }

    // ------------------------------------------------------------------ adapter properties CSV

    /// <summary>Exactly what Export-Csv writes for the backup (header line).</summary>
    public const string CsvHeader = "\"Name\",\"DisplayName\",\"DisplayValue\",\"RegistryKeyword\",\"RegistryValue\",\"ValidValues\"";

    // Written instead of a CSV when the machine had no adapter advanced properties.
    private const string NoPropertiesText = "No adapter advanced properties found.";

    private static readonly Regex KeywordRx = new(
        @"^[A-Za-z0-9_*.\-]{1,128}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Check the adapter-properties CSV. On success <paramref name="text"/> is the CSV text to hand to the elevated
    /// script (BOM removed), or null when the file is the "no properties" placeholder and there is nothing to restore.
    /// </summary>
    public static BackupCheck ValidateAdapterCsv(byte[] data, out string? text)
    {
        text = null;
        if (data.Length > MaxFileBytes) return BackupCheck.Fail("The adapter settings file is larger than expected.");

        string s;
        try { s = new UTF8Encoding(false, true).GetString(data); }
        catch (ArgumentException) { return BackupCheck.Fail("The adapter settings file is not valid text."); }
        if (s.Length > 0 && s[0] == '\uFEFF') s = s[1..];

        if (s.Trim() == NoPropertiesText) return BackupCheck.Pass();   // nothing to restore

        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\r')
            {
                if (i + 1 >= s.Length || s[i + 1] != '\n') return BackupCheck.Fail("The adapter settings file contains a stray carriage return.");
            }
            else if ((c < ' ' && c != '\t' && c != '\n') || c == '\u007F')
                return BackupCheck.Fail("The adapter settings file contains a control character.");
        }

        string[] lines = s.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        int last = lines.Length;
        while (last > 0 && lines[last - 1].Length == 0) last--;      // trailing blank lines
        if (last == 0) return BackupCheck.Fail("The adapter settings file is empty.");
        if (last - 1 > MaxCsvRows) return BackupCheck.Fail("The adapter settings file has too many rows.");
        if (lines[0] != CsvHeader) return BackupCheck.Fail("The adapter settings file does not have the expected columns.", 1);

        for (int n = 1; n < last; n++)
        {
            int lineNo = n + 1;
            if (!TryParseCsvLine(lines[n], out var f) || f.Count != 6)
                return BackupCheck.Fail("A row of the adapter settings file is malformed.", lineNo);
            if (f.Any(x => x.Length > MaxCsvField))
                return BackupCheck.Fail("A value in the adapter settings file is too long.", lineNo);
            if (f[0].Length == 0 || f[0].Length > 256)
                return BackupCheck.Fail("An adapter name in the adapter settings file is not valid.", lineNo);
            if (f[3].Length > 0 && !KeywordRx.IsMatch(f[3]))
                return BackupCheck.Fail("A setting name in the adapter settings file is not valid.", lineNo);
            // Driver values are short (numbers, MAC addresses, a few words); nothing legitimate needs more.
            if (f[4].Length > MaxRegistryValue)
                return BackupCheck.Fail("A setting value in the adapter settings file is too long.", lineNo);
        }

        text = s;
        return BackupCheck.Pass();
    }

    /// <summary>
    /// Parses one line of Export-Csv output: comma separated, values in double quotes ("" = a quote).
    /// A null value is written with nothing at all between the commas (,,), so an empty unquoted field is
    /// accepted too. Any other unquoted text is not.
    /// </summary>
    private static bool TryParseCsvLine(string line, out List<string> fields)
    {
        fields = new List<string>();
        int i = 0;
        while (true)
        {
            if (i < line.Length && line[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (i >= line.Length) return false;             // quote never closed
                    char c = line[i++];
                    if (c == '"')
                    {
                        if (i < line.Length && line[i] == '"') { sb.Append('"'); i++; continue; }
                        break;
                    }
                    sb.Append(c);
                }
                fields.Add(sb.ToString());
            }
            else
            {
                fields.Add("");                                     // null value: must be followed by ',' or end of line
            }
            if (i == line.Length) return true;
            if (line[i] != ',') return false;
            i++;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static int LineAt(byte[] data, int index)
    {
        int line = 1;
        for (int i = 0; i < index && i < data.Length; i++) if (data[i] == '\n') line++;
        return line;
    }

    private static string Shorten(string s) => s.Length <= 80 ? s : s[..80] + "...";
}

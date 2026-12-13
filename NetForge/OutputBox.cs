using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace NETFORGE;

/// <summary>
/// Read-only, colour-coded output panel that replaces the plain output TextBox on every page.
/// Keeps the same members MainWindow already uses (Text, Clear, AppendText, ScrollToEnd) and adds:
///   Finish(action) / Fail(action, cancelled)  -> green / red / amber result banner
///   Special lines:  @@HEAD|title      section heading
///                   @@ROW|rank|name|main|extra|score0-100|ok/warn/bad   ranking row with a bar
/// Colours are theme brushes (resource references), so dark/light switching repaints existing text.
/// </summary>
public class OutputBox : RichTextBox
{
    private enum Kind { Plain, Good, Bad, Warn, Info, Muted }

    private readonly StringBuilder _plain = new();

    /// <summary>True when an ERROR / FAIL / "no server answered" line was written since the last Clear.</summary>
    public bool HasFail { get; private set; }

    public OutputBox()
    {
        IsReadOnly = true;
        IsDocumentEnabled = false;
        BorderThickness = new Thickness(1);
        Padding = new Thickness(12, 10, 12, 10);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        FontFamily = AppFonts.Mono;   // embedded JetBrains Mono, else Cascadia Mono / Consolas
        FontSize = 12.5;
        SetResourceReference(BackgroundProperty, "Input");
        SetResourceReference(ForegroundProperty, "TextMain");
        SetResourceReference(BorderBrushProperty, "Border");
        SetResourceReference(CaretBrushProperty, "TextMain");
        SetResourceReference(SelectionBrushProperty, "Accent");
        Document.PagePadding = new Thickness(0);
    }

    // ------------------------------------------------------------------ mouse wheel

    /// <summary>
    /// A RichTextBox inside a scrolling page swallows the mouse wheel even when it has nothing left to scroll, so the page
    /// "sticks" while the pointer is over the output. When this box is already at its top or bottom (or is fully shown),
    /// the wheel is handed on to the page behind it.
    /// </summary>
    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        if (Template?.FindName("PART_ContentHost", this) is ScrollViewer inner && Parent is UIElement parent)
        {
            bool nothingToScroll = inner.ScrollableHeight <= 0;
            bool atTop = e.Delta > 0 && inner.VerticalOffset <= 0;
            bool atBottom = e.Delta < 0 && inner.VerticalOffset >= inner.ScrollableHeight - 0.5;
            if (nothingToScroll || atTop || atBottom)
            {
                e.Handled = true;
                parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = this
                });
                return;
            }
        }
        base.OnPreviewMouseWheel(e);
    }

    // ------------------------------------------------------------------ TextBox-like API

    /// <summary>Plain text of everything shown (no markers), used by Copy and Save.</summary>
    public string Text
    {
        get => _plain.ToString().TrimEnd();
        set { Reset(); AppendText(value ?? ""); }
    }

    public void Clear() => Reset();

    /// <summary>True for the lines that mean "this run failed" (they turn the result banner red).</summary>
    public static bool IsFailLine(string line) =>
        line.StartsWith("ERROR:", StringComparison.Ordinal) || line.StartsWith("FAIL:", StringComparison.Ordinal) ||
        line.StartsWith("No DNS server answered", StringComparison.Ordinal) ||
        line.StartsWith("No region answered", StringComparison.Ordinal);

    /// <summary>Copies the plain text of the output to the clipboard.</summary>
    public void CopyToClipboard()
    {
        try { if (Text.Length > 0) Clipboard.SetText(Text); }
        catch (Exception ex) { MessageBox.Show("Could not copy: " + ex.Message, "NETFORGE"); }
    }

    /// <summary>Save the output as a colour HTML report (default) or plain text.</summary>
    public void SaveWithDialog(string page)
    {
        if (Text.Length == 0) { MessageBox.Show("There is nothing to save yet.", "NETFORGE"); return; }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save output",
            Filter = "HTML report (*.html)|*.html|Text file (*.txt)|*.txt",
            FileName = $"netforge_{page}_{DateTime.Now:yyyyMMdd_HHmmss}",
            AddExtension = true
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            bool plainText = dialog.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(dialog.FileName, plainText ? Text : ToHtml("NETFORGE · " + page), Encoding.UTF8);
        }
        catch (Exception ex) { MessageBox.Show("Could not save: " + ex.Message, "NETFORGE"); }
    }

    public new void AppendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        text = text.Replace("\r", "");
        if (text.EndsWith('\n')) text = text[..^1];
        foreach (string line in text.Split('\n')) AddLine(line);
    }

    private void Reset()
    {
        Document.Blocks.Clear();
        _plain.Clear();
        HasFail = false;
    }

    // ------------------------------------------------------------------ result banner

    public void Finish(string action)
    {
        if (HasFail) Banner("Bad", "BadSoft", "✖", action + "  ·  finished with errors");
        else Banner("Good", "GoodSoft", "✔", action + "  ·  completed");
    }

    public void Fail(string action, bool cancelled)
    {
        if (cancelled) Banner("Warn", "WarnSoft", "!", action + "  ·  cancelled, nothing changed");
        else Banner("Bad", "BadSoft", "✖", action + "  ·  failed");
    }

    private void Banner(string key, string soft, string icon, string text)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0, 10, 0, 2),
            Padding = new Thickness(10, 5, 10, 5),
            BorderThickness = new Thickness(3, 0, 0, 0)
        };
        p.SetResourceReference(TextElement.BackgroundProperty, soft);
        p.SetResourceReference(Block.BorderBrushProperty, key);
        p.Inlines.Add(Col(icon + " " + text, key, true));
        Document.Blocks.Add(p);
        _plain.AppendLine().AppendLine(icon + " " + text);
        ScrollToEnd();
    }

    // ------------------------------------------------------------------ HTML export

    /// <summary>A standalone, colour HTML report of what is shown (uses the colours of the current theme).</summary>
    public string ToHtml(string title)
    {
        static string Hex(Brush? br) => br is SolidColorBrush s ? $"#{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}" : "#888888";
        string bg = Hex(Background), fg = Hex(Foreground), border = Hex(BorderBrush), muted = Hex(AppTheme.Brush("TextMuted"));

        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(WebUtility.HtmlEncode(title)).Append("</title>\n<style>\n")
          .Append("body{margin:0;padding:32px;background:").Append(bg).Append(";color:").Append(fg)
          .Append(";font-family:Inter,'Segoe UI',Arial,sans-serif}\n")
          .Append(".wrap{max-width:1000px;margin:0 auto}\nh1{font-size:20px;margin:0 0 4px}\n")
          .Append(".meta{color:").Append(muted).Append(";font-size:12px;margin-bottom:18px}\n")
          .Append(".out{font-family:'JetBrains Mono','Cascadia Mono',Consolas,monospace;font-size:13px;line-height:1.5;border:1px solid ")
          .Append(border).Append(";border-radius:10px;padding:16px 18px}\n")
          .Append(".out p{margin:2px 0;white-space:pre-wrap;word-break:break-word}\n</style></head><body><div class=\"wrap\">\n")
          .Append("<h1>").Append(WebUtility.HtmlEncode(title)).Append("</h1>\n<div class=\"meta\">Created ")
          .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)).Append(" on ").Append(WebUtility.HtmlEncode(Environment.MachineName))
          .Append("</div>\n<div class=\"out\">\n");

        foreach (var p in Document.Blocks.OfType<Paragraph>())
        {
            var st = new StringBuilder();
            if (p.Background is SolidColorBrush) st.Append("background:").Append(Hex(p.Background)).Append(";padding:4px 10px;border-radius:4px;");
            if (p.BorderThickness.Left > 0) st.Append("border-left:3px solid ").Append(Hex(p.BorderBrush)).Append(';');
            if (p.BorderThickness.Bottom > 0) st.Append("border-bottom:1px solid ").Append(Hex(p.BorderBrush)).Append(";padding-bottom:3px;margin-top:12px;");
            sb.Append("<p style=\"").Append(st).Append("\">");
            foreach (var run in p.Inlines.OfType<Run>())
            {
                string weight = run.FontWeight.ToOpenTypeWeight() >= 600 ? "font-weight:600;" : "";
                sb.Append("<span style=\"color:").Append(Hex(run.Foreground)).Append(';').Append(weight).Append("\">")
                  .Append(WebUtility.HtmlEncode(run.Text)).Append("</span>");
            }
            sb.Append("</p>\n");
        }
        sb.Append("</div></div></body></html>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ line rendering

    private void AddLine(string line)
    {
        Paragraph p;
        string plain;
        string[] f = line.Split('|');
        if (line.StartsWith("@@HEAD|")) p = Head(line[7..], out plain);
        else if (line.StartsWith("@@ROW|") && f.Length >= 7) p = Row(f, out plain);
        else p = Normal(line, out plain);

        Document.Blocks.Add(p);
        _plain.AppendLine(plain);

        if (IsFailLine(line)) HasFail = true;
    }

    private static Paragraph NewPara() => new() { Margin = new Thickness(0, 1, 0, 1) };

    private static Run Col(string text, string key, bool bold = false)
    {
        var r = new Run(text);
        r.SetResourceReference(TextElement.ForegroundProperty, key);
        if (bold) r.FontWeight = FontWeights.SemiBold;
        return r;
    }

    private static Paragraph Head(string text, out string plain)
    {
        plain = text;
        var p = new Paragraph
        {
            Margin = new Thickness(0, 10, 0, 4),
            Padding = new Thickness(0, 0, 0, 3),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        p.SetResourceReference(Block.BorderBrushProperty, "Border");
        p.Inlines.Add(Col(text, "Accent", true));
        return p;
    }

    /// <summary>Ranking row: rank, name, bar, main value, extra. The #1 row (if it did not fail) is highlighted.</summary>
    private static Paragraph Row(string[] f, out string plain)
    {
        // f: @@ROW, rank, name, main, extra, score, state
        bool top = f[1] == "1" && f[6] != "bad";
        string key = f[6] switch { "ok" => "Good", "warn" => "Warn", _ => "Bad" };
        int score = int.TryParse(f[5], out int sc) ? Math.Clamp(sc, 0, 100) : 0;
        int n = (score + 5) / 10;
        string rank = (top ? "★" : "") + f[1];
        string bar = new string('█', n) + new string('░', 10 - n);

        var p = new Paragraph { Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(6, 2, 6, 2) };
        if (top) p.SetResourceReference(TextElement.BackgroundProperty, "GoodSoft");
        p.Inlines.Add(Col(rank.PadRight(4), top ? "Good" : "TextFaint", top));
        p.Inlines.Add(new Run(f[2].PadRight(28)) { FontWeight = top ? FontWeights.SemiBold : FontWeights.Normal });
        p.Inlines.Add(Col(bar + "  ", key));
        p.Inlines.Add(Col(f[3].PadRight(11), key, true));
        p.Inlines.Add(Col(f[4], "TextMuted"));
        plain = $"{rank,-4}{f[2],-28}{f[3],-11}{f[4]}";
        return p;
    }

    private static Paragraph Normal(string line, out string plain)
    {
        plain = line;
        var p = NewPara();
        if (line.Length == 0)
        {
            p.Inlines.Add(new Run(" ") { FontSize = 6 });
            return p;
        }

        Kind kind = Classify(line, out string icon);
        if (kind == Kind.Plain)
        {
            p.Inlines.Add(new Run(line));
            return p;
        }

        string key = kind switch
        {
            Kind.Good => "Good",
            Kind.Bad => "Bad",
            Kind.Warn => "Warn",
            Kind.Info => "Accent",
            _ => "TextMuted"
        };
        if (icon.Length > 0)
        {
            p.Inlines.Add(Col(icon + " ", key, true));
            plain = icon + " " + line;
        }
        int c = line.IndexOf(':');
        if (kind != Kind.Muted && c is > 0 and <= 24)
        {
            p.Inlines.Add(Col(line[..(c + 1)], key, true));   // coloured label ("SET:", "Reply from x:", "Fastest:")
            p.Inlines.Add(new Run(line[(c + 1)..]));
        }
        else p.Inlines.Add(Col(line, key, kind == Kind.Bad));
        return p;
    }

    private static Kind Classify(string l, out string icon)
    {
        icon = "";
        bool S(params string[] starts) => starts.Any(s => l.StartsWith(s, StringComparison.OrdinalIgnoreCase));

        if (S("Summary:"))
        {
            bool bad = Regex.IsMatch(l, @"[1-9]\d* failed");
            icon = bad ? "✖" : "✔";
            return bad ? Kind.Bad : Kind.Good;
        }
        if (S("ERROR:", "FAIL:", "Cancelled", "No reply", "No DNS server answered", "No region answered", "Could not"))
        { icon = "✖"; return Kind.Bad; }
        if (S("OK:", "SET:", "RESTORED:", "Reply from", "DONE", "Fastest:", "Closest region:", "DNS reset",
              "IPv4 DNS set", "IPv6 DNS set", "DNS cache flushed", "Backup created", "Encrypted DNS (DoH) registered",
              "Encrypted DNS (DoH) enabled", "IPv4 MTU is now", "Your current DNS is already"))
        { icon = "✔"; return Kind.Good; }
        if (S("NOTE:", "SKIP:", "Skipping", "Fastest overall", "Ignored", "Select a", "Enter a", "The MTU field"))
        { icon = "!"; return Kind.Warn; }
        if (S("WOULD SET:", "Pinging", "Restoring", "Checking", "Resetting", "Flushing", "Releasing", "Renewing",
              "Measuring", "Working", "Reading"))
        { icon = "→"; return Kind.Info; }
        if (S("SAME:")) { icon = "•"; return Kind.Muted; }
        if (S("Testing ")) { icon = "·"; return Kind.Muted; }
        if (S("Note:", "Notes:", "Legend:", "(")) return Kind.Muted;
        return Kind.Plain;
    }
}

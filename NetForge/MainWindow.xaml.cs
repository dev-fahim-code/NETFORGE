using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace NETFORGE;

public partial class MainWindow : Window
{
    private List<AdapterInfo> _adapters = [];
    private bool _busy;
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ObservableCollection<string> _recent = new();
    private int _refreshGen;                       // bumps on every refresh so a slow, older one cannot overwrite newer results
    private DateTime _lastRefresh = DateTime.MinValue;
    private bool _skipSaveOnClose;
    private int _refreshesInFlight;                // the 10-second timer skips a tick while a refresh is still running
    private const string DefaultPingTarget = "1.1.1.1";
    private string _pingTarget = DefaultPingTarget;
    private readonly DispatcherTimer _autoTimer = new() { Interval = TimeSpan.FromSeconds(10) };

    // what the network map shows (filled by the refresh)
    private List<AdapterDetail> _lastDetails = [];
    private long? _lastPingMs;
    private double? _lastDnsMs;
    private string? _lastDnsServer;

    // live ping state
    private const int MaxGraphSamples = 90;
    private CancellationTokenSource? _liveCts;
    private readonly List<long?> _samples = new();
    private int _liveSent, _liveLost, _liveOk;
    private double _liveSum, _jitterSum;
    private long _liveMin, _liveMax;
    private long? _lastRtt;
    private int _jitterCount;

    // Colours come from the current theme (AppTheme.cs), so they are looked up each time they are used.
    private static Brush LineBrush => AppTheme.Brush("Accent");
    private static Brush LossBrush => AppTheme.Brush("Bad");
    private static Brush GridBrush => AppTheme.Brush("Border");
    private static Brush LabelBrush => AppTheme.Brush("TextFaint");

    public MainWindow()
    {
        InitializeComponent();
        FontFamily = AppFonts.Ui;                 // embedded font (falls back to Segoe UI)
        LogoImage.Source = LoadLogo();
        ApplyWindowSettings();

        AdminStatus.Text = NetOps.IsAdmin() ? "Administrator mode · no UAC prompts" : "Standard mode · UAC prompt on apply";
        AdminButton.Visibility = NetOps.IsAdmin() ? Visibility.Collapsed : Visibility.Visible;

        RecentList.ItemsSource = _recent;
        foreach (var box in new[] { OverviewOutput, DnsOutput, TuneOutput, TcpOutput, DiagOutput, BackupOutput })
            AddOutputTools(box);

        if (!NetOps.SupportsDoh())
        {
            DnsDoh.IsEnabled = false;
            DnsDoh.ToolTip = "Encrypted DNS (DoH) needs Windows 11.";
        }
        FillProviderList();
        RestoreControlsFromSettings();
        UpdateDohAvailability();

        PingCanvas.SizeChanged += (_, _) => DrawGraph();
        _autoTimer.Tick += AutoRefresh_Tick;
        Loaded += async (_, _) =>
        {
            _autoTimer.Start();
            await RefreshAllAsync();
            int keep = Math.Clamp(_settings.KeepBackups, 5, 500);
            _ = Task.Run(() => NetOps.PruneBackups(keep)); // keep only the newest backups
        };
        Closing += (_, _) => { _autoTimer.Stop(); StopLive(); if (!_skipSaveOnClose) SaveSettings(); };
        Activated += (_, _) => RefreshIfStale();   // coming back to the window: re-read the Overview if it is old (no timers)
        AppLog.Info("NETFORGE started" + (NetOps.IsAdmin() ? " (administrator)" : ""));
    }

    // ------------------------------------------------------------------ settings / window

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBar(AppTheme.IsDark);
    }

    /// <summary>Makes the Windows title bar match the theme (dark or light). Windows 10 20H1+ and Windows 11.</summary>
    private void ApplyTitleBar(bool dark)
    {
        try
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int on = dark ? 1 : 0;
            // 20 = dark mode (Windows 10 2004+ / 11); 19 = the same switch on older Windows 10 builds.
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));

            // Windows 11 only (ignored on Windows 10): exact colors, written as 0x00BBGGRR.
            int caption = dark ? 0x00140E0B : 0x00F9F3F1; // dark #0B0E14, light #F1F3F9 (same as the window background)
            int text = dark ? 0x00F7F0ED : 0x002B1A15;    // dark #EDF0F7, light #151A2B
            int border = dark ? 0x003F2C25 : 0x00F0E6E2;  // dark #252C3F, light #E2E6F0
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
        }
        catch (Exception ex) { AppLog.Error("Title bar: " + ex.Message); }
    }

    private void ApplyWindowSettings()
    {
        // Never open larger than the usable screen (taskbar excluded), so the title bar stays reachable.
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width - 20);
        MinHeight = Math.Min(MinHeight, area.Height - 20);
        double w = _settings.WindowWidth ?? Width;
        double h = _settings.WindowHeight ?? Height;
        Width = Math.Max(MinWidth, Math.Min(w, area.Width - 20));
        Height = Math.Max(MinHeight, Math.Min(h, area.Height - 20));

        if (_settings.WindowLeft is double left && _settings.WindowTop is double top)
        {
            left = Math.Min(left, area.Right - Width);
            top = Math.Min(top, area.Bottom - Height);
            if (left >= area.Left - 20 && top >= area.Top - 5)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        if (_settings.Maximized) WindowState = WindowState.Maximized;
    }

    private void RestoreControlsFromSettings()
    {
        if (_settings.DnsProvider != null)
        {
            var item = DnsProvider.Items.OfType<ComboBoxItem>().FirstOrDefault(c => c.Tag as string == _settings.DnsProvider);
            if (item != null) DnsProvider.SelectedItem = item;
        }
        if (DnsProvider.SelectedIndex < 0 && DnsProvider.Items.Count > 0) DnsProvider.SelectedIndex = 0;
        DnsPrimary.Text = _settings.CustomPrimary ?? "";
        DnsSecondary.Text = _settings.CustomSecondary ?? "";
        DnsPrimary6.Text = _settings.CustomPrimary6 ?? "";
        DnsSecondary6.Text = _settings.CustomSecondary6 ?? "";
        DnsExtra.Text = _settings.ExtraDnsServers ?? "";
        if (!string.IsNullOrWhiteSpace(_settings.PingHost)) PingHost.Text = _settings.PingHost;
        DnsDoh.IsChecked = _settings.UseDoh && NetOps.SupportsDoh();
        DnsIpv6.IsChecked = _settings.TestIpv6;

        string savedPing = NetOps.CleanHostInput(_settings.OverviewPingTarget ?? "");
        _pingTarget = NetOps.ValidHost(savedPing) ? savedPing : DefaultPingTarget;
        PingTargetBox.Text = _pingTarget;
        AutoRefresh.IsChecked = _settings.AutoRefresh;
        int secs = Math.Clamp(_settings.RefreshSeconds, 2, 3600);
        _settings.RefreshSeconds = secs;
        RefreshSecondsBox.Text = secs.ToString();
        _autoTimer.Interval = TimeSpan.FromSeconds(secs);
        HideIps.IsChecked = _settings.HideIps;
        ThemeBox.SelectedIndex = AppTheme.IsDark ? 0 : 1;

        int tab = _settings.SelectedTab;
        NavList.SelectedIndex = tab >= 0 && tab < NavList.Items.Count ? tab : 0;

        var keepItem = KeepBackups.Items.OfType<ComboBoxItem>().FirstOrDefault(c => c.Content as string == _settings.KeepBackups.ToString());
        KeepBackups.SelectedItem = keepItem ?? KeepBackups.Items[1];
    }

    private void SaveSettings()
    {
        try
        {
            Rect b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
            _settings.WindowWidth = b.Width;
            _settings.WindowHeight = b.Height;
            _settings.WindowLeft = b.Left;
            _settings.WindowTop = b.Top;
            _settings.Maximized = WindowState == WindowState.Maximized;
            _settings.SelectedTab = MainTabs.SelectedIndex;
            _settings.Theme = AppTheme.IsDark ? "Dark" : "Light";
            _settings.DnsAdapter = DnsAdapter.SelectedItem as string ?? _settings.DnsAdapter;
            _settings.TuneAdapter = TuneAdapter.SelectedItem as string ?? _settings.TuneAdapter;
            _settings.MtuAdapter = MtuAdapter.SelectedItem as string ?? _settings.MtuAdapter;
            _settings.DnsProvider = (DnsProvider.SelectedItem as ComboBoxItem)?.Tag as string;
            _settings.CustomPrimary = DnsPrimary.Text;
            _settings.CustomSecondary = DnsSecondary.Text;
            _settings.CustomPrimary6 = DnsPrimary6.Text;
            _settings.CustomSecondary6 = DnsSecondary6.Text;
            _settings.OverviewPingTarget = _pingTarget;
            _settings.AutoRefresh = AutoRefresh.IsChecked == true;
            _settings.HideIps = HideIps.IsChecked == true;
            _settings.ExtraDnsServers = DnsExtra.Text;
            _settings.PingHost = PingHost.Text;
            _settings.UseDoh = DnsDoh.IsChecked == true;
            _settings.TestIpv6 = DnsIpv6.IsChecked == true;
            _settings.Save();
        }
        catch (Exception ex) { AppLog.Error("SaveSettings: " + ex.Message); }
    }

    // ------------------------------------------------------------------ theme

    private void ThemeBox_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || ThemeBox.SelectedIndex < 0) return;   // fires while the window is loading
        bool dark = ThemeBox.SelectedIndex == 0;
        if (dark == AppTheme.IsDark) return;
        AppTheme.Apply(dark);
        ApplyTitleBar(dark);
        DrawGraph();
        Topology.InvalidateVisual();
        _ = RefreshAllAsync(quiet: true);   // re-colours the status and latency values
    }

    /// <summary>The logo for the sidebar: the largest picture inside netforge_app.ico.</summary>
    private static ImageSource? LoadLogo()
    {
        try
        {
            var dec = BitmapDecoder.Create(new Uri("pack://application:,,,/netforge_app.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            return dec.Frames.OrderByDescending(f => f.PixelWidth).First();
        }
        catch (Exception ex) { AppLog.Error("Logo: " + ex.Message); return null; }
    }

    // ------------------------------------------------------------------ hide / copy IP details

    private static readonly Regex Ip4Rx = new(@"\d{1,3}(\.\d{1,3}){3}", RegexOptions.Compiled);
    private static readonly Regex Ip6Rx = new(@"[0-9A-Fa-f]{0,4}(:[0-9A-Fa-f]{0,4}){2,}", RegexOptions.Compiled);

    private static string MaskText(string s) => Ip6Rx.Replace(Ip4Rx.Replace(s, "•••.•••.•••.•••"), "••••:••••:••••");

    private static AdapterDetail MaskDetail(AdapterDetail d) =>
        d with { Ip = MaskText(d.Ip), Gateway = MaskText(d.Gateway), Dns4 = MaskText(d.Dns4), Dns6 = MaskText(d.Dns6) };

    private void HideIps_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ShowAdapters(_lastDetails);
        RebuildTopology();
    }

    /// <summary>Copies the REAL value of one field (even while the screen shows it hidden).</summary>
    private async void CopyField_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AdapterDetail item, Tag: string field } button) return;
        var d = _lastDetails.FirstOrDefault(x => x.Name == item.Name) ?? item;
        string text = field switch { "ip" => d.Ip, "gw" => d.Gateway, "dns4" => d.Dns4, _ => d.Dns6 };
        try
        {
            Clipboard.SetText(text);
            button.Content = "Copied ✔";
            await Task.Delay(1200);
            button.Content = "Copy";
        }
        catch (Exception ex) { MessageBox.Show("Could not copy: " + ex.Message, "NETFORGE"); }
    }

    // ------------------------------------------------------------------ auto refresh interval (Settings)

    private void RefreshSeconds_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyRefreshSeconds();
        e.Handled = true;
    }

    private void RefreshSeconds_LostFocus(object sender, RoutedEventArgs e) => ApplyRefreshSeconds();

    private void ApplyRefreshSeconds()
    {
        if (!int.TryParse(RefreshSecondsBox.Text.Trim(), out int secs) || secs < 2 || secs > 3600)
        {
            RefreshSecondsNote.Text = "Enter a whole number from 2 to 3600.";
            RefreshSecondsNote.Foreground = ErrorText;
            return;
        }
        RefreshSecondsBox.Text = secs.ToString();
        RefreshSecondsNote.Text = $"Auto refresh runs every {secs} s.";
        RefreshSecondsNote.Foreground = MutedText;
        if (secs == _settings.RefreshSeconds) return;
        _settings.RefreshSeconds = secs;
        _autoTimer.Interval = TimeSpan.FromSeconds(secs);
        _settings.Save();
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Reads the whole Overview. <paramref name="quiet"/> = the 10-second automatic refresh: values are replaced in
    /// place instead of flashing "Checking..." / "…" every time.
    /// </summary>
    private async Task RefreshAllAsync(bool quiet = false)
    {
        int gen = ++_refreshGen;                   // a newer refresh makes this one stop writing to the screen
        _lastRefresh = DateTime.Now;
        _refreshesInFlight++;
        try
        {
            var snap = await Task.Run(() =>
            {
                var list = NetOps.GetAdapters();
                var prim = NetOps.PickPrimary(list);
                return (List: list, Primary: prim, Details: NetOps.DescribeActive(list, prim));
            });
            if (gen != _refreshGen) return;
            _adapters = snap.List;
            _lastDetails = snap.Details;
            var primary = snap.Primary;
            ShowAdapters(snap.Details);
            if (!quiet)
            {
                StatusValue.Text = "Checking...";
                StatusValue.Foreground = NeutralText;
            }

            var names = _adapters.Select(a => a.Name).ToList();
            SetItems(DnsAdapter, names, primary?.Name, _settings.DnsAdapter);
            SetItems(TuneAdapter, names, primary?.Name, _settings.TuneAdapter);
            SetItems(MtuAdapter, names, primary?.Name, _settings.MtuAdapter);

            // The DNS latency card follows the adapter that carries the internet.
            string? firstDns = snap.Details.FirstOrDefault(d => d.IsPrimary)?.FirstDns;

            // Both checks run at the same time; the status needs both answers.
            var pingTask = UpdateLatencyAsync(gen, quiet);
            var dnsTask = UpdateDnsLatencyAsync(firstDns, gen, quiet);
            bool pingOk = await pingTask;
            bool dnsOk = await dnsTask;
            if (gen != _refreshGen) return;
            ShowStatus(primary, pingOk, dnsOk);
            RebuildTopology();
            LastUpdated.Text = $"Updated {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            AppLog.Error("Refresh: " + ex.Message);
            if (gen == _refreshGen)
            {
                StatusValue.Text = "Could not read network";
                StatusValue.Foreground = AppTheme.Brush("Bad");
            }
        }
        finally { _refreshesInFlight--; }
    }

    /// <summary>Fills the Overview with one card per connected adapter (Ethernet and Wi-Fi both show when both are on).</summary>
    private void ShowAdapters(List<AdapterDetail> details)
    {
        var real = details.Where(d => !d.IsVirtual).ToList();
        var virt = details.Where(d => d.IsVirtual).ToList();
        var view = HideIps.IsChecked == true ? real.Select(MaskDetail).ToList() : real;
        if (!(AdapterList.ItemsSource is List<AdapterDetail> shownNow && shownNow.SequenceEqual(view)))   // unchanged: no rebuild, no flicker
            AdapterList.ItemsSource = view;
        AdapterEmpty.Visibility = real.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        VirtualNote.Text = "Also connected (virtual / VPN): " + string.Join(", ", virt.Select(v => v.Name));
        VirtualNote.Visibility = virt.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var shown = real.Count > 0 ? real : virt;
        AdapterValue.Text = shown.Count == 0 ? "No active adapter" : string.Join(" + ", shown.Select(d => d.Name));
        var prim = details.FirstOrDefault(d => d.IsPrimary);
        AdapterSub.Text = prim == null ? (shown.Count == 0 ? "check cable or Wi-Fi" : "")
            : shown.Count > 1 ? "internet via " + prim.Name : "carries your internet";
    }

    /// <summary>Status needs more than "has a gateway": a router with no internet behind it is not "Connected".</summary>
    private void ShowStatus(AdapterInfo? primary, bool pingOk, bool dnsOk)
    {
        SolidColorBrush green = AppTheme.Brush("Good"), amber = AppTheme.Brush("Warn"), red = AppTheme.Brush("Bad");
        string pingNote = _pingTarget == DefaultPingTarget ? "Connected · ping blocked" : "Connected · ping target silent";
        (string text, Brush color) = primary == null ? ("Not connected", red)
            : primary.Gateway == null ? ("No gateway", red)
            : pingOk ? ("Connected", green)
            : dnsOk ? (pingNote, amber)   // some networks drop ICMP but the internet works
            : ("No internet", red);
        StatusValue.Text = text;
        StatusValue.Foreground = color;
    }

    // ------------------------------------------------------------------ network map

    /// <summary>Turns the last readings (adapters, ping, DNS latency) into circles and lines for the Overview map.</summary>
    private void RebuildTopology()
    {
        var real = _lastDetails.Where(d => !d.IsVirtual).ToList();
        var shown = (real.Count > 0 ? real : _lastDetails).Take(3).ToList();
        var prim = shown.FirstOrDefault(d => d.IsPrimary) ?? shown.FirstOrDefault();
        bool pingOk = _lastPingMs.HasValue, dnsOk = _lastDnsMs.HasValue;
        NodeState inet = shown.Count == 0 ? NodeState.Bad : pingOk ? NodeState.Ok : dnsOk ? NodeState.Warn : NodeState.Bad;
        NodeState dnsState = dnsOk ? NodeState.Ok : NodeState.Bad;

        var nodes = new List<TopoNode>();
        var edges = new List<TopoEdge>();

        nodes.Add(new TopoNode
        {
            Id = "pc", Kind = NodeKind.Pc, Title = "This PC", Sub = Environment.MachineName,
            State = shown.Count > 0 ? NodeState.Ok : NodeState.Bad,
            Lines = [$"Computer: {Environment.MachineName}", $"Active adapters: {shown.Count}",
                     NetOps.IsAdmin() ? "Running as administrator" : "Standard mode"]
        });

        foreach (var d in shown)
        {
            bool isPrim = ReferenceEquals(d, prim);
            bool wifi = _adapters.FirstOrDefault(a => a.Name == d.Name)?.IsWireless == true;
            nodes.Add(new TopoNode
            {
                Id = "ad:" + d.Name, Kind = NodeKind.Adapter, Wireless = wifi, Title = d.Name, Sub = d.Ip,
                State = isPrim ? NodeState.Ok : NodeState.Idle,
                Lines = [d.Subtitle, "IPv4: " + d.Ip, "Gateway: " + d.Gateway, "Speed: " + d.Speed,
                         "DNS IPv4: " + d.Dns4, "DNS IPv6: " + d.Dns6,
                         isPrim ? "Carries your internet" : "Connected, not used for internet"]
            });
            edges.Add(new TopoEdge { From = "pc", To = "ad:" + d.Name, State = isPrim ? NodeState.Ok : NodeState.Idle, Active = isPrim });
        }

        // One router circle per distinct gateway address.
        var gws = new Dictionary<string, TopoNode>();
        foreach (var d in shown)
        {
            if (d.Gateway == "Not detected") continue;
            bool isPrim = ReferenceEquals(d, prim);
            if (!gws.TryGetValue(d.Gateway, out var gw))
            {
                gw = new TopoNode
                {
                    Id = "gw:" + d.Gateway, Kind = NodeKind.Router, Title = "Router", Sub = d.Gateway,
                    State = isPrim ? NodeState.Ok : NodeState.Idle, Lines = ["Gateway: " + d.Gateway]
                };
                gws[d.Gateway] = gw;
                nodes.Add(gw);
            }
            else if (isPrim) gw.State = NodeState.Ok;
            edges.Add(new TopoEdge { From = "ad:" + d.Name, To = gw.Id, State = isPrim ? NodeState.Ok : NodeState.Idle, Active = isPrim });
        }

        nodes.Add(new TopoNode
        {
            Id = "inet", Kind = NodeKind.Internet, Title = "Internet",
            Sub = pingOk ? $"{_lastPingMs} ms" : shown.Count == 0 ? "offline" : "no reply",
            State = inet,
            Lines = ["Ping target: " + _pingTarget,
                     pingOk ? $"Round trip: {_lastPingMs} ms" : "No ping reply (some networks block ping)"]
        });
        foreach (var gw in gws.Values)
        {
            bool main = gw.State == NodeState.Ok;
            edges.Add(new TopoEdge
            {
                From = gw.Id, To = "inet", State = main ? inet : NodeState.Idle, Active = main,
                Label = main && pingOk ? $"{_lastPingMs} ms" : null
            });
        }
        if (gws.Count == 0)   // nothing to route through: show a broken line instead
            edges.Add(new TopoEdge { From = prim != null ? "ad:" + prim.Name : "pc", To = "inet", State = NodeState.Bad, Active = false });

        if (!string.IsNullOrWhiteSpace(_lastDnsServer))
        {
            nodes.Add(new TopoNode
            {
                Id = "dns", Kind = NodeKind.Dns, Title = "DNS", Sub = _lastDnsServer, State = dnsState,
                Lines = ["Server: " + _lastDnsServer, dnsOk ? $"Lookup time: {_lastDnsMs!.Value:0} ms" : "No answer from this server"]
            });
            string from = prim == null ? "pc" : gws.TryGetValue(prim.Gateway, out var pg) ? pg.Id : "ad:" + prim.Name;
            edges.Add(new TopoEdge { From = from, To = "dns", State = dnsState, Active = true, Label = dnsOk ? $"{_lastDnsMs!.Value:0} ms" : null });
        }

        if (HideIps.IsChecked == true)
            foreach (var n in nodes) { n.Sub = MaskText(n.Sub); n.Lines = n.Lines.Select(MaskText).ToArray(); }
        Topology.SetData(nodes, edges);
    }

    /// <summary>Re-reads the Overview when it is on screen and its data is over 10 seconds old.</summary>
    private void RefreshIfStale()
    {
        if (!IsLoaded || NavList.SelectedIndex != 0 || _busy) return;
        if (DateTime.Now - _lastRefresh < TimeSpan.FromSeconds(10)) return;
        _ = RefreshAllAsync();
    }

    /// <summary>
    /// Every 10 seconds, while the Overview is on screen: ping, DNS latency and the adapter cards are read again.
    /// It does nothing when the window is minimised, on another page, busy applying a change, or still reading.
    /// </summary>
    private async void AutoRefresh_Tick(object? sender, EventArgs e)
    {
        if (AutoRefresh.IsChecked != true || !IsLoaded || !IsVisible || WindowState == WindowState.Minimized) return;
        if (NavList.SelectedIndex != 0 || _busy || _refreshesInFlight > 0) return;
        await RefreshAllAsync(quiet: true);
    }

    /// <summary>Green = fast, amber = okay, red = slow.</summary>
    private static Brush LatencyBrush(double ms) =>
        AppTheme.Brush(ms <= 40 ? "Good" : ms <= 100 ? "Warn" : "Bad");

    private static Brush NeutralText => AppTheme.Brush("TextMain");
    private static Brush MutedText => AppTheme.Brush("TextMuted");
    private static Brush ErrorText => AppTheme.Brush("Bad");

    private async Task<bool> UpdateLatencyAsync(int gen, bool quiet = false)
    {
        string target = _pingTarget;
        if (!quiet)
        {
            LatencyValue.Text = "…";
            LatencyValue.Foreground = NeutralText;
        }
        long? ms = await NetOps.QuickPingAsync(target);
        if (gen != _refreshGen || target != _pingTarget) return ms.HasValue;   // a newer refresh (or another target) owns the card now
        _lastPingMs = ms;
        if (ms is long v)
        {
            LatencyValue.Text = $"{v} ms";
            LatencyValue.Foreground = LatencyBrush(v);
        }
        else
        {
            LatencyValue.Text = "No reply";
            LatencyValue.Foreground = NeutralText;
        }
        return ms.HasValue;
    }

    /// <summary>The ping target box: Enter or leaving the box applies it, then the ping card updates at once.</summary>
    private void PingTarget_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyPingTarget();
        e.Handled = true;
    }

    private void PingTarget_LostFocus(object sender, RoutedEventArgs e) => ApplyPingTarget();

    private async void ApplyPingTarget()
    {
        string host = NetOps.CleanHostInput(PingTargetBox.Text);
        if (!NetOps.ValidHost(host))
        {
            PingNote.Text = "enter a website or IP address";
            PingNote.Foreground = ErrorText;
            return;
        }
        PingTargetBox.Text = host;
        PingNote.Text = "round trip";
        PingNote.Foreground = MutedText;
        if (host == _pingTarget) return;                  // unchanged: leave the running refresh alone
        _pingTarget = host;
        _settings.OverviewPingTarget = host;
        _settings.Save();
        try
        {
            await UpdateLatencyAsync(_refreshGen);
            RebuildTopology();
        }
        catch (Exception ex) { AppLog.Error("Ping target: " + ex.Message); }
    }

    /// <summary>How fast the DNS server this PC uses right now answers real lookups.</summary>
    private async Task<bool> UpdateDnsLatencyAsync(string? server, int gen, bool quiet = false)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            _lastDnsServer = null;
            _lastDnsMs = null;
            DnsLatencyValue.Foreground = NeutralText;
            DnsLatencyValue.Text = "—";
            DnsLatencyServer.Text = "no DNS server found";
            return false;
        }
        if (!quiet)
        {
            DnsLatencyValue.Foreground = NeutralText;
            DnsLatencyValue.Text = "…";
        }
        DnsLatencyServer.Text = server;
        double? ms = null;
        try { ms = await NetOps.DnsLatencyAsync(server); }
        catch (Exception ex) { AppLog.Error("DNS latency: " + ex.Message); }   // never leave the card stuck on "…"
        if (gen != _refreshGen) return ms.HasValue;
        _lastDnsServer = server;
        _lastDnsMs = ms;
        if (ms is double v)
        {
            DnsLatencyValue.Text = $"{v:0} ms";
            DnsLatencyValue.Foreground = LatencyBrush(v);
        }
        else
        {
            DnsLatencyValue.Text = "No reply";
            DnsLatencyValue.Foreground = NeutralText;
            DnsLatencyServer.Text = server + " (no answer)";
        }
        return ms.HasValue;
    }

    private void AddRecent(string text)
    {
        _recent.Insert(0, $"{DateTime.Now:HH:mm}   {text}");
        while (_recent.Count > 8) _recent.RemoveAt(_recent.Count - 1);
        RecentEmpty.Visibility = Visibility.Collapsed;
    }

    private void Nav_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (MainTabs == null || NavList == null || NavList.SelectedIndex < 0) return; // fires while the window is loading
        MainTabs.SelectedIndex = NavList.SelectedIndex;
        if (NavList.SelectedIndex == 0) RefreshIfStale();   // Overview: show what changed while you were on another page
    }

    /// <summary>Keeps the current choice, else the remembered one, else the best-guess active adapter.</summary>
    private static void SetItems(ComboBox box, List<string> names, string? preferred, string? remembered)
    {
        string? prior = box.SelectedItem as string;
        if (box.ItemsSource is List<string> current && current.SequenceEqual(names)) return;   // unchanged: keep the selection and fire no events
        box.ItemsSource = names;
        string? pick = prior != null && names.Contains(prior) ? prior
            : remembered != null && names.Contains(remembered) ? remembered
            : preferred;
        if (pick != null && names.Contains(pick)) box.SelectedItem = pick;
        else if (names.Count > 0) box.SelectedIndex = 0;
    }

    private static string? Selected(ComboBox box, OutputBox output)
    {
        if (box.SelectedItem is string s) return s;
        output.Text = "Select a network adapter first.";
        return null;
    }

    private static bool Confirm(string message) =>
        MessageBox.Show(message, "NETFORGE confirmation", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private static string Describe(Exception ex) =>
        ex is Win32Exception { NativeErrorCode: 1223 }
            ? "Cancelled: administrator permission (UAC) was declined. Nothing was changed."
            : "ERROR: " + ex.Message;

    private static void AppendLine(OutputBox box, string line)
    {
        box.AppendText(line + Environment.NewLine);
        box.ScrollToEnd();
    }

    /// <summary>
    /// Wraps an output box with a small header row ("OUTPUT" on the left, Copy / Save / Clear on the right),
    /// so the buttons are always visible above the text instead of hidden below a tall box.
    /// </summary>
    private static void AddOutputTools(OutputBox box)
    {
        if (box.Parent is not Panel parent) return;
        int index = parent.Children.IndexOf(box);
        if (index < 0) return;

        var small = new Thickness(10, 3, 10, 3);
        var copy = new Button { Content = "Copy", Padding = small, Margin = new Thickness(4, 0, 0, 0) };
        var save = new Button { Content = "Save…", Padding = small, Margin = new Thickness(4, 0, 0, 0) };
        var clear = new Button { Content = "Clear", Padding = small, Margin = new Thickness(4, 0, 0, 0) };

        copy.Click += (_, _) =>
        {
            try { if (box.Text.Length > 0) Clipboard.SetText(box.Text); }
            catch (Exception ex) { MessageBox.Show("Could not copy: " + ex.Message, "NETFORGE"); }
        };
        save.Click += (_, _) => SaveOutput(box);
        clear.Click += (_, _) => box.Clear();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(copy);
        buttons.Children.Add(save);
        buttons.Children.Add(clear);
        DockPanel.SetDock(buttons, Dock.Right);

        var outputLabel = new TextBlock
        {
            Text = "OUTPUT",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        outputLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");   // follows the dark / light theme

        var header = new DockPanel { Margin = new Thickness(4, 0, 4, 2) };
        header.Children.Add(buttons);
        header.Children.Add(outputLabel);
        DockPanel.SetDock(header, Dock.Top);

        // Swap the box for a panel that holds the header + the box, in the same grid cell.
        int row = Grid.GetRow(box), rowSpan = Grid.GetRowSpan(box), col = Grid.GetColumn(box), colSpan = Grid.GetColumnSpan(box);
        var margin = box.Margin;
        parent.Children.RemoveAt(index);
        box.Margin = new Thickness(margin.Left, 0, margin.Right, margin.Bottom);
        box.MinHeight = 110;
        var wrapper = new DockPanel { Margin = new Thickness(0, margin.Top, 0, 0) };
        wrapper.Children.Add(header);
        wrapper.Children.Add(box);
        Grid.SetRow(wrapper, row);
        Grid.SetRowSpan(wrapper, rowSpan);
        Grid.SetColumn(wrapper, col);
        Grid.SetColumnSpan(wrapper, colSpan);
        parent.Children.Insert(index, wrapper);
    }

    /// <summary>Save the output as a colour HTML report (default) or plain text.</summary>
    private static void SaveOutput(OutputBox box)
    {
        if (box.Text.Length == 0) { MessageBox.Show("There is nothing to save yet.", "NETFORGE"); return; }
        string page = box.Name.EndsWith("Output") ? box.Name[..^6] : box.Name;
        var dialog = new SaveFileDialog
        {
            Title = "Save output",
            Filter = "HTML report (*.html)|*.html|Text file (*.txt)|*.txt",
            FileName = $"netforge_{page}_{DateTime.Now:yyyyMMdd_HHmmss}",
            AddExtension = true
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            bool text = dialog.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(dialog.FileName, text ? box.Text : box.ToHtml("NETFORGE · " + page), Encoding.UTF8);
        }
        catch (Exception ex) { MessageBox.Show("Could not save: " + ex.Message, "NETFORGE"); }
    }

    /// <summary>Runs work with busy/cursor handling and logging; shows errors in the given output box.</summary>
    private async Task GuardAsync(string action, OutputBox output, Func<Task> work)
    {
        if (_busy)
        {
            MessageBox.Show("Another operation is still running. Please wait for it to finish.", "NETFORGE");
            return;
        }
        _busy = true;
        Mouse.OverrideCursor = Cursors.Wait;
        AppLog.Info("START " + action);
        if (ReferenceEquals(output, OverviewOutput)) OverviewOutput.BringIntoView();   // the output box sits below the cards: scroll to it
        try
        {
            await work();
            output.Finish(action);
            AppLog.Info("DONE  " + action);
            AddRecent(action + "  ·  done");
        }
        catch (Exception ex)
        {
            output.Text = Describe(ex);
            output.Fail(action, ex is Win32Exception { NativeErrorCode: 1223 });
            AppLog.Error(action + ": " + ex.Message);
            AddRecent(action + (ex is Win32Exception { NativeErrorCode: 1223 } ? "  ·  cancelled" : "  ·  failed"));
        }
        finally
        {
            _busy = false;
            Mouse.OverrideCursor = null;
            if (ReferenceEquals(output, OverviewOutput)) OverviewOutput.BringIntoView();
        }
    }

    /// <summary>Runs blocking work on a background thread so the window never freezes.</summary>
    private Task RunAsync(string action, OutputBox output, Func<string> work,
        string busyText = "Working… (approve the UAC prompt if it appears)") =>
        GuardAsync(action, output, async () =>
        {
            output.Text = busyText;
            string result = await Task.Run(work);
            // Read-only PowerShell queries report failures as text starting with "ERROR:" instead of throwing.
            // Treat that as a failure so the log and "Recent operations" do not claim success.
            if (result.StartsWith("ERROR:", StringComparison.Ordinal))
                throw new InvalidOperationException(result.Substring(6).Trim());
            output.Text = result;
            AppLog.Info(action + " result: " + result);
        });

    private string ProfileNote(string adapter, bool wifiProfile)
    {
        var info = _adapters.FirstOrDefault(a => a.Name == adapter);
        if (info == null || info.IsWireless == wifiProfile) return "";
        return $"\n\nNote: '{adapter}' is {(info.IsWireless ? "a Wi-Fi" : "not a Wi-Fi")} adapter, " +
               $"but the {(wifiProfile ? "Wi-Fi" : "Ethernet")} profile is selected.";
    }

    // ------------------------------------------------------------------ overview

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAllAsync();

    private async void FlushDns_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("Flush DNS", OverviewOutput, NetOps.FlushDns, "Flushing DNS cache… (approve the UAC prompt)");
        _ = RefreshAllAsync();   // the DNS latency card should reflect the emptied cache
    }

    private async void Renew_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Flush DNS and renew your IP address?\n\nYour internet will disconnect for a few seconds. No settings are changed.")) return;
        await RunAsync("Renew connection", OverviewOutput, NetOps.RenewConnection, "Renewing… (approve the UAC prompt)");
        await Task.Delay(3000);   // the adapter needs a moment to come back with its new address
        _ = RefreshAllAsync();
    }

    private async void FullReset_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("FULL NETWORK RESET\n\nThis resets Winsock and the TCP/IP stack. Any static IP address settings are removed " +
                     "(a backup is made first, and 'Undo last change' can bring them back).\n\n" +
                     "You must restart Windows afterwards. Only do this if your network is broken.\n\nContinue?")) return;
        await RunAsync("Full network reset", OverviewOutput, NetOps.FullNetworkReset, "Resetting… (approve the UAC prompt)");

        // The reset only takes effect after a restart: offer one (never automatic, with a 30 s countdown to cancel).
        if (OverviewOutput.Text.Contains("Restart Windows now") &&
            Confirm("The network reset is done, but it only takes effect after Windows restarts.\n\n" +
                    "Restart Windows now? You get a 30-second countdown (cancel it with:  shutdown /a ).\n" +
                    "Save your work in other programs first."))
        {
            try
            {
                Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
                    "/r /t 30 /c \"NETFORGE: restarting to finish the network reset.\"")
                { UseShellExecute = false, CreateNoWindow = true });
                AppendLine(OverviewOutput, "");
                AppendLine(OverviewOutput, "Restarting in 30 seconds. To cancel, open PowerShell and run:  shutdown /a");
                AppLog.Info("Restart scheduled after full network reset");
            }
            catch (Exception ex) { MessageBox.Show("Could not start the restart: " + ex.Message, "NETFORGE"); }
        }
    }

    private void NetworkSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show("Could not open Windows Network Settings: " + ex.Message, "NETFORGE"); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(AppLog.LogFile)) AppLog.Info("Log opened.");
            Process.Start(new ProcessStartInfo(AppLog.LogFile) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show("Could not open the log: " + ex.Message, "NETFORGE"); }
    }

    private void AdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Restart NETFORGE as administrator?\n\nWindows asks for permission once. After that NETFORGE won't ask again before each change.")) return;
        try
        {
            string? exe = Environment.ProcessPath;
            if (exe == null) throw new InvalidOperationException("Could not find NETFORGE.exe.");
            SaveSettings();
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Exception ex) { MessageBox.Show(Describe(ex), "NETFORGE"); }
    }

    // ------------------------------------------------------------------ backup / restore / undo

    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Create a local backup of the current network interface configuration and adapter properties?")) return;
        bool fromOverview = ReferenceEquals(MainTabs.SelectedItem, MainTabs.Items[0]);
        await RunAsync("Create backup", fromOverview ? OverviewOutput : BackupOutput, NetOps.CreateBackup);
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        bool fromOverview = ReferenceEquals(MainTabs.SelectedItem, MainTabs.Items[0]);
        OutputBox output = fromOverview ? OverviewOutput : BackupOutput;
        var set = NetOps.LatestBackup();
        if (set == null)
        {
            output.Text = "No backup found yet. A backup is created automatically before every change you make in NETFORGE.";
            if (fromOverview) OverviewOutput.BringIntoView();
            return;
        }
        if (!Confirm($"Undo the last change?\n\nThis restores your network settings from the backup made on {set.Time:g}" +
                     (set.CsvPath != null ? ", including adapter settings that were changed since" : "") +
                     ".\nA safety backup of the current state is created first.")) return;
        await RunAsync("Undo last change", output, () => NetOps.RestoreBackup(set.NetshPath));
        if (fromOverview)
        {
            await Task.Delay(2000);   // settings were just restored: show the new values
            _ = RefreshAllAsync();
        }
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NETFORGE");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show("Could not open the data folder: " + ex.Message, "NETFORGE"); }
    }

    private void KeepBackups_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (KeepBackups?.SelectedItem is ComboBoxItem { Content: string text } && int.TryParse(text, out int n))
            _settings.KeepBackups = n;
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Forget the saved window position, adapters and options?\n\nBackups and the log are not touched.")) return;
        try
        {
            string file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NETFORGE", "settings.json");
            if (File.Exists(file)) File.Delete(file);
            _skipSaveOnClose = true; // otherwise closing the window would write them again
            AddRecent("Saved settings reset");
            MessageBox.Show("Saved settings were reset. They take effect the next time you start NETFORGE.", "NETFORGE");
        }
        catch (Exception ex) { MessageBox.Show("Could not reset the settings: " + ex.Message, "NETFORGE"); }
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(NetOps.BackupDir);
            Process.Start(new ProcessStartInfo(NetOps.BackupDir) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show("Could not open the backup folder: " + ex.Message, "NETFORGE"); }
    }

    private async void PruneBackups_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Delete all backups except the newest 10?\n\nThis cannot be undone.")) return;
        int deleted = await Task.Run(() => NetOps.PruneBackups(10));
        BackupOutput.Text = deleted == 0
            ? "Nothing to delete. You have 10 or fewer backups."
            : $"Deleted {deleted} old backup(s). The newest 10 were kept.";
        AppLog.Info("Pruned backups: " + deleted);
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(NetOps.BackupDir);
        var dialog = new OpenFileDialog
        {
            Title = "Select NETFORGE netsh backup",
            InitialDirectory = NetOps.BackupDir,
            Filter = "NETFORGE netsh backup (*.txt)|*.txt|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        string file = dialog.FileName;
        if (!Confirm($"Restore this network configuration?\n\n{file}\n\nIt can change multiple interface settings. A safety backup of the current configuration is created first.")) return;
        await RunAsync("Restore backup", BackupOutput, () => NetOps.RestoreBackup(file));
    }

    // ------------------------------------------------------------------ DNS

    /// <summary>Builds the Provider dropdown: "Name  ·  Best for ..." for each provider. The plain name is kept in Tag.</summary>
    private void FillProviderList()
    {
        DnsProvider.Items.Clear();
        DnsProvider.Items.Add(new ComboBoxItem
        {
            Content = NetOps.AutomaticKey + "  ·  Best for your router's own DNS (default)",
            Tag = NetOps.AutomaticKey,
            ToolTip = "Uses the DNS servers your router or internet provider hands out."
        });
        foreach (var p in NetOps.Providers)
            DnsProvider.Items.Add(new ComboBoxItem { Content = p.Label, Tag = p.Key, ToolTip = p.Note });
        DnsProvider.Items.Add(new ComboBoxItem
        {
            Content = NetOps.CustomKey + "  ·  Best for your own servers (IPv4 and/or IPv6)",
            Tag = NetOps.CustomKey,
            ToolTip = "Type your own DNS servers, IPv4, IPv6 or both."
        });
        DnsProvider.SelectedIndex = 0;
    }

    private string SelectedProviderKey() => (DnsProvider.SelectedItem as ComboBoxItem)?.Tag as string ?? NetOps.AutomaticKey;

    private ComboBoxItem? ProviderItem(string key) =>
        DnsProvider.Items.OfType<ComboBoxItem>().FirstOrDefault(c => c.Tag as string == key);

    private void DnsProvider_Changed(object sender, SelectionChangedEventArgs e) => UpdateDohAvailability();

    private void UpdateDohAvailability()
    {
        if (DnsDoh == null || DnsProvider == null || CustomDnsPanel == null || DnsProviderNote == null) return; // fires while the window is still loading
        string provider = SelectedProviderKey();
        CustomDnsPanel.Visibility = provider == NetOps.CustomKey ? Visibility.Visible : Visibility.Collapsed;

        var info = NetOps.GetProvider(provider);
        bool win11 = NetOps.SupportsDoh();
        bool usable = win11 && info?.DohTemplate != null;
        DnsDoh.IsEnabled = usable;
        if (!usable) DnsDoh.IsChecked = false;
        DnsDoh.ToolTip = !win11 ? "Encrypted DNS (DoH) needs Windows 11."
            : info == null ? "Encrypted DNS (DoH) works with the built-in providers, not with Automatic or Custom."
            : info.DohTemplate == null ? info.Key + " has no free encrypted-DNS address, so it can only be used as normal DNS."
            : "Also switch on encrypted DNS (DoH) for this provider.";

        DnsProviderNote.Text = provider == NetOps.AutomaticKey ? "Uses whatever DNS servers your router or internet provider hands out (DHCP)."
            : provider == NetOps.CustomKey ? "Type your own servers below: IPv4, IPv6 or both. Anything you leave empty is not changed."
            : info == null ? ""
            : info.Note + "\nIPv4: " + string.Join(", ", info.V4) + "     IPv6: " + (info.V6.Length > 0 ? string.Join(", ", info.V6) : "none");
    }

    private async void ApplyDns_Click(object sender, RoutedEventArgs e)
    {
        if (Selected(DnsAdapter, DnsOutput) is not string adapter) return;
        string provider = SelectedProviderKey();
        DnsPlan plan;
        try
        {
            plan = NetOps.PlanDns(provider, DnsPrimary.Text, DnsSecondary.Text, DnsDoh.IsChecked == true,
                DnsPrimary6.Text, DnsSecondary6.Text);
        }
        catch (Exception ex) { DnsOutput.Text = Describe(ex); return; }

        if (!Confirm($"Apply {plan.Label} DNS to '{adapter}'? A backup is created first. Your network may briefly reconnect.")) return;
        await RunAsync("Apply DNS " + plan.Label, DnsOutput, () => NetOps.ApplyDns(adapter, plan));
    }

    private async void AutoDns_Click(object sender, RoutedEventArgs e)
    {
        if (Selected(DnsAdapter, DnsOutput) is not string adapter) return;
        if (!Confirm($"Restore automatic (DHCP) DNS for '{adapter}'? A backup is created first.")) return;
        var plan = NetOps.PlanDns(NetOps.AutomaticKey, "", "");
        await RunAsync("Restore automatic DNS", DnsOutput, () => NetOps.ApplyDns(adapter, plan));
    }

    private async void ShowDns_Click(object sender, RoutedEventArgs e)
    {
        if (Selected(DnsAdapter, DnsOutput) is not string adapter) return;
        await RunAsync("Show DNS", DnsOutput, () => NetOps.ShowDns(adapter), "Reading DNS settings…");
    }

    private async void BestDns_Click(object sender, RoutedEventArgs e)
    {
        string? adapter = DnsAdapter.SelectedItem as string;
        string extraText = DnsExtra.Text;
        bool testV6 = DnsIpv6.IsChecked == true;
        bool wantDoh = DnsDoh.IsChecked == true;
        string? autoPick = null;   // set when a built-in provider wins
        double autoMs = 0;

        await GuardAsync("Find fastest DNS", DnsOutput, async () =>
        {
            DnsOutput.Clear();
            void Log(string s) => AppendLine(DnsOutput, s);

            var servers = NetOps.PresetServers().ToList();
            string? current = adapter != null ? NetOps.CurrentDnsV4(adapter) : null;
            if (current != null && servers.All(s => s.Ip != current)) servers.Insert(0, ("Your current DNS", current));

            foreach (string part in extraText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (NetOps.TryNormalizeIPv4(part, out string v4))
                {
                    if (servers.All(s => s.Ip != v4)) servers.Add(("Custom " + v4, v4));
                }
                else if (NetOps.TryNormalizeIPv6(part, out string v6))
                {
                    if (servers.All(s => s.Ip != v6)) servers.Add(("Custom " + v6 + " (IPv6)", v6));
                }
                else Log($"Ignored '{part}': not a valid IPv4 or IPv6 address.");
            }
            if (testV6) servers.AddRange(NetOps.PresetServersV6());

            Log($"Testing {servers.Count} DNS servers: 24 real lookups + 3 pings each (up to about {servers.Count * 4} seconds). Please wait...");
            Log("");
            var results = await NetOps.BenchmarkDnsAsync(servers, Log);

            var ranked = results
                .OrderBy(r => r.Sent == 0 || (double)r.Ok / r.Sent < 0.9)   // unreliable servers last
                .ThenBy(r => r.Ok == 0 ? double.MaxValue : r.MedianMs)
                .ToList();

            Log("");
            Log("@@HEAD|DNS RANKING · fastest first (real lookup time)");
            Log("Legend: ★ best · green = fast · amber = okay · red = slow or failed");
            double bestMs = ranked.Where(r => r.Ok > 0).Select(r => r.MedianMs).DefaultIfEmpty(1).Min();
            for (int i = 0; i < ranked.Count; i++)
            {
                var r = ranked[i];
                bool dead = r.Ok == 0;
                string lookup = r.Ok > 0 ? $"{r.MedianMs:0.0} ms" : r.Sent == 0 ? "skipped" : "no reply";
                string ping = r.PingMs >= 0 ? $"{r.PingMs:0} ms" : "blocked";
                string success = r.Sent == 0 ? "-" : $"{r.Ok}/{r.Sent}";
                string state = dead ? "bad" : (double)r.Ok / r.Sent < 0.9 ? "warn" : r.MedianMs <= 30 ? "ok" : r.MedianMs <= 80 ? "warn" : "bad";
                int score = dead ? 0 : (int)Math.Clamp(bestMs / r.MedianMs * 100, 5, 100);
                Log($"@@ROW|{i + 1}|{r.Name}|{lookup}|ping {ping} · passed {success}|{score}|{state}");
            }
            if (ranked.Any(r => r.Name.EndsWith("(IPv6)") && r.Ok == 0))
                Log("(IPv6 servers with 'no reply' are normal if your internet connection has no IPv6.)");

            // Only IPv4 servers can be applied by the DNS tab, so the winner is picked from those.
            // A provider that blocks ads or adult sites is never selected automatically: that should be your choice.
            static bool Neutral(DnsBenchResult r) => (NetOps.GetProvider(r.Name)?.Filter ?? DnsFilter.None) <= DnsFilter.Malware;
            var fastestOverall = ranked.FirstOrDefault(r => !r.Name.EndsWith("(IPv6)") && r.Ok > 0);
            var best = ranked.FirstOrDefault(r => !r.Name.EndsWith("(IPv6)") && r.Ok > 0 && Neutral(r));
            Log("");
            if (best == null)
            {
                Log("No DNS server answered. Check your internet connection, firewall or VPN, then try again.");
                return;
            }

            Log($"Fastest: {best.Name} ({best.MedianMs:0.0} ms per lookup).");
            if (fastestOverall != null && fastestOverall != best)
                Log($"Fastest overall was {fastestOverall.Name} ({fastestOverall.MedianMs:0.0} ms), but it blocks ads or adult sites, so it was not selected for you. Pick it yourself if you want that filtering.");

            if (best.Name == "Your current DNS")
            {
                Log("Your current DNS is already the fastest, so no change is needed.");
            }
            else if (best.Name.StartsWith("Custom "))
            {
                var custom = ProviderItem(NetOps.CustomKey);
                if (custom != null) DnsProvider.SelectedItem = custom;
                DnsPrimary.Text = best.Ip;
                DnsSecondary.Text = "";
                Log($"'Custom' with {best.Ip} is now selected. Press 'Apply DNS' to use it.");
            }
            else
            {
                var item = ProviderItem(best.Name);
                if (item != null) DnsProvider.SelectedItem = item;
                Log($"'{best.Name}' is now selected in the Provider box.");
                autoPick = best.Name;
                autoMs = best.MedianMs;
            }
            Log("");
            Log("Notes: results vary a little each run, so test 2-3 times. This measures speed only. " +
                "Providers marked Security, Family or Ads (and Quad9, AdGuard, OpenDNS, DNS4EU) block some domains, " +
                "which plain Cloudflare, Google, Control D, DNS.SB and NextDNS do not. " +
                "A faster DNS does not lower in-game ping.");
        });

        // Automatic pick: offer to apply the winner right away (never forced: you confirm first).
        if (autoPick != null && adapter != null &&
            Confirm($"Fastest DNS found: {autoPick} ({autoMs:0.0} ms per lookup).\n\nApply it to '{adapter}' now? A backup is created first, and 'Undo last change' can reverse it."))
        {
            DnsPlan plan;
            try
            {
                bool doh = wantDoh && NetOps.SupportsDoh() && NetOps.HasDoh(autoPick);
                plan = NetOps.PlanDns(autoPick, "", "", doh);
            }
            catch (Exception ex) { AppendLine(DnsOutput, Describe(ex)); return; }

            await GuardAsync("Apply DNS " + plan.Label, DnsOutput, async () =>
            {
                AppendLine(DnsOutput, "");
                AppendLine(DnsOutput, "@@HEAD|APPLYING " + plan.Label + " DNS TO " + adapter);
                AppendLine(DnsOutput, "Working… (approve the UAC prompt if it appears)");
                string result = await Task.Run(() => NetOps.ApplyDns(adapter, plan));
                AppendLine(DnsOutput, result);
            });
            _ = RefreshAllAsync(quiet: true);
        }
    }

    // ------------------------------------------------------------------ adapter tuning

    private void TuneAdapter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TuneProfile == null || TuneAdapter.SelectedItem is not string name) return;
        var info = _adapters.FirstOrDefault(a => a.Name == name);
        if (info != null) TuneProfile.SelectedIndex = info.IsWireless ? 1 : 0;
    }

    private async void PreviewTune_Click(object sender, RoutedEventArgs e)
    {
        if (Selected(TuneAdapter, TuneOutput) is not string adapter) return;
        bool wifi = TuneProfile.SelectedIndex == 1;
        await RunAsync("Preview adapter profile", TuneOutput, () => NetOps.PreviewAdapter(adapter, wifi), "Reading driver properties…");
    }

    private async void ApplyTune_Click(object sender, RoutedEventArgs e)
    {
        if (Selected(TuneAdapter, TuneOutput) is not string adapter) return;
        bool wifi = TuneProfile.SelectedIndex == 1;
        if (!Confirm($"Create a backup and apply the {(wifi ? "Wi-Fi" : "Ethernet")} profile to '{adapter}'? " +
                     "Unsupported driver settings are skipped. The adapter is not restarted automatically. 'Undo last change' can reverse it." +
                     ProfileNote(adapter, wifi))) return;
        await RunAsync("Apply adapter profile", TuneOutput, () => NetOps.ApplyAdapterProfile(adapter, wifi));
    }

    // ------------------------------------------------------------------ TCP / MTU

    private async void ReadTcp_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("Read TCP settings", TcpOutput, NetOps.TcpStatus, "Reading TCP settings…");

    private async void ApplyTcp_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Back up the current network configuration and set TCP auto-tuning to Normal, RSS enabled and ECN disabled?")) return;
        await RunAsync("Apply TCP defaults", TcpOutput, NetOps.ApplyTcpSafe);
    }

    private async void ResetTcp_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("Restore TCP auto-tuning, RSS and ECN to Windows defaults? A backup is created first.")) return;
        await RunAsync("Reset TCP", TcpOutput, NetOps.ResetTcp);
    }

    private async void ApplyMtu_Click(object sender, RoutedEventArgs e)
    {
        string text = MtuValue.Text.Trim();
        if (text.Length == 0) { TcpOutput.Text = "The MTU field is empty - nothing to apply."; return; }
        if (!int.TryParse(text, out int mtu) || mtu < 576 || mtu > 9000)
        {
            TcpOutput.Text = "Enter a whole-number MTU between 576 and 9000.";
            return;
        }
        if (Selected(MtuAdapter, TcpOutput) is not string adapter) return;
        if (!Confirm($"Back up the current configuration and set the IPv4 MTU to {mtu} for '{adapter}'? An incorrect MTU can break connectivity.")) return;
        await RunAsync("Set MTU " + mtu, TcpOutput, () => NetOps.SetMtu(adapter, mtu));
    }

    // ------------------------------------------------------------------ diagnostics

    private Task PingHostAsync(string host) =>
        GuardAsync("Ping " + host, DiagOutput, async () =>
        {
            DiagOutput.Clear();
            await NetOps.PingAsync(host, line => AppendLine(DiagOutput, line));
        });

    private async void Ping_Click(object sender, RoutedEventArgs e) => await PingHostAsync(PingHost.Text.Trim());

    private async void GatewayPing_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var adapters = await Task.Run(NetOps.GetAdapters);
            string? gw = NetOps.PickPrimary(adapters)?.Gateway;
            if (gw == null) throw new InvalidOperationException("No IPv4 default gateway found. Is an adapter connected?");
            PingHost.Text = gw;
            await PingHostAsync(gw);
        }
        catch (Exception ex) { DiagOutput.Text = Describe(ex); }
    }

    private async void Regions_Click(object sender, RoutedEventArgs e)
    {
        await GuardAsync("Game region test", DiagOutput, async () =>
        {
            DiagOutput.Clear();
            void Log(string s) => AppendLine(DiagOutput, s);
            Log("Measuring the delay to data centers around the world (about 30-60 seconds). Please wait...");
            Log("");
            var results = await NetOps.TestRegionsAsync(Log);

            var ranked = results
                .OrderBy(r => r.Ok == 0)
                .ThenBy(r => r.MedianMs)
                .ToList();

            Log("");
            Log("@@HEAD|GAME REGION RANKING · lowest delay first");
            Log("Legend: ★ closest · green = under 80 ms · amber = under 150 ms · red = slow or unreachable");
            double bestMs = ranked.Where(r => r.Ok > 0).Select(r => r.MedianMs).DefaultIfEmpty(1).Min();
            for (int i = 0; i < ranked.Count; i++)
            {
                var r = ranked[i];
                string state = r.Ok == 0 ? "bad" : r.MedianMs <= 80 ? "ok" : r.MedianMs <= 150 ? "warn" : "bad";
                int score = r.Ok == 0 ? 0 : (int)Math.Clamp(bestMs / r.MedianMs * 100, 5, 100);
                string median = r.Ok > 0 ? $"{r.MedianMs:0} ms" : "no reply";
                string best = r.Ok > 0 ? $"best {r.MinMs:0} ms" : "unreachable";
                Log($"@@ROW|{i + 1}|{r.Name}|{median}|{best} · passed {r.Ok}/{r.Tries}|{score}|{state}");
            }

            var top = ranked.FirstOrDefault(r => r.Ok > 0);
            Log("");
            if (top == null)
                Log("No region answered. Check your internet connection, firewall or VPN, then try again.");
            else
            {
                Log($"Closest region: {top.Name} ({top.MedianMs:0} ms).");
                var next = ranked.Skip(1).FirstOrDefault(r => r.Ok > 0);
                if (next != null) Log($"Runner-up: {next.Name} ({next.MedianMs:0} ms).");
            }
            Log("");
            Log("Note: these are cloud data centers (AWS regions), a guide to distance and routing quality. " +
                "They are not your game's own servers, so use them to compare regions and spot a bad route, not as your exact in-game ping.");
        });
    }

    // live ping ----------------------------------------------------------

    private async void LiveStart_Click(object sender, RoutedEventArgs e)
    {
        if (_liveCts != null) return;
        string host = PingHost.Text.Trim();
        if (!NetOps.ValidHost(host)) { DiagOutput.Text = "Enter a valid hostname or IP address."; return; }

        _samples.Clear();
        _liveSent = _liveLost = _liveOk = _jitterCount = 0;
        _liveSum = _jitterSum = 0;
        _liveMin = long.MaxValue;
        _liveMax = 0;
        _lastRtt = null;
        DrawGraph();
        LiveStats.Text = $"Live ping to {host}: waiting for the first reply…";

        var cts = new CancellationTokenSource();
        _liveCts = cts;
        LiveStartButton.IsEnabled = false;
        LiveStopButton.IsEnabled = true;
        AppLog.Info("START live ping " + host);
        try
        {
            await NetOps.LivePingAsync(host, OnLiveSample, cts.Token);
        }
        catch (Exception ex)
        {
            DiagOutput.Text = Describe(ex);
            AppLog.Error("Live ping: " + ex.Message);
        }
        finally
        {
            cts.Dispose();
            _liveCts = null;
            LiveStartButton.IsEnabled = true;
            LiveStopButton.IsEnabled = false;
            if (_liveSent > 0) LiveStats.Text = "Stopped. " + LiveStats.Text;
        }
    }

    private void LiveStop_Click(object sender, RoutedEventArgs e) => StopLive();

    private void StopLive()
    {
        try { _liveCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void OnLiveSample(long? rtt)
    {
        _liveSent++;
        _samples.Add(rtt);
        if (_samples.Count > MaxGraphSamples) _samples.RemoveAt(0);

        if (rtt is long ms)
        {
            _liveOk++;
            _liveSum += ms;
            _liveMin = Math.Min(_liveMin, ms);
            _liveMax = Math.Max(_liveMax, ms);
            if (_lastRtt is long prev) { _jitterSum += Math.Abs(ms - prev); _jitterCount++; }
            _lastRtt = ms;
        }
        else
        {
            _liveLost++;
            _lastRtt = null;
        }

        double lossPct = _liveLost * 100.0 / _liveSent;
        string last = rtt is long l ? $"{l} ms" : "lost";
        string range = _liveOk > 0
            ? $"   Min/Avg/Max {_liveMin}/{_liveSum / _liveOk:0.#}/{_liveMax} ms   Jitter {(_jitterCount > 0 ? _jitterSum / _jitterCount : 0):0.#} ms"
            : "";
        LiveStats.Text = $"Sent {_liveSent}   Lost {_liveLost} ({lossPct:0.#}%)   Last {last}{range}";
        DrawGraph();
    }

    private void DrawGraph()
    {
        double w = PingCanvas.ActualWidth, h = PingCanvas.ActualHeight;
        if (w < 40 || h < 40) return;
        PingCanvas.Children.Clear();

        var rtts = _samples.Where(s => s.HasValue).Select(s => s!.Value).ToList();
        double max = Math.Max(50, rtts.Count > 0 ? rtts.Max() * 1.25 : 50);

        for (int i = 1; i <= 3; i++)
        {
            double y = h - (h - 6) * i / 4.0 - 3;
            PingCanvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = GridBrush, StrokeThickness = 1 });
            var label = new TextBlock { Text = $"{max * i / 4.0:0} ms", Foreground = LabelBrush, FontSize = 10 };
            Canvas.SetLeft(label, 4);
            Canvas.SetTop(label, y - 14);
            PingCanvas.Children.Add(label);
        }

        int n = _samples.Count;
        if (n == 0) return;
        double step = (w - 12) / (MaxGraphSamples - 1);
        var points = new PointCollection();
        for (int i = 0; i < n; i++)
        {
            double x = w - 6 - (n - 1 - i) * step;
            if (_samples[i] is long v)
            {
                double y = h - 3 - Math.Min(v, max) / max * (h - 6);
                points.Add(new Point(x, y));
            }
            else
            {
                PingCanvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = 0, Y2 = h, Stroke = LossBrush, StrokeThickness = 2 });
            }
        }
        if (points.Count > 1)
            PingCanvas.Children.Add(new Polyline { Points = points, Stroke = LineBrush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
        else if (points.Count == 1)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Fill = LineBrush };
            Canvas.SetLeft(dot, points[0].X - 3);
            Canvas.SetTop(dot, points[0].Y - 3);
            PingCanvas.Children.Add(dot);
        }
    }
}

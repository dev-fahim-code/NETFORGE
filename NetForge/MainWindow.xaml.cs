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

    // 1.3.0 troubleshooting: the last results are kept so the health report can include them
    private List<DiagStep>? _lastSteps;
    private DiagVerdict? _lastVerdict;
    private TraceResult? _lastTrace;
    private PathMtuResult? _lastMtu;
    private CancellationTokenSource? _traceCts;

    // bandwidth monitor (only ticks while you have started it)
    private const int MaxBwSamples = 60;
    private readonly DispatcherTimer _bwTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<double> _bwDown = new(), _bwUp = new();
    private string? _bwAdapterName;
    private long _bwPrevRx, _bwPrevTx, _bwFirstRx, _bwFirstTx;
    private DateTime _bwPrevTime;
    private double _bwPeakDown, _bwPeakUp;

    // Colours come from the current theme (AppTheme.cs), so they are looked up each time they are used.
    private static Brush LineBrush => AppTheme.Brush("Accent");
    private static Brush LossBrush => AppTheme.Brush("Bad");
    private static Brush GridBrush => AppTheme.Brush("Border");
    private static Brush LabelBrush => AppTheme.Brush("TextFaint");

    /// <summary>The version from NETFORGE.csproj (&lt;Version&gt;), so the title, About text and report never disagree with it.</summary>
    private static string AppVersion => AppInfo.Version;

    public MainWindow()
    {
        InitializeComponent();
        Title = "NETFORGE " + AppVersion;
        FontFamily = AppFonts.Ui;                 // embedded font (falls back to Segoe UI)
        LogoImage.Source = LoadLogo();
        ApplyWindowSettings();

        AdminStatus.Text = NetOps.IsAdmin() ? "Administrator mode · no UAC prompts" : "Standard mode · UAC prompt on apply";
        // Relaunching an exe that sits in a user-writable folder as administrator would run whatever replaced it
        // with full rights after one UAC click, so the button only shows for a copy in a protected folder.
        AdminButton.Visibility = !NetOps.IsAdmin() && NetOps.CanOfferSelfElevation() ? Visibility.Visible : Visibility.Collapsed;

        RecentList.ItemsSource = _recent;
        foreach (var box in new[] { OverviewOutput, TuneOutput, TcpOutput, DiagOutput, BackupOutput })
            AddOutputTools(box);

        InitializePages();
        RestoreControlsFromSettings();

        PingCanvas.SizeChanged += (_, _) => DrawGraph();
        BwCanvas.SizeChanged += (_, _) => DrawBandwidth();
        _bwTimer.Tick += BwTick;
        _autoTimer.Tick += AutoRefresh_Tick;
        Loaded += async (_, _) =>
        {
            _autoTimer.Start();
            await RefreshAllAsync();
            int keep = Math.Clamp(_settings.KeepBackups, 5, 500);
            _ = Task.Run(() => NetOps.PruneBackups(keep)); // keep only the newest backups
        };
        Closing += (_, _) => { _autoTimer.Stop(); StopLive(); StopTrace(); _bwTimer.Stop(); if (!_skipSaveOnClose) SaveSettings(); };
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
        if (!string.IsNullOrWhiteSpace(_settings.PingHost)) PingHost.Text = _settings.PingHost;

        string savedPing = NetOps.CleanHostInput(_settings.OverviewPingTarget ?? "");
        _pingTarget = NetOps.ValidHost(savedPing) ? savedPing : DefaultPingTarget;
        PingTargetBox.Text = _pingTarget;
        AutoRefresh.IsChecked = _settings.AutoRefresh;
        int secs = Math.Clamp(_settings.RefreshSeconds, 2, 3600);
        _settings.RefreshSeconds = secs;
        _autoTimer.Interval = TimeSpan.FromSeconds(secs);
        HideIps.IsChecked = _settings.HideIps;

        int tab = _settings.SelectedTab;
        NavList.SelectedIndex = tab >= 0 && tab < NavList.Items.Count ? tab : 0;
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
            _settings.TuneAdapter = TuneAdapter.SelectedItem as string ?? _settings.TuneAdapter;
            _settings.MtuAdapter = MtuAdapter.SelectedItem as string ?? _settings.MtuAdapter;
            _settings.OverviewPingTarget = _pingTarget;
            _settings.AutoRefresh = AutoRefresh.IsChecked == true;
            _settings.HideIps = HideIps.IsChecked == true;
            _settings.PingHost = PingHost.Text;
            _settings.Save();
        }
        catch (Exception ex) { AppLog.Error("SaveSettings: " + ex.Message); }
    }

    // ------------------------------------------------------------------ theme

    /// <summary>Applies the dark or light theme to the live window (called when Settings changes it).</summary>
    private void ApplyTheme(bool dark)
    {
        if (dark == AppTheme.IsDark) return;
        AppTheme.Apply(dark);
        ApplyTitleBar(dark);
        DrawGraph();
        DrawBandwidth();
        Topology.InvalidateVisual();
        _ = RefreshAllAsync(quiet: true);   // re-colours the status and latency values
    }

    // ------------------------------------------------------------------ pages (DNS Manager, game region test, Settings)

    /// <summary>
    /// The DNS Manager, the game region card and Settings are separate UserControls with their own view models.
    /// This is all MainWindow does for them: hand over the shared settings and the busy gate, and react to a few events.
    /// </summary>
    private void InitializePages()
    {
        var context = new PageContext
        {
            Settings = _settings,
            RunGuarded = RunGuardedAsync,
            AddRecent = AddRecent,
            NetworkChanged = () => _ = RefreshAllAsync(quiet: true)
        };
        DnsPage.Initialize(context);
        RegionPage.Initialize(context);
        SettingsPage.Initialize(context);

        var settings = SettingsPage.ViewModel!;
        settings.ThemeChanged += ApplyTheme;
        settings.RefreshIntervalChanged += secs => _autoTimer.Interval = TimeSpan.FromSeconds(secs);
        settings.SettingsReset += ApplyResetSettings;
        settings.UninstallStarted += () => _skipSaveOnClose = true;   // the app is about to be removed: do not write settings.json again
    }

    /// <summary>The same "one operation at a time" gate as GuardAsync, for the pages that show their own progress.</summary>
    private async Task<bool> RunGuardedAsync(string action, Func<Task<bool>> work)
    {
        if (_busy)
        {
            MessageBox.Show("Another operation is still running. Please wait for it to finish.", "NETFORGE");
            return false;
        }
        _busy = true;
        Mouse.OverrideCursor = Cursors.Wait;
        AppLog.Info("START " + action);
        bool ok = false;
        try { ok = await work(); }
        finally
        {
            _busy = false;
            Mouse.OverrideCursor = null;
        }
        AppLog.Info((ok ? "DONE  " : "FAIL  ") + action);
        AddRecent(action + (ok ? "  ·  done" : "  ·  failed"));
        return ok;
    }

    /// <summary>After "Reset settings": _settings already holds the defaults, so show them in the live window right away.</summary>
    private void ApplyResetSettings()
    {
        string savedPing = NetOps.CleanHostInput(_settings.OverviewPingTarget ?? "");
        _pingTarget = NetOps.ValidHost(savedPing) ? savedPing : DefaultPingTarget;
        PingTargetBox.Text = _pingTarget;
        AutoRefresh.IsChecked = _settings.AutoRefresh;
        HideIps.IsChecked = _settings.HideIps;
        _autoTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_settings.RefreshSeconds, 2, 3600));
        if (!string.IsNullOrWhiteSpace(_settings.PingHost)) PingHost.Text = _settings.PingHost;
        ApplyTheme(!string.Equals(_settings.Theme, "Light", StringComparison.OrdinalIgnoreCase));
        DnsPage.ReloadFromSettings();
        AddRecent("Settings reset to defaults");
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
            DnsPage.SetAdapters(names, primary?.Name);
            SetItems(TuneAdapter, names, primary?.Name, _settings.TuneAdapter);
            SetItems(MtuAdapter, names, primary?.Name, _settings.MtuAdapter);
            SetItems(BwAdapter, names, primary?.Name, null);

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
        RevealOutput(output);   // the output box sits below the cards: scroll so the result is not left off-screen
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
            RevealOutput(output);
        }
    }

    /// <summary>Scrolls the page so the output box (with its Copy / Save / Clear bar) is in view.</summary>
    private static void RevealOutput(OutputBox output) => ((output.Parent as FrameworkElement) ?? output).BringIntoView();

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

    private void AdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (!NetOps.CanOfferSelfElevation()) return;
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
            output.Text = "No verified backup found yet. A backup is created automatically before every change you make in NETFORGE.\n" +
                          "Backups made by an older NETFORGE, or edited since, are not used here; pick one yourself with \"Restore backup file...\" if you trust it.";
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

        // Find out before asking anything whether this is a file NETFORGE made on this PC and left unchanged.
        BackupTrustState trust;
        try { trust = NetOps.GetBackupTrust(file); }
        catch (Exception ex) { BackupOutput.Text = "ERROR: " + ex.Message; return; }
        if (trust == BackupTrustState.Modified)
        {
            BackupOutput.Text = "ERROR: Restore cancelled: this backup was changed after NETFORGE saved it, so it is not trusted. Nothing was changed.";
            return;
        }
        string warning = trust == BackupTrustState.Unknown
            ? "\n\nWARNING: NETFORGE cannot confirm that it made this file on this PC (it may come from an older version or another PC, or someone may have edited it). " +
              "Restoring applies exactly what the file says, including DNS servers and adapter settings. Only continue if you trust where it came from."
            : "";
        if (!Confirm($"Restore this network configuration?\n\n{file}\n\nIt can change multiple interface settings. A safety backup of the current configuration is created first.{warning}")) return;
        bool allowUnverified = trust == BackupTrustState.Unknown;
        await RunAsync("Restore backup", BackupOutput, () => NetOps.RestoreBackup(file, allowUnverified));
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
        string tooBig = NetAnalysis.MtuWarning(mtu, _lastMtu?.PathMtu) ?? "";   // from the last "Find path MTU" run, if any
        if (!Confirm(tooBig + $"Back up the current configuration and set the IPv4 MTU to {mtu} for '{adapter}'? An incorrect MTU can break connectivity.")) return;
        await RunAsync("Set MTU " + mtu, TcpOutput, () => NetOps.SetMtu(adapter, mtu));
    }

    // ------------------------------------------------------------------ diagnostics

    private Task PingHostAsync(string host) =>
        GuardAsync("Ping " + host, DiagOutput, async () =>
        {
            DiagOutput.Clear();
            await NetOps.PingAsync(host, line => AppendLine(DiagOutput, line));
        });

    private async void Ping_Click(object sender, RoutedEventArgs e) => await PingHostAsync(NetOps.CleanHostInput(PingHost.Text));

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

    // ------------------------------------------------------------------ 1.3.0: diagnose wizard

    private async void Diagnose_Click(object sender, RoutedEventArgs e) =>
        await GuardAsync("Diagnose connection", DiagOutput, async () => await DiagnoseBodyAsync(DiagOutput, clear: true));

    /// <summary>Runs the wizard into an output box and keeps the result for the health report.</summary>
    private async Task DiagnoseBodyAsync(OutputBox box, bool clear)
    {
        if (clear) box.Clear();
        void Log(string s) => AppendLine(box, s);
        Log("Checking each link of your connection: adapter, router, internet, DNS, websites (about 10 seconds)...");
        Log("");
        var steps = NetAnalysis.Normalize(await Troubleshoot.DiagnoseAsync(Log));
        var verdict = NetAnalysis.Evaluate(steps);
        _lastSteps = steps;
        _lastVerdict = verdict;

        Log("");
        Log("@@HEAD|CONNECTION CHECK");
        foreach (var s in steps)
        {
            string tag = s.State switch { StepState.Ok => "OK", StepState.Warn => "NOTE", StepState.Fail => "FAIL", _ => "SKIP" };
            Log($"{tag}: {s.Title}  ·  {s.Detail}");
        }
        Log("");
        Log("@@HEAD|" + (verdict.BrokenKey != null ? "WHERE IT BREAKS" : "RESULT"));
        Log(verdict.Headline);
        Log(verdict.Advice);
    }

    // ------------------------------------------------------------------ 1.3.0: traceroute

    private async void Trace_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)   // another job (maybe a running trace) owns the Stop button and the output box
        {
            MessageBox.Show("Another operation is still running. Please wait for it to finish.", "NETFORGE");
            return;
        }
        string host = NetOps.CleanHostInput(PingHost.Text);
        if (!NetOps.ValidHost(host)) { DiagOutput.Text = "Enter a valid hostname or IP address."; return; }
        PingHost.Text = host;

        var cts = new CancellationTokenSource();
        _traceCts = cts;
        TraceStopButton.IsEnabled = true;
        try
        {
            await GuardAsync("Traceroute " + host, DiagOutput, async () =>
            {
                DiagOutput.Clear();
                void Log(string s) => AppendLine(DiagOutput, s);
                Log($"Tracing the route to {host}: up to 30 routers, 3 probes each (about 15 to 60 seconds). Press Stop trace to end early.");
                Log("");
                Log("@@HEAD|ROUTE · one row per router on the way");
                Log("Legend: green = under 40 ms · amber = under 100 ms · red = slower · * * * = that router does not answer probes (common, not a fault)");

                TraceResult result;
                try { result = await Troubleshoot.TracerouteAsync(host, hop => Log(HopRow(hop)), cts.Token); }
                catch (OperationCanceledException) { Log(""); Log("Stopped."); return; }

                _lastTrace = result;
                Log("");
                if (result.Reached)
                    Log($"Reached {result.Host} ({result.Address}) in {result.Hops.Count} hops, {result.Hops[^1].MedianMs:0} ms.");
                else
                    Log($"NOTE: The trace ended at hop {result.Hops.Count} without reaching {result.Host}. The target may ignore ping, or a router on the path drops the probes.");

                var jump = NetAnalysis.BiggestJump(result.Hops);
                if (jump is { } j)
                {
                    // BiggestJump skips silent hops, so name the previous hop that actually answered.
                    int before = result.Hops.Where(x => x.MedianMs.HasValue && x.Ttl < j.Ttl).Select(x => x.Ttl).DefaultIfEmpty(j.Ttl - 1).Max();
                    Log($"NOTE: Latency jumps by about {j.JumpMs:0} ms at hop {j.Ttl} and stays high to the end, so the slowdown starts between hop {before} and hop {j.Ttl}.");
                }
                else if (result.Reached)
                    Log("No lasting jump in latency along the path.");
                Log("");
                Log("Note: one slow router in the middle that recovers further on is normally a router giving ping low priority, not a real slowdown.");
            });
        }
        finally
        {
            TraceStopButton.IsEnabled = false;
            _traceCts = null;
            cts.Dispose();
        }
    }

    private void TraceStop_Click(object sender, RoutedEventArgs e) => StopTrace();

    private void StopTrace()
    {
        try { _traceCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>One traceroute hop as an output-box ranking row (rank "01" so it never gets the "best" star).</summary>
    private static string HopRow(TraceHop h)
    {
        string rank = h.Ttl.ToString("00");
        if (h.MedianMs is not double ms) return $"@@ROW|{rank}|* * *|—|no reply to probes|0|warn";
        string main = ms < 1 ? "<1 ms" : $"{ms:0} ms";
        string state = ms <= 40 ? "ok" : ms <= 100 ? "warn" : "bad";
        int score = (int)Math.Clamp(ms / 2.0, 5, 100);   // the bar grows with the delay
        string extra = h.Replies == h.Sent ? "all probes replied" : $"{h.Replies}/{h.Sent} probes replied";
        return $"@@ROW|{rank}|{h.Address ?? "?"}|{main}|{extra}|{score}|{state}";
    }

    // ------------------------------------------------------------------ 1.3.0: path MTU

    private async void FindMtu_Click(object sender, RoutedEventArgs e)
    {
        string host = NetOps.CleanHostInput(MtuProbeHost.Text);
        if (!NetOps.ValidHost(host)) { TcpOutput.Text = "Enter a valid hostname or IP address."; return; }
        MtuProbeHost.Text = host;
        string? adapter = MtuAdapter.SelectedItem as string;

        await GuardAsync("Find path MTU", TcpOutput, async () =>
        {
            TcpOutput.Clear();
            AppendLine(TcpOutput, $"Measuring the largest packet that reaches {host} without being split (about 10 to 30 seconds)...");
            var r = await Troubleshoot.FindPathMtuAsync(host, adapter);
            AppendLine(TcpOutput, "");
            if (r.PathMtu is not int mtu)
            {
                AppendLine(TcpOutput, $"FAIL: {host} ({r.Address}) did not answer ping, so the path MTU cannot be measured. Try another target, such as 1.1.1.1.");
                return;
            }
            _lastMtu = r;
            AppendLine(TcpOutput, $"OK: Path MTU to {host} is {mtu} bytes");
            AppendLine(TcpOutput, $"Target address: {r.Address}");
            if (r.AdapterMtu is int cur) AppendLine(TcpOutput, $"Adapter MTU now: {cur}" + (adapter != null ? $" ({adapter})" : ""));
            AppendLine(TcpOutput, "");
            AppendLine(TcpOutput, NetAnalysis.MtuAdvice(mtu, r.AdapterMtu));
            if (mtu < 1500 && (r.AdapterMtu == null || r.AdapterMtu > mtu))
            {
                MtuValue.Text = mtu.ToString();
                AppendLine(TcpOutput, $"The MTU box above now holds {mtu}. Review it, then press Apply MTU only if you want to use it.");
            }
            AppendLine(TcpOutput, "");
            AppendLine(TcpOutput, "Note: this measures the path to one target using ping. Other destinations can differ, and a target that blocks ping cannot be measured.");
        });
    }

    // ------------------------------------------------------------------ 1.3.0: bandwidth monitor

    private void BwStart_Click(object sender, RoutedEventArgs e)
    {
        if (_bwTimer.IsEnabled) return;
        if (BwAdapter.SelectedItem is not string name) { DiagOutput.Text = "Select a network adapter first."; return; }
        var first = Troubleshoot.ReadBytes(name);
        if (first == null) { DiagOutput.Text = $"Could not read the traffic counters of '{name}'."; return; }

        var (rx, tx) = first.Value;
        _bwAdapterName = name;
        _bwPrevRx = _bwFirstRx = rx;
        _bwPrevTx = _bwFirstTx = tx;
        _bwPrevTime = DateTime.UtcNow;
        _bwDown.Clear();
        _bwUp.Clear();
        _bwPeakDown = _bwPeakUp = 0;
        BwStartButton.IsEnabled = false;
        BwStopButton.IsEnabled = true;
        BwAdapter.IsEnabled = false;
        BwStats.Text = $"Watching {name}: waiting for the first second…";
        DrawBandwidth();
        _bwTimer.Start();
        AppLog.Info("START bandwidth monitor " + name);
    }

    private void BwStop_Click(object sender, RoutedEventArgs e) => StopBandwidth();

    private void StopBandwidth()
    {
        if (!_bwTimer.IsEnabled) return;
        _bwTimer.Stop();
        BwStartButton.IsEnabled = true;
        BwStopButton.IsEnabled = false;
        BwAdapter.IsEnabled = true;
        BwStats.Text = "Stopped. " + BwStats.Text;
    }

    private void BwTick(object? sender, EventArgs e)
    {
        if (_bwAdapterName == null) return;
        var now = Troubleshoot.ReadBytes(_bwAdapterName);
        if (now == null) { BwStats.Text = $"Could not read '{_bwAdapterName}'. Is it still connected?"; return; }

        var (rx, tx) = now.Value;
        var t = DateTime.UtcNow;
        double secs = (t - _bwPrevTime).TotalSeconds;
        double down = NetAnalysis.BitsPerSecond(_bwPrevRx, rx, secs);
        double up = NetAnalysis.BitsPerSecond(_bwPrevTx, tx, secs);
        _bwPrevRx = rx;
        _bwPrevTx = tx;
        _bwPrevTime = t;

        _bwDown.Add(down);
        _bwUp.Add(up);
        if (_bwDown.Count > MaxBwSamples) { _bwDown.RemoveAt(0); _bwUp.RemoveAt(0); }
        _bwPeakDown = Math.Max(_bwPeakDown, down);
        _bwPeakUp = Math.Max(_bwPeakUp, up);

        BwStats.Text = $"↓ {NetAnalysis.FormatBits(down)}   ↑ {NetAnalysis.FormatBits(up)}   " +
                       $"Peak ↓ {NetAnalysis.FormatBits(_bwPeakDown)} ↑ {NetAnalysis.FormatBits(_bwPeakUp)}   " +
                       $"Since start ↓ {NetAnalysis.FormatBytes(Math.Max(0, rx - _bwFirstRx))} ↑ {NetAnalysis.FormatBytes(Math.Max(0, tx - _bwFirstTx))}";
        if (BwCanvas.IsVisible) DrawBandwidth();   // nothing to draw while another page is showing
    }

    private void DrawBandwidth()
    {
        double w = BwCanvas.ActualWidth, h = BwCanvas.ActualHeight;
        if (w < 40 || h < 40) return;
        BwCanvas.Children.Clear();

        double top = Math.Max(_bwDown.Count > 0 ? _bwDown.Max() : 0, _bwUp.Count > 0 ? _bwUp.Max() : 0);
        double max = Math.Max(1e6, top * 1.25);   // never scale below 1 Mbps, so idle noise does not fill the graph

        for (int i = 1; i <= 3; i++)
        {
            double y = h - (h - 6) * i / 4.0 - 3;
            BwCanvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = GridBrush, StrokeThickness = 1 });
            var label = new TextBlock { Text = NetAnalysis.FormatBits(max * i / 4.0), Foreground = LabelBrush, FontSize = 10 };
            Canvas.SetLeft(label, 4);
            Canvas.SetTop(label, y - 14);
            BwCanvas.Children.Add(label);
        }

        void Series(List<double> data, Brush brush)
        {
            int n = data.Count;
            if (n < 2) return;
            double step = (w - 12) / (MaxBwSamples - 1);
            var points = new PointCollection();
            for (int i = 0; i < n; i++)
                points.Add(new Point(w - 6 - (n - 1 - i) * step, h - 3 - Math.Min(data[i], max) / max * (h - 6)));
            BwCanvas.Children.Add(new Polyline { Points = points, Stroke = brush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
        }
        Series(_bwDown, LineBrush);
        Series(_bwUp, AppTheme.Brush("Good"));
    }

    // ------------------------------------------------------------------ 1.3.0: health report

    private async void HealthReport_Click(object sender, RoutedEventArgs e)
    {
        bool fromOverview = ReferenceEquals(MainTabs.SelectedItem, MainTabs.Items[0]);
        OutputBox output = fromOverview ? OverviewOutput : DiagOutput;

        // Ask where to save first, so a cancelled dialog does not waste the connection check.
        var dialog = new SaveFileDialog
        {
            Title = "Save network health report",
            Filter = "HTML report (*.html)|*.html",
            FileName = $"netforge_health_{DateTime.Now:yyyyMMdd_HHmmss}",
            AddExtension = true
        };
        if (dialog.ShowDialog() != true) return;
        string file = dialog.FileName;

        await GuardAsync("Network health report", output, async () =>
        {
            output.Clear();
            await DiagnoseBodyAsync(output, clear: false);

            bool mask = HideIps.IsChecked == true;   // the Overview "Hide IP details" switch also covers the report
            var steps = _lastSteps!.Select(s => mask ? s with { Detail = MaskText(s.Detail) } : s).ToList();
            string html = NetAnalysis.BuildHealthReportHtml(
                AppVersion,
                Environment.MachineName, DateTime.Now, _lastVerdict!, steps, BuildReportSections(mask));
            await Task.Run(() => File.WriteAllText(file, html, Encoding.UTF8));

            AppendLine(output, "");
            AppendLine(output, "OK: Report saved: " + file);
            try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
            catch (Exception ex) { AppendLine(output, "NOTE: Could not open the report automatically: " + ex.Message); }
        });
    }

    /// <summary>Everything this session has measured, as plain-text sections. A section is left out when it was never run.</summary>
    private List<ReportSection> BuildReportSections(bool mask)
    {
        string M(string s) => mask ? MaskText(s) : s;
        var sections = new List<ReportSection>
        {
            new("Overview", new[]
            {
                $"Status: {StatusValue.Text}",
                $"Ping to {M(_pingTarget)}: {LatencyValue.Text}",
                $"DNS latency: {DnsLatencyValue.Text} ({M(DnsLatencyServer.Text)})"
            })
        };

        var adapters = new List<string>();
        foreach (var d in _lastDetails)
        {
            adapters.Add(d.Name + (d.IsPrimary ? "  (carries your internet)" : "") + (d.IsVirtual ? "  (virtual / VPN)" : ""));
            adapters.Add("  " + d.Subtitle);
            adapters.Add($"  IPv4 {M(d.Ip)}   Gateway {M(d.Gateway)}   Speed {d.Speed}");
            adapters.Add($"  DNS IPv4: {M(d.Dns4)}   DNS IPv6: {M(d.Dns6)}");
        }
        sections.Add(new("Connected adapters", adapters));

        if (_lastTrace is { } tr)
        {
            var lines = new List<string>
            {
                M($"Target: {tr.Host} ({tr.Address})"),
                tr.Reached ? $"Reached in {tr.Hops.Count} hops" : "Did not reach the target"
            };
            foreach (var h in tr.Hops)
            {
                string time = h.MedianMs is double ms ? (ms < 1 ? "<1 ms" : $"{ms:0} ms") : "no reply";
                lines.Add(M($"{h.Ttl,2}  {h.Address ?? "*",-16} {time,-9} {h.Replies}/{h.Sent}"));
            }
            if (NetAnalysis.BiggestJump(tr.Hops) is { } j)
                lines.Add($"Latency jumps by about {j.JumpMs:0} ms at hop {j.Ttl} and stays high to the end.");
            sections.Add(new("Traceroute (last run)", lines));
        }

        if (_lastMtu is { PathMtu: int pm } pr)
        {
            var lines = new List<string> { M($"Target: {pr.Host} ({pr.Address})"), $"Path MTU: {pm} bytes" };
            if (pr.AdapterMtu is int am) lines.Add($"Adapter MTU at the time: {am}");
            lines.Add(NetAnalysis.MtuAdvice(pm, pr.AdapterMtu));
            sections.Add(new("Path MTU (last run)", lines));
        }

        if (_samples.Count > 0 && _liveSent > 0) sections.Add(new("Live ping (last run)", new[] { M(LiveStats.Text) }));
        if (_bwDown.Count > 0) sections.Add(new("Bandwidth monitor (last run)", new[] { $"Adapter: {_bwAdapterName}", BwStats.Text.Replace("Stopped. ", "") }));
        if (DnsPage.LastRankLines.Count > 0) sections.Add(new("DNS speed ranking (last run)", DnsPage.LastRankLines.Select(M).ToList()));
        if (RegionPage.LastRankLines.Count > 0) sections.Add(new("Game region ranking (last run)", RegionPage.LastRankLines));
        return sections;
    }

    // live ping ----------------------------------------------------------

    private async void LiveStart_Click(object sender, RoutedEventArgs e)
    {
        if (_liveCts != null) return;
        string host = NetOps.CleanHostInput(PingHost.Text);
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

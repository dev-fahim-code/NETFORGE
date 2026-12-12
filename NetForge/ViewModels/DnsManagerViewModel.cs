using System.Collections.ObjectModel;

namespace NETFORGE;

/// <summary>One entry of the Provider dropdown. <see cref="IsActive"/> marks the one this PC is using right now.</summary>
public sealed class ProviderOption : ObservableObject
{
    private bool _isActive;

    public ProviderOption(string key, string bestFor, string tooltip)
    {
        Key = key;
        BestForText = "·  Best for " + bestFor;
        Tooltip = tooltip;
    }

    public string Key { get; }
    public string BestForText { get; }
    public string Tooltip { get; }

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }
}

/// <summary>
/// The DNS Manager page: shows which DNS servers the selected adapter uses right now, applies a built-in provider or
/// your own servers, and finds the fastest one. Every change still goes through NetOps.ApplyDns, which makes the
/// backup first and works with "Undo last change" exactly as before.
/// </summary>
public sealed class DnsManagerViewModel : ObservableObject
{
    private readonly PageContext _ctx;
    private readonly AppSettings _settings;
    private bool _loadingAdapters;
    private int _detectGeneration;

    private string? _adapter;
    private ProviderOption? _provider;
    private bool _useDoh, _canUseDoh, _testIpv6;
    private string _providerNote = "", _dohTip = "", _extraServers;
    private string _customPrimary, _customSecondary, _customPrimary6, _customSecondary6;
    private string _customStatus = "", _customStatusKind = "";
    private bool _isCustomActive;
    private string _activeTitle = "Reading…", _activeNote = "", _activeV4 = "", _activeV6 = "", _activeAdapterLabel = "";

    public DnsManagerViewModel(PageContext ctx)
    {
        _ctx = ctx;
        _settings = ctx.Settings;
        Operation = new OperationViewModel(ctx.RunGuarded, "dns");

        Providers.Add(new ProviderOption(NetOps.AutomaticKey, "your router's own DNS (default)",
            "Uses the DNS servers your router or internet provider hands out."));
        foreach (var p in NetOps.Providers)
            Providers.Add(new ProviderOption(p.Key, p.BestFor, p.Note));

        _provider = Providers.FirstOrDefault(p => p.Key == _settings.DnsProvider) ?? Providers[0];
        _useDoh = _settings.UseDoh && NetOps.SupportsDoh();
        _testIpv6 = _settings.TestIpv6;
        _extraServers = _settings.ExtraDnsServers ?? "";
        _customPrimary = _settings.CustomPrimary ?? "";
        _customSecondary = _settings.CustomSecondary ?? "";
        _customPrimary6 = _settings.CustomPrimary6 ?? "";
        _customSecondary6 = _settings.CustomSecondary6 ?? "";
        UpdateProviderInfo();

        RefreshActiveCommand = new RelayCommand(RefreshActiveAsync);
        ApplyProviderCommand = new RelayCommand(ApplyProviderAsync);
        RestoreAutoCommand = new RelayCommand(RestoreAutomaticAsync);
        ShowCurrentCommand = new RelayCommand(ShowCurrentAsync);
        ApplyCustomCommand = new RelayCommand(ApplyCustomAsync);
        SaveCustomCommand = new RelayCommand(SaveCustom);
        ClearCustomCommand = new RelayCommand(ClearCustom);
        FindFastestCommand = new RelayCommand(FindFastestAsync);
    }

    public OperationViewModel Operation { get; }
    public ObservableCollection<string> Adapters { get; } = new();
    public ObservableCollection<ProviderOption> Providers { get; } = new();

    public RelayCommand RefreshActiveCommand { get; }
    public RelayCommand ApplyProviderCommand { get; }
    public RelayCommand RestoreAutoCommand { get; }
    public RelayCommand ShowCurrentCommand { get; }
    public RelayCommand ApplyCustomCommand { get; }
    public RelayCommand SaveCustomCommand { get; }
    public RelayCommand ClearCustomCommand { get; }
    public RelayCommand FindFastestCommand { get; }

    /// <summary>The last speed ranking as plain lines, kept for the health report.</summary>
    public IReadOnlyList<string> LastRankLines { get; private set; } = Array.Empty<string>();

    // ------------------------------------------------------------------ adapters

    public string? SelectedAdapter
    {
        get => _adapter;
        set
        {
            if (value == null && _loadingAdapters) return;   // the list is being rebuilt; the real choice is set afterwards
            if (!Set(ref _adapter, value)) return;
            if (value != null) { _settings.DnsAdapter = value; _settings.Save(); }
            _ = RefreshActiveAsync();
        }
    }

    /// <summary>Called by MainWindow after every network read. Keeps the current choice when the list did not change.</summary>
    public void SetAdapters(IReadOnlyList<string> names, string? primary)
    {
        if (Adapters.SequenceEqual(names)) return;   // unchanged: keep the selection and fire nothing

        string? prior = _adapter;
        _loadingAdapters = true;
        try
        {
            Adapters.Clear();
            foreach (string n in names) Adapters.Add(n);
        }
        finally { _loadingAdapters = false; }

        string? pick = prior != null && names.Contains(prior) ? prior
            : _settings.DnsAdapter != null && names.Contains(_settings.DnsAdapter) ? _settings.DnsAdapter
            : primary != null && names.Contains(primary) ? primary
            : names.Count > 0 ? names[0] : null;

        _adapter = pick;
        OnPropertyChanged(nameof(SelectedAdapter));   // pushes the choice back into the dropdown
        _ = RefreshActiveAsync();
    }

    /// <summary>Called by MainWindow after "Reset settings", so the page shows the defaults.</summary>
    public void ReloadFromSettings()
    {
        _provider = Providers.FirstOrDefault(p => p.Key == _settings.DnsProvider) ?? Providers[0];
        _useDoh = _settings.UseDoh && NetOps.SupportsDoh();
        _testIpv6 = _settings.TestIpv6;
        _extraServers = _settings.ExtraDnsServers ?? "";
        _customPrimary = _settings.CustomPrimary ?? "";
        _customSecondary = _settings.CustomSecondary ?? "";
        _customPrimary6 = _settings.CustomPrimary6 ?? "";
        _customSecondary6 = _settings.CustomSecondary6 ?? "";
        SetCustomStatus("", "");
        UpdateProviderInfo();
        OnPropertyChanged(string.Empty);   // every bound property
    }

    // ------------------------------------------------------------------ the active DNS (detected)

    public string ActiveTitle { get => _activeTitle; private set => Set(ref _activeTitle, value); }
    public string ActiveNote { get => _activeNote; private set => Set(ref _activeNote, value); }
    public string ActiveV4Line { get => _activeV4; private set => Set(ref _activeV4, value); }
    public string ActiveV6Line { get => _activeV6; private set => Set(ref _activeV6, value); }
    public string ActiveAdapterLabel { get => _activeAdapterLabel; private set => Set(ref _activeAdapterLabel, value); }

    /// <summary>True when the servers in use are typed in by hand and are not one of the built-in providers.</summary>
    public bool IsCustomActive { get => _isCustomActive; private set => Set(ref _isCustomActive, value); }

    /// <summary>Reads the DNS servers the selected adapter uses right now and highlights the matching provider.</summary>
    public async Task RefreshActiveAsync()
    {
        string? adapter = _adapter;
        int generation = ++_detectGeneration;
        if (adapter == null) { ShowActive(null, null); return; }

        ActiveDnsInfo? info = null;
        try { info = await Task.Run(() => NetOps.DetectDns(adapter)); }
        catch (Exception ex) { AppLog.Error("Detect DNS: " + ex.Message); }
        if (generation != _detectGeneration) return;   // another adapter was picked meanwhile
        ShowActive(adapter, info);
    }

    private void ShowActive(string? adapter, ActiveDnsInfo? info)
    {
        ActiveAdapterLabel = adapter == null ? "" : "on " + adapter;
        if (info == null)
        {
            ActiveTitle = adapter == null ? "No adapter selected" : "Could not read the DNS settings";
            ActiveNote = adapter == null ? "Choose a network adapter below." : "Press Refresh to try again.";
            ActiveV4Line = "";
            ActiveV6Line = "";
            MarkActive(null, false);
            return;
        }

        string? preset = DnsMatch.FindProvider(info.V4, info.V6,
            NetOps.Providers.Select(p => new DnsPresetAddresses(p.Key, p.V4, p.V6)));
        bool hasServers = info.V4.Length > 0 || info.V6.Length > 0;

        // One highlighted entry: "Automatic" when the router hands the servers out (even if they happen to be a public
        // provider's), else the matching built-in provider, else none (then the Custom DNS card is highlighted).
        string? activeKey = info.StaticV4 == false && info.V4.Length > 0 ? NetOps.AutomaticKey : preset;

        if (!hasServers)
        {
            ActiveTitle = "No DNS servers found";
            ActiveNote = "This adapter is not connected, or it has no DNS servers.";
        }
        else if (activeKey == NetOps.AutomaticKey)
        {
            ActiveTitle = "Automatic (DHCP)";
            ActiveNote = preset != null
                ? $"Your router hands out DNS servers, and they currently belong to {preset}."
                : "Your router or internet provider hands out the DNS servers.";
        }
        else if (preset != null)
        {
            ActiveTitle = preset;
            ActiveNote = info.StaticV4 == true ? "Set by hand (for example with NETFORGE)." : "Built-in provider.";
        }
        else
        {
            ActiveTitle = "Custom servers";
            ActiveNote = "These servers are not in the built-in list.";
        }

        ActiveV4Line = "IPv4:  " + (info.V4.Length > 0 ? string.Join(", ", info.V4) : "none")
                       + Source(info.StaticV4, info.V4.Length > 0);
        ActiveV6Line = "IPv6:  " + (info.V6.Length > 0 ? string.Join(", ", info.V6) : "none")
                       + Source(info.StaticV6, info.V6.Length > 0);
        MarkActive(activeKey, hasServers && activeKey == null);
    }

    private static string Source(bool? manual, bool any) =>
        !any || manual == null ? "" : manual == true ? "   (set by hand)" : "   (from your router)";

    private void MarkActive(string? key, bool custom)
    {
        foreach (var p in Providers) p.IsActive = key != null && p.Key == key;
        IsCustomActive = custom;
    }

    // ------------------------------------------------------------------ built-in providers

    public ProviderOption? SelectedProvider
    {
        get => _provider;
        set
        {
            if (value == null || !Set(ref _provider, value)) return;
            UpdateProviderInfo();
            PersistPreferences();
        }
    }

    public string ProviderNote { get => _providerNote; private set => Set(ref _providerNote, value); }
    public bool CanUseDoh { get => _canUseDoh; private set => Set(ref _canUseDoh, value); }
    public string DohTip { get => _dohTip; private set => Set(ref _dohTip, value); }

    public bool UseDoh
    {
        get => _useDoh;
        set
        {
            if (!Set(ref _useDoh, value)) return;
            PersistPreferences();
        }
    }

    private void UpdateProviderInfo()
    {
        string key = _provider?.Key ?? NetOps.AutomaticKey;
        var info = NetOps.GetProvider(key);
        bool win11 = NetOps.SupportsDoh();
        bool usable = win11 && info?.DohTemplate != null;
        CanUseDoh = usable;
        if (!usable && _useDoh)
        {
            _useDoh = false;
            OnPropertyChanged(nameof(UseDoh));
        }
        DohTip = !win11 ? "Encrypted DNS (DoH) needs Windows 11."
            : info == null ? "Encrypted DNS (DoH) works with the built-in providers, not with Automatic."
            : info.DohTemplate == null ? info.Key + " has no free encrypted-DNS address, so it can only be used as normal DNS."
            : "Also switch on encrypted DNS (DoH) for this provider.";
        ProviderNote = key == NetOps.AutomaticKey
            ? "Uses whatever DNS servers your router or internet provider hands out (DHCP)."
            : info == null ? ""
            : info.Note + "\nIPv4: " + string.Join(", ", info.V4) + "     IPv6: " + (info.V6.Length > 0 ? string.Join(", ", info.V6) : "none");
    }

    private async Task ApplyProviderAsync()
    {
        if (RequireAdapter() is not string adapter) return;
        string key = _provider?.Key ?? NetOps.AutomaticKey;
        DnsPlan plan;
        try { plan = NetOps.PlanDns(key, "", "", _useDoh); }
        catch (Exception ex) { Operation.ShowMessage(Dialogs.Describe(ex)); return; }

        if (!Dialogs.Confirm($"Apply {plan.Label} DNS to '{adapter}'? A backup is created first. Your network may briefly reconnect.")) return;
        await ApplyPlanAsync(adapter, plan);
    }

    private async Task RestoreAutomaticAsync()
    {
        if (RequireAdapter() is not string adapter) return;
        if (!Dialogs.Confirm($"Restore automatic (DHCP) DNS for '{adapter}'? A backup is created first.")) return;
        await ApplyPlanAsync(adapter, NetOps.PlanDns(NetOps.AutomaticKey, "", ""), "Restore automatic DNS");
    }

    private async Task ShowCurrentAsync()
    {
        if (RequireAdapter() is not string adapter) return;
        await Operation.RunAsync("Show DNS", async () =>
        {
            Operation.Busy("Reading the DNS settings…");
            string text = await Task.Run(() => NetOps.ShowDns(adapter));
            // Read-only PowerShell queries report failures as text starting with "ERROR:" instead of throwing.
            if (text.StartsWith("ERROR:", StringComparison.Ordinal))
                throw new InvalidOperationException(text.Substring(6).Trim());
            Operation.Result(text);
        });
    }

    /// <summary>Applies a plan (backup first, inside NetOps.ApplyDns). Returns true when it worked.</summary>
    private async Task<bool> ApplyPlanAsync(string adapter, DnsPlan plan, string? action = null, bool clear = true)
    {
        bool ok = await Operation.RunAsync(action ?? "Apply DNS " + plan.Label, async () =>
        {
            Operation.Busy($"Applying {plan.Label} to {adapter}…");
            Operation.Detail("A backup is saved first. If a UAC prompt appears, approve it.");
            if (!clear) Operation.Result("");
            Operation.Result("@@HEAD|APPLYING " + plan.Label + " DNS TO " + adapter);
            string result = await Task.Run(() => NetOps.ApplyDns(adapter, plan));
            Operation.Result(result);
        }, clear);
        _ctx.NetworkChanged();           // the Overview re-reads the network
        await RefreshActiveAsync();      // and so does the "active DNS" card
        return ok;
    }

    // ------------------------------------------------------------------ custom DNS (always visible)

    public string CustomPrimary { get => _customPrimary; set => Set(ref _customPrimary, value ?? ""); }
    public string CustomSecondary { get => _customSecondary; set => Set(ref _customSecondary, value ?? ""); }
    public string CustomPrimary6 { get => _customPrimary6; set => Set(ref _customPrimary6, value ?? ""); }
    public string CustomSecondary6 { get => _customSecondary6; set => Set(ref _customSecondary6, value ?? ""); }

    public string CustomStatus { get => _customStatus; private set => Set(ref _customStatus, value); }

    /// <summary>"error", "ok" or "" (neutral); the XAML colours the status text from it.</summary>
    public string CustomStatusKind { get => _customStatusKind; private set => Set(ref _customStatusKind, value); }

    private void SetCustomStatus(string text, string kind)
    {
        CustomStatus = text;
        CustomStatusKind = kind;
    }

    /// <summary>Checks the four boxes without touching Windows. Shows the reason in the status line when they are not valid.</summary>
    private DnsPlan? PlanCustom()
    {
        try
        {
            var plan = NetOps.PlanDns(NetOps.CustomKey, _customPrimary, _customSecondary, false, _customPrimary6, _customSecondary6);
            SetCustomStatus("", "");
            return plan;
        }
        catch (Exception ex)
        {
            SetCustomStatus(ex.Message, "error");
            return null;
        }
    }

    private void StoreCustom(string primary, string secondary, string primary6, string secondary6)
    {
        _settings.CustomPrimary = primary.Trim();
        _settings.CustomSecondary = secondary.Trim();
        _settings.CustomPrimary6 = primary6.Trim();
        _settings.CustomSecondary6 = secondary6.Trim();
        _settings.Save();
    }

    private async Task ApplyCustomAsync()
    {
        if (RequireAdapter() is not string adapter) return;
        var plan = PlanCustom();
        if (plan == null) return;

        string servers = string.Join(", ", plan.V4.Concat(plan.V6));
        if (!Dialogs.Confirm($"Apply these custom DNS servers to '{adapter}'?\n\n{servers}\n\nA backup is created first. Your network may briefly reconnect.")) return;

        if (await ApplyPlanAsync(adapter, plan, "Apply custom DNS"))
        {
            StoreCustom(_customPrimary, _customSecondary, _customPrimary6, _customSecondary6);   // applied fine: remember them
            SetCustomStatus("Applied and saved.", "ok");
        }
    }

    private void SaveCustom()
    {
        if (PlanCustom() == null) return;
        StoreCustom(_customPrimary, _customSecondary, _customPrimary6, _customSecondary6);
        SetCustomStatus("Saved. These servers will be here the next time you open NETFORGE.", "ok");
    }

    private void ClearCustom()
    {
        CustomPrimary = CustomSecondary = CustomPrimary6 = CustomSecondary6 = "";
        StoreCustom("", "", "", "");
        SetCustomStatus("Cleared, including the saved copy.", "");
    }

    // ------------------------------------------------------------------ find the fastest DNS

    public string ExtraServers
    {
        get => _extraServers;
        set
        {
            if (!Set(ref _extraServers, value ?? "")) return;
            PersistPreferences();
        }
    }

    public bool TestIpv6
    {
        get => _testIpv6;
        set
        {
            if (!Set(ref _testIpv6, value)) return;
            PersistPreferences();
        }
    }

    private async Task FindFastestAsync()
    {
        string? adapter = _adapter;
        string extraText = _extraServers;
        bool testV6 = _testIpv6;
        bool wantDoh = _useDoh;
        string? autoPick = null;   // set when a built-in provider wins
        double autoMs = 0;

        await Operation.RunAsync("Find fastest DNS", async () =>
        {
            void Result(string s) => Operation.Result(s);

            Operation.Busy("Preparing the server list…");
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
                else Result($"Ignored '{part}': not a valid IPv4 or IPv6 address.");
            }
            if (testV6) servers.AddRange(NetOps.PresetServersV6());

            Operation.Detail($"Testing {servers.Count} DNS servers: 24 real lookups + 3 pings each (up to about {servers.Count * 4} seconds).");
            var results = await NetOps.BenchmarkDnsAsync(servers, Operation.Detail,
                progress: (done, total, name) =>
                    Operation.Report(done, total, name.Length > 0 ? "Testing " + name : "Ranking the results"));

            var ranked = results
                .OrderBy(r => r.Sent == 0 || (double)r.Ok / r.Sent < 0.9)   // unreliable servers last
                .ThenBy(r => r.Ok == 0 ? double.MaxValue : r.MedianMs)
                .ToList();
            LastRankLines = ranked.Select((r, i) => RankLine(i, r)).ToList();   // kept for the health report

            Result("@@HEAD|DNS RANKING · fastest first (real lookup time)");
            Result("Legend: ★ best · green = fast · amber = okay · red = slow or failed");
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
                Result($"@@ROW|{i + 1}|{r.Name}|{lookup}|ping {ping} · passed {success}|{score}|{state}");
            }
            if (ranked.Any(r => r.Name.EndsWith("(IPv6)") && r.Ok == 0))
                Result("(IPv6 servers with 'no reply' are normal if your internet connection has no IPv6.)");

            // Only IPv4 servers can be applied by this page, so the winner is picked from those.
            // A provider that blocks ads or adult sites is never selected automatically: that should be your choice.
            static bool Neutral(DnsBenchResult r) => (NetOps.GetProvider(r.Name)?.Filter ?? DnsFilter.None) <= DnsFilter.Malware;
            var fastestOverall = ranked.FirstOrDefault(r => !r.Name.EndsWith("(IPv6)") && r.Ok > 0);
            var best = ranked.FirstOrDefault(r => !r.Name.EndsWith("(IPv6)") && r.Ok > 0 && Neutral(r));
            Result("");
            if (best == null)
            {
                Result("No DNS server answered. Check your internet connection, firewall or VPN, then try again.");
                return;
            }

            Result($"Fastest: {best.Name} ({best.MedianMs:0.0} ms per lookup).");
            if (fastestOverall != null && fastestOverall != best)
                Result($"Fastest overall was {fastestOverall.Name} ({fastestOverall.MedianMs:0.0} ms), but it blocks ads or adult sites, so it was not selected for you. Pick it yourself if you want that filtering.");

            if (best.Name == "Your current DNS")
            {
                Result("Your current DNS is already the fastest, so no change is needed.");
            }
            else if (best.Name.StartsWith("Custom "))
            {
                CustomPrimary = best.Ip;
                CustomSecondary = "";
                Result($"{best.Ip} is now in the Custom DNS boxes. Press 'Apply custom DNS' to use it.");
            }
            else
            {
                var item = Providers.FirstOrDefault(p => p.Key == best.Name);
                if (item != null) SelectedProvider = item;
                Result($"'{best.Name}' is now selected in the Provider box.");
                autoPick = best.Name;
                autoMs = best.MedianMs;
            }
            Result("");
            Result("Notes: results vary a little each run, so test 2-3 times. This measures speed only. " +
                   "Providers marked Security, Family or Ads (and Quad9, AdGuard, OpenDNS, DNS4EU) block some domains, " +
                   "which plain Cloudflare, Google, Control D, DNS.SB and NextDNS do not. " +
                   "A faster DNS does not lower in-game ping.");
        });

        // Automatic pick: offer to apply the winner right away (never forced: you confirm first).
        if (autoPick != null && adapter != null &&
            Dialogs.Confirm($"Fastest DNS found: {autoPick} ({autoMs:0.0} ms per lookup).\n\nApply it to '{adapter}' now? A backup is created first, and 'Undo last change' can reverse it."))
        {
            DnsPlan plan;
            try
            {
                bool doh = wantDoh && NetOps.SupportsDoh() && NetOps.HasDoh(autoPick);
                plan = NetOps.PlanDns(autoPick, "", "", doh);
            }
            catch (Exception ex) { Operation.Result(Dialogs.Describe(ex)); return; }

            await ApplyPlanAsync(adapter, plan, clear: false);
        }
    }

    private static string RankLine(int index, DnsBenchResult r)
    {
        string lookup = r.Ok > 0 ? $"{r.MedianMs:0.0} ms" : r.Sent == 0 ? "skipped" : "no reply";
        string passed = r.Sent == 0 ? "-" : $"{r.Ok}/{r.Sent}";
        return $"{index + 1,2}  {r.Name,-26} {lookup,-10} passed {passed}";
    }

    // ------------------------------------------------------------------ helpers

    private string? RequireAdapter()
    {
        if (_adapter != null) return _adapter;
        Operation.ShowMessage("Select a network adapter first.");
        return null;
    }

    private void PersistPreferences()
    {
        _settings.DnsProvider = _provider?.Key;
        _settings.UseDoh = _useDoh;
        _settings.TestIpv6 = _testIpv6;
        _settings.ExtraDnsServers = _extraServers;
        _settings.Save();
    }
}

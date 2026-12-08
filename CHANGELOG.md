# Changelog

## 1.2.4
New
- **Interactive network map** on the Overview: This PC, your adapters, the router, the Internet and your DNS server as connected circles. Lines turn green, amber or red with the connection state, moving dots show traffic, and the ping and DNS times sit on the lines. Hover a circle for details, click to pin them, drag to rearrange, double-click to reset.
- **Light theme.** Settings > Appearance switches between Dark and Light; the title bar, dropdowns, graph and map follow. Your choice is remembered.
- **Colour-coded output boxes** on every page: green for done, amber for notes, red for errors, with a result banner when an action finishes. DNS and game-region tests show a ranking with a bar for each server or region and the best one starred.
- **Save output as an HTML report** (colour, uses the current theme) or a plain text file. Copy / Save / Clear now sit in a header above each output box.
- **Hide IP details** switch on the Overview masks IP addresses, gateways and DNS servers (handy for screenshots). The new **Copy** button beside each value still copies the real one.
- **Refresh status** button on the Overview, and the auto refresh interval can now be set in Settings (2 to 3600 seconds).
- **Optional embedded fonts:** put Inter and JetBrains Mono `.ttf` files in a `Fonts` folder next to the project and they are built into the EXE. Without them NETFORGE uses Segoe UI and Cascadia Mono / Consolas, so nothing breaks.

Changed
- New look: the logo in the sidebar, icons beside each page name, a slimmer sidebar, rounded cards, themed scroll bars and larger Overview values.
- The window opens a little larger (1180 x 760) and always fits inside the usable screen.
- The Overview refreshes when you come back to the window or to the Overview page if its data is more than 10 seconds old.
- The Overview output box scrolls into view when you run a quick action.
- Restoring a backup (Restore backup file and Undo last change) now checks the file first. A netsh backup is only accepted when it contains plain network interface settings, and the adapter settings file must have the exact columns NETFORGE writes. A file that was edited or does not look like a NETFORGE backup is refused before the Windows prompt and nothing is changed.
- README: a new Updating section (where to find the newest release and how to update) and a SHA-256 check command with the real file name.
- The privacy notes and README now say the auto refresh interval and the number of kept backups can be changed in Settings.

## 1.2.3
New
- **Overview shows every connected adapter.** With Ethernet and Wi-Fi both on, both get a card (IP, gateway, link speed, DNS servers). The adapter that carries your internet is marked INTERNET. Virtual / VPN adapters are listed in one line underneath.
- **DNS servers are labelled "DNS SERVERS · IPv4" and "DNS SERVERS · IPv6"** on every adapter card.
- **Auto-refresh every 10 seconds** while the Overview is open (ping, DNS latency and adapters; the numbers update in place without flashing). Untick "Auto-refresh every 10 s" to stop it. It pauses while the window is minimised, on another page or busy applying a change.
- **Changeable ping target** on the Overview: type a website or IP (google.com, 8.8.8.8, ...) and press Enter. It is remembered.
- **DNS Manager: more providers, each with a "Best for" note** beside its name: Cloudflare, Google, Control D, DNS.SB, NextDNS, Quad9, Cloudflare Security, OpenDNS, DNS4EU, AdGuard, Control D Ads, Cloudflare Family, AdGuard Family, OpenDNS FamilyShield, CleanBrowsing Family. All with IPv4 and IPv6 except OpenDNS FamilyShield (IPv4 only, as published). A note under the box shows what the selected provider does and its addresses.
- **Custom DNS now takes IPv6** (primary and secondary) as well as IPv4. Use IPv4, IPv6 or both; empty fields are left unchanged.
- **Find fastest DNS tests every provider** (and extra IPv4 or IPv6 servers you type). It only auto-selects a provider that blocks nothing or only malware; ad-blocking and family filters are reported but left for you to choose.

Changed
- "Full network reset..." is now red (it is the most drastic button).
- The speed test no longer waits through 24 time-outs for a dead server, and gives up on IPv6 after three silent IPv6 servers in a row.

Fixed
- Find fastest DNS with "Also test IPv6 servers" ticked could crash on a PC where IPv6 is switched off; it now reports "no reply".

Not added
- **Mullvad DNS**: Mullvad shut down its public DNS service on 2 November 2026 (it recommends Quad9). Adding it would leave you without working DNS.

## 1.2.2
Changed
- NETFORGE now always starts as administrator (one Windows prompt at launch, then no prompts before each change). To go back, set `requestedExecutionLevel` to `asInvoker` in `NetForge\app.manifest`.
- Overview shows **DNS latency**: how fast the DNS server your PC uses answers real lookups (green / amber / red).
- Fixed unreadable dark text: page titles, section headings and values now use the light text color.

## 1.2.1
Changed
- New layout: a sidebar on the left (Overview, DNS Manager, Adapter Tuning, TCP / MTU, Diagnostics, Backup & Restore, Settings) and one page on the right.
- Dark title bar that matches the app (Windows 10 2004+ and Windows 11).
- Overview shows Status, Adapter and Latency cards, the current network configuration (IP, gateway, DNS, link speed), quick actions and the operations you ran this session.
- New Settings page: how many backups to keep, open log / backup / data folder, reset saved settings.
- Bigger app icon: the logo now fills the tile, so it looks larger in the taskbar and title bar.
- Output boxes fill the free space; Copy / Save / Clear sit above them. Custom DNS fields only show for "Custom".

## 1.2.0
New
- **Undo last change** button (restores the newest backup, including adapter driver settings that changed since).
- **Copy / Save / Clear** buttons under every output box, and a log file (`Logs\netforge.log`) with an **Open log file** button.
- **Remembers** window size/position, selected tab, adapters, provider, custom DNS, ping host and options.
- **Encrypted DNS (DoH)** option for Cloudflare, Google, Quad9 and AdGuard (Windows 11). "Show current DNS" also lists the DoH servers Windows knows.
- **Live ping graph** with loss and jitter; **game region test** (TCP delay to 12 worldwide data centers).
- **Renew connection** and **Full network reset** buttons (backup first; reset asks for a restart).
- **Find fastest DNS** now accepts your own servers and can test IPv6; custom winners are filled into the Custom fields.
- **Restart as administrator** button: one UAC prompt, then no prompts for the session.
- Dark dropdown (ComboBox) style. It loads inside a safety net: if it ever fails, plain dropdowns are used and the app still starts.
- Old backups pruned automatically (newest 30 kept) and via **Delete old backups** (newest 10).
- Adapter Tuning preview/apply now ends with a summary (changed / already set / not supported / failed).
- `install.ps1` / `uninstall.ps1` (per-user install with shortcuts).
- Unexpected errors now show a readable message and are written to the log instead of closing the app.

Changed
- Backups moved from Documents to `%LOCALAPPDATA%\NETFORGE\Backups` (Windows "Controlled folder access" blocked writing to Documents).
- Overview quick actions show their result in an output box on the Overview tab.

## 1.1.0
See `FIXES.md`.

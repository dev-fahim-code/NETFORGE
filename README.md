# NETFORGE 1.3.1

Minimal, portable Windows network utility with a dark and a light theme. Built with native WPF/.NET 10; no Electron, browser runtime, Python, tray icon, startup task, service, telemetry, scheduled task, or background monitor.

## Download
The newest version is always on the [**Releases page**](https://github.com/dev-fahim-code/NETFORGE/releases/latest). Download `NETFORGE-v1.3.1-win-x64.zip` (the number in the file name is the version), unzip it and run `NETFORGE.exe`. Nothing needs to be installed: the EXE includes .NET.

Works on **Windows 10 (version 1607 or newer) and Windows 11**, 64-bit.

The EXE is not code-signed, so Windows SmartScreen may say "Unknown publisher" (More info > Run anyway). Some antivirus programs can also flag unsigned tools like this one by mistake. To check that your download is genuine, compare its SHA-256 with `SHA256SUMS.txt` on the release page. Open PowerShell in the folder where you saved the zip and run (use the file name of the version you downloaded):

```powershell
Get-FileHash .\NETFORGE-v1.3.1-win-x64.zip -Algorithm SHA256
```

Not sure of the file name? This checks whichever NETFORGE zip is in the folder:

```powershell
Get-FileHash .\NETFORGE-v*-win-x64.zip -Algorithm SHA256
```

The long code it prints must match the line for that zip in `SHA256SUMS.txt`.

You can also read the source here and build it yourself (see below).

## Updating
NETFORGE never checks for updates by itself. You can press **Settings > Check for updates** (one request to GitHub, only when you click it), or look for new versions yourself:

1. Your current version is shown in the window title and under **Settings > About**.
2. Open the [**Releases page**](https://github.com/dev-fahim-code/NETFORGE/releases/latest). If the number there is higher than yours, there is a new release. `CHANGELOG.md` lists what changed.
3. Download the new zip, close NETFORGE, and replace your old `NETFORGE.exe` with the new one. If you used `install.ps1`, close NETFORGE and run it again from the new folder.
4. Your settings, backups and log stay in `%LOCALAPPDATA%\NETFORGE`, so nothing is lost.

To get an email when a new release is published, open the repository on GitHub and choose **Watch > Custom > Releases**.

## Modules
- **Overview:** status, an **interactive network map** (This PC > adapters > router > Internet / DNS, with live latency and moving traffic dots), every connected adapter (Ethernet and Wi-Fi), a changeable ping target and **DNS latency** (auto refresh, interval set in Settings), IP / gateway / IPv4 and IPv6 DNS servers per adapter with **Copy** buttons and a **Hide IP details** switch, recent operations. Quick actions: flush DNS, create backup, **health report**, **Undo last change**, renew connection, full network reset.
- **DNS Manager:** DHCP reset, 15 built-in providers with a "Best for" note (Cloudflare, Google, Control D, DNS.SB, NextDNS, Quad9, OpenDNS, DNS4EU, AdGuard, CleanBrowsing and filtered variants), an always-visible **Custom DNS** section (IPv4 and IPv6, apply and save), optional **encrypted DNS (DoH, Windows 11)**, the **active DNS** of the selected adapter highlighted (also marked in the provider list), and **Find fastest DNS** (real lookups + ping; add your own servers; optional IPv6) with a progress bar and the detailed log behind a **See more** link.
- **Adapter Tuning:** conservative Ethernet and Wi-Fi profiles. Preview shows current -> new values and a summary before anything changes.
- **TCP / MTU:** read TCP settings, safe baseline, restore Windows defaults, optional IPv4 MTU, and **Find path MTU** (measures the largest packet that gets through; Apply MTU warns before you set a value above it).
- **Diagnostics:** **Diagnose my connection** wizard (adapter > router > internet > DNS > websites, says where it breaks first), **traceroute** with per-hop latency, 20-packet ping, gateway test, **live ping graph** (lag spikes, loss, jitter), **live bandwidth monitor** per adapter, **game region test** (delay to data centers worldwide), and a one-file **network health report** (HTML) with every result from the session.
- **Backup & Restore:** automatic backups, Undo, restore a chosen file, delete old backups.
- **Settings:** grouped into Appearance, Overview, Backups and data, Updates, Maintenance and About. Changes are saved as you make them. **Dark / Light theme**, auto refresh interval, how many backups to keep, open log / backup / data folder, **export backups and settings** (zip), **Check for updates** (only when you press it), **Reset settings** (applies at once) and **Uninstall** (offers a backup first, then removes the program, settings, backups, logs and shortcuts).

Every output box is colour-coded (green = done, amber = note, red = error) with a result banner, and has **Copy / Save... / Clear** buttons above it. **Save...** writes a colour HTML report or a plain text file.

## Build requirements
- Windows 10/11
- .NET 10 SDK (Windows)
- PowerShell 5.1 (built into Windows)

## Build portable single-file EXE
Open PowerShell in this folder (preferably NOT inside Documents/OneDrive, e.g. `C:\NETFORGE`) and run:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\build.ps1
```

Output: `dist\NETFORGE.exe`. The EXE includes the .NET runtime, so it runs without installing .NET. It is not code-signed, so Windows SmartScreen may show an unknown-publisher warning (More info > Run anyway).

## Install (optional)
```powershell
.\install.ps1      # copies the EXE to %LOCALAPPDATA%\Programs\NETFORGE + Start menu/Desktop shortcuts
.\uninstall.ps1    # removes it (add -RemoveData to also delete backups, log and settings). Settings > Uninstall in the app does the same and offers to export your backups first.
```

## Running
NETFORGE itself runs **without** administrator rights. Reading information (adapters, DNS in use, diagnostics) needs no prompt. When you apply a change, only that step runs elevated: Windows shows one UAC prompt for it, and declining the prompt changes nothing. Only Windows PowerShell from the system folder is elevated, never `NETFORGE.exe`, so a program that replaces the EXE in your user folder gains nothing from your UAC approval. If you start NETFORGE yourself with *Run as administrator*, no prompts appear. The sidebar button **Restart as administrator** is shown only for a copy installed in a protected folder such as `C:\Program Files`; the default install location (`%LOCALAPPDATA%\Programs\NETFORGE`) is writable by any program running as you, so it is not offered there.

## Where files are kept (`%LOCALAPPDATA%\NETFORGE`)
- `Backups\` - `NETFORGE_netsh_*.txt` (network configuration) and `NETFORGE_adapter_properties_*.csv` (driver settings). By default the newest 30 are kept; change this in Settings (10, 30, 50 or 100). When a backup is made, its SHA-256 fingerprint is also recorded in `HKLM\SOFTWARE\NETFORGE\Backups`, which only administrators can write (see Undo).
- `Logs\netforge.log` - what NETFORGE did and any errors (useful when reporting a bug).
- `settings.json` - window size/position and your last choices.

## Undo
Before every change NETFORGE saves a backup. **Undo last change** restores the newest one: the network configuration and any adapter driver settings that changed since. A safety copy of the state before the undo is also saved (`NETFORGE_prerestore_*`), which Undo ignores, so pressing Undo twice does not flip back and forth.

The backup folder can be changed by any program running as you, so NETFORGE only trusts a backup whose fingerprint matches the one it recorded when it made the file. **Undo** uses only such backups; a file that was edited, replaced or added afterwards is skipped. **Restore backup file...** refuses a file that no longer matches its record, and shows a clear warning before restoring one with no record at all (made by an older NETFORGE, or on another PC). Backups made by versions before 1.3.1 have no record, so use **Restore backup file...** for them.

## Notes and limits
- DNS can affect lookup speed, filtering and privacy; it does not directly reduce game-server ping.
- TCP settings do not optimize UDP gameplay traffic such as Valorant's.
- MTU should be left alone unless you have measured a path-MTU problem.
- DoH (encrypted DNS) needs Windows 11 and uses a built-in provider (not NextDNS, which needs your own profile ID); plain-DNS fallback stays enabled so you cannot lose internet access.
- Traceroute and Find path MTU use ICMP ping, so a router or target that ignores ping shows as "no reply" or cannot be measured. A single slow router in the middle of a trace is usually just a router giving ping low priority.
- The health report only contains what you ran in this session. It is a local file; NETFORGE never uploads it. With **Hide IP details** on, IP addresses in the report are masked.
- The game region test measures AWS data centers (a guide to distance and routing), not your game's own servers.
- Adapter advanced-property choices are driver-dependent. Applying a profile does not restart the adapter; reconnect it or restart Windows if a change does not take effect.
- Ethernet link speed is negotiated by the adapter, cable and switch port. NETFORGE will not force 1 Gbps.
- ICMP ping spikes can reflect router ICMP rate-limiting and do not by themselves prove in-game packet loss.
- If an elevated operation times out (3 minutes), it cannot be cancelled and may still finish.

## Safety
- Every apply action asks for confirmation.
- DNS, adapter, TCP, MTU, reset and restore actions create a backup first, inside the same elevated step.
- The elevated script is verified by SHA-256 before it runs, so it cannot be swapped after creation, and it reports back through a private pipe instead of writing to a file in your temp folder.
- Restore and Undo check the backup file first: exact file name, a real local file (no links or network paths), the recorded fingerprint, and only an explicit list of network interface commands and adapter settings. Adapter names and settings in a backup are matched as plain text against the adapters and driver settings that exist right now. A refused file changes nothing.
- The uninstaller never follows folder links (junctions, symbolic links): a link inside a NETFORGE folder is removed as a link and what it points to is left alone.
- No automatic tuning on launch. No background activity after closing the window. No telemetry. No automatic update checks or downloads.

## Report a bug
Open an [issue](../../issues/new/choose). Please include your NETFORGE version, your Windows version and the log (Settings > Open log file). Remove anything you do not want to share, such as IP addresses.

## Privacy
No telemetry, no accounts, no background web requests (the only web request is the **Check for updates** button, and only when you press it). Everything NETFORGE saves stays in `%LOCALAPPDATA%\NETFORGE`. See [PRIVACY.md](PRIVACY.md) for exactly what it does on the network.

## License
MIT License, Copyright (c) 2026 dev-fahim-code. See the `LICENSE` file.
The released `NETFORGE.exe` is self-contained and includes the .NET runtime (MIT License, Microsoft).

See `CHANGELOG.md` for what changed in each version.

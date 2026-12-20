# Privacy

NETFORGE does not collect, store or send personal data to the author or to anyone else. It has no telemetry, no analytics, no accounts, no ads and no automatic update check. It makes no web (HTTP) request on its own. The one exception is **Settings > Check for updates**, which only runs when you press that button (see below).

## What stays on your PC
Everything NETFORGE saves is in `%LOCALAPPDATA%\NETFORGE`:

- `Backups\` - copies of your network settings, made before every change.
- `Logs\netforge.log` - what NETFORGE did and any errors.
- `settings.json` - window size and position and your last choices.

Delete that folder (or run `uninstall.ps1 -RemoveData`) to remove all of it.

One small item is outside that folder: each time a backup is made, NETFORGE records the backup file's name and SHA-256 fingerprint under `HKLM\SOFTWARE\NETFORGE\Backups`, so it can later tell a genuine backup from a file that was changed. It holds no network settings and no personal data. Removing it needs administrator rights, so the uninstaller leaves it; delete the `HKLM\SOFTWARE\NETFORGE` key in Registry Editor if you want it gone.

## Network traffic NETFORGE creates
Only while you use the feature:

- **Overview:** a ping and a DNS test while the Overview page is open, every 10 seconds by default (you can change the interval in Settings or switch it off). The ping goes to the target you choose (default 1.1.1.1). The DNS test asks the DNS server your PC already uses to look up a few popular websites.
- **Find fastest DNS:** DNS lookups of a few popular websites, plus pings, sent to each built-in provider and to any servers you type. Each provider sees these lookups like any other DNS request.
- **Game region test:** opens a connection to public Amazon Web Services endpoints (port 443) to measure delay. No data is exchanged.
- **Check for updates (Settings):** only when you press the button, NETFORGE sends one HTTPS request to `api.github.com` asking for the latest release of this project. The request carries a standard `User-Agent: NETFORGE/<version>` header and nothing else about you or your PC; GitHub sees your IP address like any website you visit. The answer is compared with the version you run. Nothing is downloaded or installed, and nothing is stored. There is no timer and no check at start-up.
- **Uninstall (Settings):** makes no network request. It removes the program, `%LOCALAPPDATA%\NETFORGE` (settings, backups, logs), the files a single-file EXE unpacks into `%TEMP%\.net\NETFORGE`, and the Start menu / Desktop shortcuts named NETFORGE, after offering to export your backups.
- **Diagnostics:** ping, live ping, traceroute and the TCP / MTU page's **Find path MTU** send pings to the host you type (traceroute pings it with short lifetimes, so the routers on the way see them too). **Diagnose my connection** pings your router, then 1.1.1.1 (and 8.8.8.8 if 1.1.1.1 does not answer), looks up example.com, sends a few direct DNS lookups of popular websites to your DNS server and opens a connection to example.com on port 443. No data is exchanged on that connection.
- **Live bandwidth monitor:** reads the traffic counters of your own adapter. It sends nothing.

If you apply a DNS provider, Windows itself then sends your DNS lookups to that provider. Read the provider's own privacy policy before choosing one.

## Health report
The network health report is saved only on your PC, in the place you choose. It can contain your PC name, adapter names, IP addresses and DNS servers (turn on **Hide IP details** on the Overview to mask the addresses). NETFORGE never uploads it. Check it before you share it.

## Logs
The log can contain adapter names, IP addresses and DNS servers from your PC. NETFORGE never uploads it. Check it before you share it in a bug report.

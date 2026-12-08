# Privacy

NETFORGE does not collect, store or send personal data to the author or to anyone else. It has no telemetry, no analytics, no accounts, no ads and no automatic update check. It makes no web (HTTP) requests.

## What stays on your PC
Everything NETFORGE saves is in `%LOCALAPPDATA%\NETFORGE`:

- `Backups\` - copies of your network settings, made before every change.
- `Logs\netforge.log` - what NETFORGE did and any errors.
- `settings.json` - window size and position and your last choices.

Delete that folder (or run `uninstall.ps1 -RemoveData`) to remove all of it.

## Network traffic NETFORGE creates
Only while you use the feature:

- **Overview:** a ping and a DNS test while the Overview page is open, every 10 seconds by default (you can change the interval in Settings or switch it off). The ping goes to the target you choose (default 1.1.1.1). The DNS test asks the DNS server your PC already uses to look up a few popular websites.
- **Find fastest DNS:** DNS lookups of a few popular websites, plus pings, sent to each built-in provider and to any servers you type. Each provider sees these lookups like any other DNS request.
- **Game region test:** opens a connection to public Amazon Web Services endpoints (port 443) to measure delay. No data is exchanged.
- **Diagnostics:** pings the host you type.

If you apply a DNS provider, Windows itself then sends your DNS lookups to that provider. Read the provider's own privacy policy before choosing one.

## Logs
The log can contain adapter names, IP addresses and DNS servers from your PC. NETFORGE never uploads it. Check it before you share it in a bug report.

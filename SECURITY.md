# Security Policy

## Supported versions
Security fixes are considered for the latest published version.

## How NETFORGE handles administrator rights
- NETFORGE.exe runs as the normal user (`asInvoker`). Only a PowerShell step is elevated, one UAC prompt per change.
- That step is passed as a script file whose SHA-256 is checked before it runs, and it reports through a private named pipe.
- Backup files are not trusted just because they sit in your profile: a fingerprint recorded in `HKLM` (administrator-write only) must match, and the content must pass a strict allow-list before anything is restored.
- The uninstaller deletes only folders named `NETFORGE` and never follows junctions or symbolic links.

Known limits: a program that already runs as you can still show you a UAC prompt of its own, and Windows does not treat UAC as a hard security boundary. NETFORGE is not code-signed, so check the SHA-256 of your download (see the README).

## Reporting a vulnerability
Please do not publish exploitable security details in a public issue.

Use GitHub's **Security** tab and the private vulnerability reporting option if it is enabled for this repository. If private reporting is unavailable, contact the maintainer through the contact method shown on the GitHub profile and ask for a private channel.

Include the affected version, impact, reproduction steps, and a suggested mitigation where possible. Do not include real credentials, private keys, or personal data.

You can expect an acknowledgement when the report has been received. Please allow time for investigation and a fix before public disclosure.

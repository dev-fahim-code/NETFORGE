Drop real NETFORGE backups here to check that genuine files are accepted by BackupValidator.

Copy from %LOCALAPPDATA%\NETFORGE\Backups:
  NETFORGE_netsh_*.txt                -> checked as netsh dumps
  NETFORGE_prerestore_*.txt           -> checked as netsh dumps
  NETFORGE_adapter_properties_*.csv   -> checked as adapter settings

Then run:  dotnet test NetForge.Tests

These files can contain adapter names and IP addresses, so the .gitignore in this folder keeps them out of git.

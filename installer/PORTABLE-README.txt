NetPulse Portable Edition
========================

How Portable Mode Works
-----------------------
When the marker file `NetPulse.portable` (or `portable.flag`) is present next to
`NetPulse.exe`—or when launched with `--portable`—NetPulse stores all runtime data
in a local `Data\` folder beside `NetPulse.exe` instead of `%LocalAppData%\NetPulse`:

  Data\settings.json   - Preferences, Ask-to-Connect, Master Switches, Theme
  Data\netpulse.db     - SQLite WAL traffic history, quotas, filters, alerts, sockets
  Data\Updates\        - Staged self-update downloads

Command-Line Flags
------------------
  --portable    Force Portable Edition paths even without a marker file
  --minimized   Start hidden in the Windows system tray at launch

Administrator Elevation & Features
----------------------------------
NetPulse requests Administrator elevation so kernel ETW traffic capture, Windows
Defender Firewall rules (app blocks, custom IP/CIDR/port/zone filters, scheduler,
Panic Lockdown), TCP socket termination, and Windows QoS speed limits/priorities
work immediately.

Automatic Updates (Portable Mode)
---------------------------------
When checking GitHub Releases, Portable Edition automatically selects the standalone
`NetPulse-win-x64.exe` binary, verifies its SHA-256 checksum, swaps the executable
in place, and relaunches NetPulse without modifying your `Data\` directory.

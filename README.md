# NetPulse

[![Build and Test NetPulse](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml/badge.svg)](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%2F%2010%20x64-0078D4?logo=windows)
![Framework](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)
![License](https://img.shields.io/badge/License-MIT-green)

**NetPulse** is a modern **Windows 11 Fluent Design** network traffic monitor, long-term usage tracker, per-app firewall blocker, bandwidth controller, and live socket inspector inspired by NetLimiter and GlassWire.

---

## Features

- **Windows 11 Fluent UI (`Mica` Backdrop, Adaptive Themes, & Smooth Spring Motion)**
  - Native Windows 11 styling built with **WPF-UI 4**, rounded corners, crisp Fluent Symbol icons, and **Light / Dark / Follow Windows 11** theme support.
  - Subtle springy Fluent motion across page transitions, KPI card hover lifts, row glides, ProgressBar animations, banner reveals, and organic chart scaling (with a toggle in **Settings**).
  - System tray mini-monitor showing live Download/Upload rates, Panic Lockdown toggle, quick navigation (**Network Tools**, **Firewall & Filters**, **Quotas & Alerts**), quick update check, **Start Minimized to System Tray**, and **Minimize to Tray on Close**.
- **Windows Installer & Portable Edition**
  - **Windows Installer (`NetPulse-Setup-1.3.0-win-x64.exe`)**: Standard setup wizard installing NetPulse to `Program Files\NetPulse` with optional Desktop shortcut and optional Start Automatically Minimized task (`%LocalAppData%\NetPulse` telemetry storage).
  - **Portable Edition (`NetPulse-Portable-1.3.0-win-x64.zip`)**: Extract-and-run ZIP package containing `NetPulse.exe`, the `NetPulse.portable` marker file, and `PORTABLE-README.txt` so all settings, SQLite database history, and update staging stay self-contained inside `Data\` beside the executable.
- **Automatic Administrator Launch & Elevated Logon Startup**
  - Requests Administrator privileges automatically from launch (`requireAdministrator`) so kernel ETW tracking, Windows Defender Firewall blocking/lockdown, TCP socket termination, and QoS controls work immediately out of the box.
  - Enabling **Start Automatically with Windows (Elevated)** registers a `HighestAvailable` Windows Task Scheduler logon task (`NetPulseAutoStart`, optionally with `--minimized`) so NetPulse launches elevated at sign-in without UAC prompts.
- **Real-Time Traffic Dashboard & Smooth Live Graphs**
  - Custom hardware-accelerated smooth area curves (`1m`, `5m`, `15m` windows) with spring-smoothed Y-axis scaling, live endpoint glow dots, interactive hover crosshairs, and per-second throughput tooltips.
  - KPI overview cards for **Live Download / Upload & Peak**, **Today's Usage**, **30-Day & All-Time Totals**, **Active Apps**, **Blocked Apps**, **Alerts**, **Quotas**, and **Throttled Apps**.
- **Long-Term Multi-Granularity Usage Tracking (SQLite WAL)**
  - Tracks bandwidth continuously across sessions, days, months, and years in `%LocalAppData%\NetPulse\netpulse.db` (or `.\Data\netpulse.db` in Portable Edition).
  - Automatically maintains **Minute** (7d), **Hour** (90d), and **Day** (configurable 90d / 1y / 2y / Unlimited) rollups with CSV and JSON export.
- **Master Engine Switches & Panic Lockdown**
  - Independent master **Blocker**, **Limiter & Priority**, and **Scheduler** switches in **Firewall** to temporarily pause or resume enforcement without losing configured rules.
  - One-click **Panic Lockdown** from the Title Bar, Dashboard, Firewall page, or System Tray immediately blocks all inbound and outbound traffic.
- **Per-App Firewall, Custom IP/Port/Zone Filters & Rule Scheduler**
  - Block or unblock any application's **Outbound** and/or **Inbound** traffic via Windows Defender Firewall (`HNetCfg.FwPolicy2`) or apply **Timed Temporary Blocks** (**15m**, **1h**, **Until Restart**).
  - Create fine-grained **Custom Filters** targeting specific applications, remote IP/CIDR ranges, TCP/UDP ports, network zones (**Internet**, **Local LAN**, **Loopback**), and directions (**Allow** / **Block**).
  - Enable the built-in **Rule Scheduler** to automatically activate and deactivate custom rules by day-of-week (`Every Day`, `Weekdays`, `Weekends`) and 24-hour time windows (including overnight spans such as `22:00`–`07:00`).
- **Per-App Bandwidth Limits & DSCP QoS Priorities**
  - Throttle individual applications' outbound speed (`64 KB/s` to `50 MB/s`) and assign Windows **DSCP QoS Traffic Priorities** (**Low**, **Normal**, **High**, **Critical**) via `NetQosPolicy` when elevated (and simulated real-time scaling in Demo Mode).
- **Daily, Weekly & Monthly Data Quotas with Auto-Throttle or Auto-Block**
  - Set **Daily**, **Weekly**, or **Monthly** caps globally or per application with warning thresholds, color-coded progress bars, persistent alert logs, and **Alert Only**, **Auto-Throttle** (`256 KB/s` / `1 MB/s`), or **Auto-Block** exceed actions.
- **Live Connections, Zone Classification, History Log & Socket Kill**
  - Real-time IPv4/IPv6 TCP and UDP socket table showing PID, protocol, automatic **Zone** pill (**Internet** / **Local LAN** / **Loopback**), endpoints, TCP state, and reverse DNS hostnames.
  - Includes one-click **Kill TCPv4 Socket** (`SetTcpEntry`), quick **Block IP/Port**, **Network Tools** deep link, and a searchable/exportable persisted **Connection History** log.
- **Network Tools & Info View (WHOIS / RDAP, Ping & Traceroute)**
  - Dedicated diagnostic view to query IP ownership and RDAP registration details, run 4x ICMP **Ping** latency summaries, trace intermediate **Traceroute** hops, copy reports, or block a suspicious remote IP with one click.
- **Mode-Aware In-App Update Checker & Self-Updater**
  - Checks GitHub Releases on startup or on demand in **Settings**, verifies downloaded binaries against `.sha256` checksums, runs a silent setup upgrade (`NetPulse-Setup-*.exe`) in **Installed Edition** or swaps the binary in place (`NetPulse-win-x64.exe`) in **Portable Edition**, and relaunches NetPulse automatically.

---

## Architecture

| Project | Target | Purpose |
| --- | --- | --- |
| [`NetPulse.Core`](src/NetPulse.Core) | `net8.0` | Domain models, `AppPaths`, `TrafficTrackerEngine`, `SqliteTrafficRepository`, `NetworkZoneClassifier`, `ScheduleEvaluator`, `NetworkDiagnosticsService`, quotas, alerts, Ask-to-Connect, `GitHubUpdateService`, `UpdateScriptBuilder`, `StartupTaskXmlBuilder`, `SimulatedNetworkMonitor` |
| [`NetPulse.Windows`](src/NetPulse.Windows) | `net8.0-windows` | Kernel ETW monitor (`TraceEvent` `NetworkTCPIP`), non-admin NIC fallback, `iphlpapi.dll` socket inspector & TCP socket terminator, Windows Firewall COM controller & Lockdown, Windows QoS throttling & DSCP priority, `WindowsUpdateApplier`, Task Scheduler elevated startup manager |
| [`NetPulse.App`](src/NetPulse.App) | `net8.0-windows` (WPF) | Windows 11 Fluent UI shell (`FluentWindow`, `NavigationView`, `NotifyIcon`), `FluentMotion` spring transition engine, custom charts, `DashboardPage`, `ApplicationsPage`, `FirewallPage`, `ConnectionsPage`, `AlertsPage`, `HistoryPage`, `NetworkToolsPage`, `SettingsPage` |
| [`NetPulse.Core.Tests`](tests/NetPulse.Core.Tests) | `net8.0` | xUnit test suite covering portable/installed paths, SQLite storage, filters, scheduler, zones, diagnostics, quotas/alerts, timed blocks, Ask-to-Connect, lockdown, throttling, updater SHA-256 verification, startup task XML, and exports |

---

## Download, Updates & Build

### Download & Editions

Choose either package from [GitHub Releases](https://github.com/DesignKF/NetPulse/releases) (or from the latest [CI Build artifacts](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml)):

1. **Windows Installer (`NetPulse-Setup-1.3.0-win-x64.exe`)**: Standard Inno Setup wizard (`Program Files\NetPulse`, Start Menu & optional Desktop shortcuts, optional elevated logon autostart `--minimized`, stores telemetry in `%LocalAppData%\NetPulse`).
2. **Portable Edition (`NetPulse-Portable-1.3.0-win-x64.zip`)**: Extract anywhere and run `NetPulse.exe` — the included `NetPulse.portable` marker stores all telemetry and settings in `.\Data\` beside the executable.
3. **Standalone Executable (`NetPulse-win-x64.exe`)**: Single self-contained executable for manual placement or standalone portable use (`--portable` flag supported).

Whenever a new GitHub Release tag (`v*.*.*`) is published via `.github/workflows/release.yml`, NetPulse notifies you automatically and lets you **Update & Restart Now** in one click using the matching installer or portable binary.

### Publishing a New Release

Tag and push a release version (or run the **Release NetPulse** workflow manually from GitHub Actions):

```bash
git tag v1.3.0
git push origin v1.3.0
```

### Build from Source (Windows 10 / 11 with .NET 8 SDK)

```powershell
git clone https://github.com/DesignKF/NetPulse.git
cd NetPulse

dotnet test tests/NetPulse.Core.Tests/NetPulse.Core.Tests.csproj -c Release
dotnet run --project src/NetPulse.App/NetPulse.App.csproj -c Release
```

---

## License

MIT License — see [LICENSE](LICENSE).

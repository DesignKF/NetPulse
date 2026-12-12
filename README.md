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
  - System tray mini-monitor showing live Download/Upload rates, Panic Lockdown toggle, quick update check, and optional **Minimize to Tray**.
- **Automatic Administrator Launch & Elevated Logon Startup**
  - Requests Administrator privileges automatically from launch (`requireAdministrator`) so kernel ETW tracking, Windows Defender Firewall blocking/lockdown, and QoS throttling work immediately out of the box.
  - Enabling **Start Automatically with Windows (Elevated)** registers a `HighestAvailable` Windows Task Scheduler logon task (`NetPulseAutoStart`) so NetPulse launches elevated at sign-in without UAC prompts.
- **Real-Time Traffic Dashboard & Smooth Live Graphs**
  - Custom hardware-accelerated smooth area curves (`1m`, `5m`, `15m` windows) with spring-smoothed Y-axis scaling, live endpoint glow dots, interactive hover crosshairs, and per-second throughput tooltips.
  - KPI overview cards for **Live Download / Upload & Peak**, **Today's Usage**, **30-Day & All-Time Totals**, **Active Apps**, **Blocked Apps**, **Alerts**, **Quotas**, and **Throttled Apps**.
- **Long-Term Multi-Granularity Usage Tracking (SQLite WAL)**
  - Tracks bandwidth continuously across sessions, days, months, and years in `%LocalAppData%\NetPulse\netpulse.db`.
  - Automatically maintains **Minute** (7d), **Hour** (90d), and **Day** (configurable 90d / 1y / 2y / Unlimited) rollups with CSV and JSON export.
- **Daily & Monthly Data Quotas with Alerts & Auto-Block**
  - Set **Daily** or **Monthly** data caps globally or per application with configurable warning thresholds (default 80%), color-coded progress bars, persistent alert logs, and optional **Auto-Block on Exceed**.
- **Ask-to-Connect New App Detection**
  - Alerts whenever a previously unseen executable accesses the network with quick **Allow**, **Block Permanently**, or **Block 1 Hour** actions right from the top banner or **Quotas & Alerts** view. Optional **Strict Mode** blocks newly detected apps until approved.
- **Per-App Firewall, Timed Blocks, & One-Click Panic Lockdown**
  - Block or unblock any application's **Outbound** and/or **Inbound** network access independently via Windows Defender Firewall (`HNetCfg.FwPolicy2`).
  - Apply **Timed Temporary Blocks** (**15m**, **1h**, or **Until Restart**) that automatically restore access on expiry.
  - Toggle **Panic Lockdown** from the Title Bar, Dashboard, Firewall page, or System Tray to immediately block all inbound and outbound system network traffic.
- **Per-App Outbound Bandwidth Throttling (Windows QoS)**
  - Throttle individual applications' outbound upload speed (`256 KB/s` to `10 MB/s`) using native Windows QoS policies (`NetQosPolicy` `ActiveStore` on Windows Pro/Enterprise/Education when elevated, and real-time simulation in Demo Mode).
- **Live Connections & Remote Host Inspector**
  - Real-time IPv4/IPv6 TCP and UDP socket table (`GetExtendedTcpTable` / `GetExtendedUdpTable`) showing PID, protocol, local/remote endpoints, TCP state pills, and cached reverse DNS hostnames.
- **Automatic In-App Update Checker & Self-Updater**
  - Checks GitHub Releases on startup or on demand in **Settings**, verifies downloaded binaries against `.sha256` checksums, safely swaps the running executable via an atomic PowerShell updater helper, and restarts NetPulse automatically with elevation preserved.

---

## Architecture

| Project | Target | Purpose |
| --- | --- | --- |
| [`NetPulse.Core`](src/NetPulse.Core) | `net8.0` | Domain models, `TrafficTrackerEngine`, `SqliteTrafficRepository`, quotas, alerts, Ask-to-Connect, `GitHubUpdateService`, `UpdateScriptBuilder`, `StartupTaskXmlBuilder`, `SimulatedNetworkMonitor` |
| [`NetPulse.Windows`](src/NetPulse.Windows) | `net8.0-windows` | Kernel ETW monitor (`TraceEvent` `NetworkTCPIP`), non-admin NIC fallback, `iphlpapi.dll` socket inspector, Windows Firewall COM controller & Lockdown, Windows QoS throttling, `WindowsUpdateApplier`, Task Scheduler elevated startup manager |
| [`NetPulse.App`](src/NetPulse.App) | `net8.0-windows` (WPF) | Windows 11 Fluent UI shell (`FluentWindow`, `NavigationView`, `NotifyIcon`), `FluentMotion` spring transition engine, custom charts, `AlertsPage`, `FirewallPage`, `DashboardPage`, `ApplicationsPage`, `ConnectionsPage`, `HistoryPage`, `SettingsPage` |
| [`NetPulse.Core.Tests`](tests/NetPulse.Core.Tests) | `net8.0` | xUnit test suite covering SQLite storage, quotas/alerts, timed blocks, Ask-to-Connect, lockdown, throttling, updater SHA-256 verification, startup task XML, and exports |

---

## Download, Updates & Build

### Download & Automatic Updates

1. Download **`NetPulse-win-x64.exe`** from [GitHub Releases](https://github.com/DesignKF/NetPulse/releases) (or from the latest [CI Build artifact](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml)).
2. Run `NetPulse-win-x64.exe` (or `NetPulse.exe`) on Windows 11 / Windows 10 (x64) — NetPulse automatically elevates at startup so ETW, Firewall, and QoS controls are ready immediately.
3. Whenever a new GitHub Release tag (`v*.*.*`) is published via `.github/workflows/release.yml`, NetPulse notifies you automatically and lets you **Update & Restart Now** in one click without manually visiting GitHub.

### Publishing a New Release

Tag and push a release version (or run the **Release NetPulse** workflow manually from GitHub Actions):

```bash
git tag v1.2.0
git push origin v1.2.0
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

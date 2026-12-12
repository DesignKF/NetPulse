# NetPulse

[![Build and Test NetPulse](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml/badge.svg)](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20%2F%2010%20x64-0078D4?logo=windows)
![Framework](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet)
![License](https://img.shields.io/badge/License-MIT-green)

**NetPulse** is a modern **Windows 11 Fluent Design** network traffic monitor, long-term usage tracker, per-app firewall blocker, and live socket inspector inspired by NetLimiter and GlassWire.

---

## Features

- **Windows 11 Fluent UI (`Mica` Backdrop & Adaptive Themes)**
  - Native Windows 11 styling built with **WPF-UI 4**, rounded corners, crisp Fluent Symbol icons, and **Light / Dark / Follow Windows 11** theme support.
  - System tray mini-monitor showing live Download/Upload rates in the tooltip with quick-jump context actions and optional **Minimize to Tray**.
- **Real-Time Traffic Dashboard & Smooth Live Graphs**
  - Custom hardware-accelerated smooth area curves (`1m`, `5m`, `15m` windows) with interactive hover crosshairs and per-second throughput tooltips.
  - KPI overview cards for **Live Download / Upload & Peak**, **Today's Usage**, **30-Day & All-Time Totals**, **Active Apps**, **Open Sockets**, and **Blocked Apps**.
  - Active network adapter readout (interface name, IPv4, link speed, capture engine).
- **Long-Term Multi-Granularity Usage Tracking (SQLite WAL)**
  - Tracks bandwidth continuously across sessions, days, months, and years in `%LocalAppData%\NetPulse\netpulse.db`.
  - Automatically maintains **Minute** (7d), **Hour** (90d), and **Day** (configurable 90d / 1y / 2y / Unlimited) rollups for fast historical analytics.
  - Interactive stacked Download/Upload bar chart across **Today (Hourly)**, **Last 7 Days**, **Last 30 Days**, **Last 12 Months**, and **All Time**, filterable by individual app.
- **Top Bandwidth Consumers & Flexible Sorting**
  - Sort applications by **Total Bandwidth**, **Downloaded**, **Uploaded**, **Live Speed**, **Active Connections**, **Blocked Status**, or **Name** across any time range.
  - Inline per-app live sparklines, proportional usage bars, 1-click Block/Unblock, jump-to-connections, and Open Folder actions.
- **Per-App Firewall Control (Windows Defender Firewall)**
  - Block or unblock any application's **Outbound** and/or **Inbound** network access independently via native `HNetCfg.FwPolicy2` COM firewall rules.
  - Add any `.exe` program directly, sync rules with Windows Firewall, or clear all NetPulse rules in one click.
- **Live Connections & Remote Host Inspector**
  - Real-time IPv4/IPv6 TCP and UDP socket table (`GetExtendedTcpTable` / `GetExtendedUdpTable`) showing PID, protocol, local/remote endpoints, TCP state pills, and cached non-blocking reverse DNS hostnames (`localhost`, `LAN`, public hostnames).
- **Export & Demo Mode**
  - Export application usage and historical time series to **CSV** or **JSON**.
  - Built-in **Demo Mode** lets you preview live curves, sorting, and simulated app blocking safely even without Administrator elevation.

---

## Architecture

| Project | Target | Purpose |
| --- | --- | --- |
| [`NetPulse.Core`](src/NetPulse.Core) | `net8.0` | Domain models, `TrafficTrackerEngine`, `SqliteTrafficRepository`, `ByteFormatter`, `CachedDnsResolver`, `DataExporter`, `SimulatedNetworkMonitor` |
| [`NetPulse.Windows`](src/NetPulse.Windows) | `net8.0-windows` | Kernel ETW monitor (`TraceEvent` `NetworkTCPIP`), non-admin NIC fallback monitor, `iphlpapi.dll` socket inspector, Windows Firewall COM controller, process metadata & startup registry manager |
| [`NetPulse.App`](src/NetPulse.App) | `net8.0-windows` (WPF) | Windows 11 Fluent UI shell (`FluentWindow`, `NavigationView`, `NotifyIcon`), custom chart controls, MVVM ViewModels & Pages |
| [`NetPulse.Core.Tests`](tests/NetPulse.Core.Tests) | `net8.0` | xUnit test suite covering SQLite storage, pruning, engine aggregation, DNS caching, formatting, and exports |

### Administrator Privileges & Capture Modes

NetPulse launches cleanly as a standard user (`asInvoker`) so you can immediately browse historical usage, inspect live TCP/UDP sockets, or explore **Demo Mode**. For full OS-level capabilities:

- **Live ETW (Admin):** Uses Event Tracing for Windows (`KernelTraceEventParser.Keywords.NetworkTCPIP`) to count exact TCP/UDP bytes per Process ID across IPv4 and IPv6.
- **Windows Firewall Blocking:** Requires Administrator privileges to add or remove `NetPulse Firewall` rules in Windows Defender Firewall. Use the built-in **"Restart as Administrator"** button in the top banner whenever needed.

---

## Download & Build

### Download Prebuilt Windows Executable

Every push to `main` builds a self-contained single-file `NetPulse.exe` (`win-x64`) via GitHub Actions:

1. Open the [**Actions** tab](https://github.com/DesignKF/NetPulse/actions/workflows/ci.yml).
2. Select the latest green **Build and Test NetPulse** workflow run.
3. Download the **`NetPulse-win-x64`** artifact and run `NetPulse.exe` on Windows 11 / Windows 10 (x64).

### Build from Source (Windows 10 / 11 with .NET 8 SDK)

```powershell
git clone https://github.com/DesignKF/NetPulse.git
cd NetPulse

# Run tests
dotnet test tests/NetPulse.Core.Tests/NetPulse.Core.Tests.csproj -c Release

# Build and run the desktop app
dotnet run --project src/NetPulse.App/NetPulse.App.csproj -c Release

# Or publish a single-file self-contained executable
dotnet publish src/NetPulse.App/NetPulse.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

---

## License

MIT License — see [LICENSE](LICENSE).

using System.Collections.Concurrent;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Core.Services;

public sealed class SimulatedNetworkMonitor : INetworkTrafficMonitor, IConnectionInspector
{
    private sealed record SimulatedAppProfile(
        int Pid,
        string ProcessName,
        string ExePath,
        string DisplayName,
        string Publisher,
        long BaseDownBps,
        long BaseUpBps,
        double Phase,
        bool Spiky,
        string RemoteIp,
        string RemoteHost,
        int RemotePort,
        string Protocol);

    private static readonly SimulatedAppProfile[] BaseProfiles =
    [
        new(1420, "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome", "Google LLC", 2_450_000, 320_000, 0.0, true, "142.250.190.78", "youtube.com", 443, "TCPv4"),
        new(3812, "msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "Microsoft Edge", "Microsoft Corporation", 680_000, 110_000, 1.1, false, "204.79.197.200", "edge.microsoft.com", 443, "TCPv4"),
        new(5190, "Code", @"C:\Users\User\AppData\Local\Programs\Microsoft VS Code\Code.exe", "Visual Studio Code", "Microsoft Corporation", 210_000, 85_000, 2.3, false, "140.82.121.4", "api.github.com", 443, "TCPv4"),
        new(6424, "Spotify", @"C:\Users\User\AppData\Roaming\Spotify\Spotify.exe", "Spotify", "Spotify AB", 420_000, 18_000, 0.7, false, "35.186.224.25", "audio-ak.spotify.com", 443, "TCPv4"),
        new(7112, "Discord", @"C:\Users\User\AppData\Local\Discord\app-1.0.9163\Discord.exe", "Discord", "Discord Inc.", 310_000, 145_000, 1.8, false, "162.159.136.234", "gateway.discord.gg", 443, "UDPv4"),
        new(8820, "steam", @"C:\Program Files (x86)\Steam\steam.exe", "Steam Client", "Valve Corporation", 5_800_000, 240_000, 3.2, true, "155.133.248.34", "cdn.cloudflare.steamstatic.com", 443, "TCPv4"),
        new(9104, "OneDrive", @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", "Microsoft OneDrive", "Microsoft Corporation", 140_000, 790_000, 2.9, true, "13.107.42.12", "onedrive.live.com", 443, "TCPv4"),
        new(1124, "svchost", @"C:\Windows\System32\svchost.exe", "Windows Delivery Optimization", "Microsoft Corporation", 390_000, 62_000, 4.1, false, "20.190.159.0", "fe3cr.delivery.mp.microsoft.com", 443, "TCPv4"),
        new(9640, "ms-teams", @"C:\Program Files\WindowsApps\MSTeams\ms-teams.exe", "Microsoft Teams", "Microsoft Corporation", 490_000, 410_000, 5.0, false, "52.113.194.132", "teams.microsoft.com", 3478, "UDPv4"),
        new(10412, "wsl", @"C:\Windows\System32\wsl.exe", "Windows Subsystem for Linux", "Microsoft Corporation", 95_000, 42_000, 3.7, false, "151.101.1.69", "archive.ubuntu.com", 443, "TCPv4")
    ];

    private readonly ConcurrentDictionary<string, byte> _blockedExePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _throttledExePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AppPriorityLevel> _priorities = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _blockedRemoteIps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _terminatedConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SimulatedAppProfile> _dynamicProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Random _random = new();
    private double _tickCounter;
    private volatile bool _lockdownActive;
    private int _unknownCounter;

    public string ModeName => "Demo Mode (Simulated)";
    public bool IsRunning { get; private set; }
    public bool ExcludeLoopbackTraffic { get; set; } = true;

    public void SetBlockedPaths(IEnumerable<string> blockedPaths)
    {
        _blockedExePaths.Clear();
        foreach (var path in blockedPaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                _blockedExePaths[path] = 1;
            }
        }
    }

    public void SetLockdown(bool enabled) => _lockdownActive = enabled;

    public void SetThrottles(IReadOnlyDictionary<string, long> limitsBytesPerSec)
    {
        _throttledExePaths.Clear();
        foreach (var kvp in limitsBytesPerSec)
        {
            if (kvp.Value > 0)
            {
                _throttledExePaths[kvp.Key] = kvp.Value;
            }
        }
    }

    public void SetPriorities(IReadOnlyDictionary<string, AppPriorityLevel> priorities)
    {
        _priorities.Clear();
        foreach (var kvp in priorities)
        {
            if (kvp.Value != AppPriorityLevel.Normal)
            {
                _priorities[kvp.Key] = kvp.Value;
            }
        }
    }

    public void SetBlockedRemoteIps(IEnumerable<string> remoteIps)
    {
        _blockedRemoteIps.Clear();
        foreach (var ip in remoteIps)
        {
            if (!string.IsNullOrWhiteSpace(ip))
            {
                _blockedRemoteIps[ip.Trim()] = 1;
            }
        }
    }

    public bool TerminateSimulatedConnection(ActiveConnection connection)
    {
        var key = BuildConnKey(connection.ExePath, connection.Protocol, connection.RemoteAddress, connection.RemotePort);
        _terminatedConnections[key] = DateTime.UtcNow.AddSeconds(15);
        return true;
    }

    public string InjectUnknownApp()
    {
        var idx = Interlocked.Increment(ref _unknownCounter);
        var exePath = idx == 1
            ? @"C:\ProgramData\TelemetryAgent\telemetry-sync.exe"
            : $@"C:\ProgramData\UnknownApp{idx}\updater-{idx}.exe";
        var displayName = idx == 1 ? "Telemetry Sync Agent" : $"Unknown Updater #{idx}";
        var procName = Path.GetFileNameWithoutExtension(exePath);

        _dynamicProfiles[exePath] = new SimulatedAppProfile(
            12000 + idx,
            procName,
            exePath,
            displayName,
            "Unverified Publisher",
            180_000,
            95_000,
            idx * 0.5,
            false,
            "198.51.100.42",
            "telemetry.unknown-example.net",
            443,
            "TCPv4");

        return exePath;
    }

    public void Start() => IsRunning = true;

    public void Stop() => IsRunning = false;

    public IReadOnlyList<ProcessTrafficDelta> DrainDeltas()
    {
        if (!IsRunning || _lockdownActive)
        {
            return Array.Empty<ProcessTrafficDelta>();
        }

        _tickCounter += 0.35;
        var allProfiles = BaseProfiles.Concat(_dynamicProfiles.Values).ToList();
        var deltas = new List<ProcessTrafficDelta>(allProfiles.Count);

        foreach (var profile in allProfiles)
        {
            if (_blockedExePaths.ContainsKey(profile.ExePath) ||
                _blockedRemoteIps.ContainsKey(profile.RemoteIp))
            {
                continue;
            }

            var wave = 0.55 + 0.45 * Math.Sin(_tickCounter + profile.Phase);
            var burst = profile.Spiky && _random.NextDouble() > 0.78
                ? 1.6 + _random.NextDouble() * 1.4
                : 0.8 + _random.NextDouble() * 0.4;

            double priorityFactor = _priorities.TryGetValue(profile.ExePath, out var prio)
                ? prio switch
                {
                    AppPriorityLevel.Low => 0.65,
                    AppPriorityLevel.High => 1.20,
                    AppPriorityLevel.Critical => 1.35,
                    _ => 1.0
                }
                : 1.0;

            var down = (long)(profile.BaseDownBps * wave * burst * priorityFactor);
            var up = (long)(profile.BaseUpBps * wave * (0.75 + _random.NextDouble() * 0.5) * priorityFactor);

            if (_throttledExePaths.TryGetValue(profile.ExePath, out var limitBps) && limitBps > 0)
            {
                up = Math.Min(up, limitBps);
                down = Math.Min(down, limitBps * 2);
            }

            deltas.Add(new ProcessTrafficDelta(
                profile.Pid,
                profile.ProcessName,
                profile.ExePath,
                profile.DisplayName,
                profile.Publisher,
                Math.Max(0, down),
                Math.Max(0, up)));
        }

        return deltas;
    }

    public NetworkInterfaceInfo GetPrimaryInterface() => new()
    {
        Name = "Wi-Fi 6E (Simulated)",
        Description = "Intel(R) Wi-Fi 6E AX211 160MHz",
        InterfaceType = "Wireless80211",
        IPv4Address = "192.168.1.42",
        IPv6Address = "fe80::2a1f:4c9d:88e2:102b",
        SpeedBitsPerSecond = 1_200_000_000,
        IsUp = true
    };

    public IReadOnlyList<ActiveConnection> GetActiveConnections()
    {
        var nowUtc = DateTime.UtcNow;
        var allProfiles = BaseProfiles.Concat(_dynamicProfiles.Values).ToList();
        var connections = new List<ActiveConnection>(allProfiles.Count * 2);
        var basePort = 51200;

        foreach (var profile in allProfiles)
        {
            var mainKey = BuildConnKey(profile.ExePath, profile.Protocol, profile.RemoteIp, profile.RemotePort);
            if (!IsTerminated(mainKey, nowUtc))
            {
                var isBlocked = _lockdownActive ||
                                _blockedExePaths.ContainsKey(profile.ExePath) ||
                                _blockedRemoteIps.ContainsKey(profile.RemoteIp);
                connections.Add(new ActiveConnection
                {
                    ProcessId = profile.Pid,
                    ProcessName = profile.ProcessName,
                    DisplayName = profile.DisplayName,
                    ExePath = profile.ExePath,
                    Protocol = profile.Protocol,
                    LocalAddress = "192.168.1.42",
                    LocalPort = basePort,
                    RemoteAddress = profile.RemoteIp,
                    RemotePort = profile.RemotePort,
                    RemoteHostname = profile.RemoteHost,
                    State = profile.Protocol.StartsWith("UDP", StringComparison.Ordinal) ? "Active" : "ESTABLISHED",
                    IsBlocked = isBlocked
                });
            }
            basePort++;

            if (profile.Spiky)
            {
                var edgeKey = BuildConnKey(profile.ExePath, "TCPv4", "104.18.32.47", 443);
                if (!IsTerminated(edgeKey, nowUtc))
                {
                    var isEdgeBlocked = _lockdownActive ||
                                        _blockedExePaths.ContainsKey(profile.ExePath) ||
                                        _blockedRemoteIps.ContainsKey("104.18.32.47");
                    connections.Add(new ActiveConnection
                    {
                        ProcessId = profile.Pid,
                        ProcessName = profile.ProcessName,
                        DisplayName = profile.DisplayName,
                        ExePath = profile.ExePath,
                        Protocol = "TCPv4",
                        LocalAddress = "192.168.1.42",
                        LocalPort = basePort,
                        RemoteAddress = "104.18.32.47",
                        RemotePort = 443,
                        RemoteHostname = "cloudflare-edge.net",
                        State = isEdgeBlocked ? "SYN_SENT" : "ESTABLISHED",
                        IsBlocked = isEdgeBlocked
                    });
                }
                basePort++;
            }
        }

        return connections;
    }

    private bool IsTerminated(string key, DateTime nowUtc)
    {
        if (!_terminatedConnections.TryGetValue(key, out var expiresAt))
        {
            return false;
        }

        if (expiresAt <= nowUtc)
        {
            _terminatedConnections.TryRemove(key, out _);
            return false;
        }

        return true;
    }

    private static string BuildConnKey(string exePath, string protocol, string remoteIp, int remotePort) =>
        $"{exePath}|{protocol}|{remoteIp}|{remotePort}";

    public void Dispose() => Stop();
}

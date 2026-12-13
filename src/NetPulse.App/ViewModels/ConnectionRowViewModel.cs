using System.Windows.Media;
using NetPulse.App.Services;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.App.ViewModels;

public sealed class ConnectionRowViewModel
{
    public ActiveConnection Source { get; init; } = new();
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Protocol { get; init; } = string.Empty;
    public string LocalEndpoint { get; init; } = string.Empty;
    public string RemoteAddress { get; init; } = string.Empty;
    public int RemotePort { get; init; }
    public string RemoteEndpoint { get; init; } = string.Empty;
    public string RemoteHostDisplay { get; init; } = string.Empty;
    public NetworkZone Zone { get; init; }
    public string ZoneLabel { get; init; } = "Any";
    public string State { get; init; } = string.Empty;
    public bool IsBlocked { get; init; }

    public bool IsEstablished => string.Equals(State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase);
    public bool IsListening => string.Equals(State, "LISTEN", StringComparison.OrdinalIgnoreCase);
    public bool IsInternetZone => Zone == NetworkZone.Internet;

    public static ConnectionRowViewModel FromModel(ActiveConnection model, AppIconCache iconCache) => new()
    {
        Source = model,
        ProcessId = model.ProcessId,
        ProcessName = model.ProcessName,
        DisplayName = model.DisplayName,
        ExePath = model.ExePath,
        Icon = iconCache.GetIcon(model.ExePath),
        Protocol = model.Protocol,
        LocalEndpoint = model.LocalEndpoint,
        RemoteAddress = model.RemoteAddress,
        RemotePort = model.RemotePort,
        RemoteEndpoint = model.RemoteEndpoint,
        RemoteHostDisplay = model.RemoteHostDisplay,
        Zone = model.Zone,
        ZoneLabel = model.ZoneLabel,
        State = model.State,
        IsBlocked = model.IsBlocked
    };
}

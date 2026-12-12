using System.Windows.Media;
using NetPulse.App.Services;
using NetPulse.Core.Models;

namespace NetPulse.App.ViewModels;

public sealed class ConnectionRowViewModel
{
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExePath { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public string Protocol { get; init; } = string.Empty;
    public string LocalEndpoint { get; init; } = string.Empty;
    public string RemoteAddress { get; init; } = string.Empty;
    public string RemoteEndpoint { get; init; } = string.Empty;
    public string RemoteHostDisplay { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public bool IsBlocked { get; init; }

    public bool IsEstablished => string.Equals(State, "ESTABLISHED", StringComparison.OrdinalIgnoreCase);
    public bool IsListening => string.Equals(State, "LISTEN", StringComparison.OrdinalIgnoreCase);

    public static ConnectionRowViewModel FromModel(ActiveConnection model, AppIconCache iconCache) => new()
    {
        ProcessId = model.ProcessId,
        ProcessName = model.ProcessName,
        DisplayName = model.DisplayName,
        ExePath = model.ExePath,
        Icon = iconCache.GetIcon(model.ExePath),
        Protocol = model.Protocol,
        LocalEndpoint = model.LocalEndpoint,
        RemoteAddress = model.RemoteAddress,
        RemoteEndpoint = model.RemoteEndpoint,
        RemoteHostDisplay = model.RemoteHostDisplay,
        State = model.State,
        IsBlocked = model.IsBlocked
    };
}

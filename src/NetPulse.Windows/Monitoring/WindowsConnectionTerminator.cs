using System.Net;
using System.Net.Sockets;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Windows.System;

namespace NetPulse.Windows.Monitoring;

public sealed class WindowsConnectionTerminator : IConnectionTerminator
{
    public bool TryTerminateConnection(ActiveConnection connection, out string message)
    {
        if (!OperatingSystem.IsWindows())
        {
            message = "Socket termination is only supported on Windows.";
            return false;
        }

        if (!ElevationHelper.IsAdministrator())
        {
            message = "Administrator privileges are required to terminate active TCP connections.";
            return false;
        }

        if (!string.Equals(connection.Protocol, "TCPv4", StringComparison.OrdinalIgnoreCase))
        {
            message = $"Direct termination via Windows IP Helper is supported for TCPv4 sockets ({connection.Protocol} cannot be forcefully closed; use Block IP or Block App instead).";
            return false;
        }

        if (!IPAddress.TryParse(connection.LocalAddress, out var localIp) ||
            localIp.AddressFamily != AddressFamily.InterNetwork ||
            !IPAddress.TryParse(connection.RemoteAddress, out var remoteIp) ||
            remoteIp.AddressFamily != AddressFamily.InterNetwork ||
            connection.RemotePort <= 0)
        {
            message = "Connection does not have valid IPv4 local and remote endpoints.";
            return false;
        }

        var row = new NativeIpHelper.MibTcpRow
        {
            State = NativeIpHelper.MibTcpStateDeleteTcb,
            LocalAddr = BitConverter.ToUInt32(localIp.GetAddressBytes(), 0),
            LocalPort = NativeIpHelper.ToNetworkPort(connection.LocalPort),
            RemoteAddr = BitConverter.ToUInt32(remoteIp.GetAddressBytes(), 0),
            RemotePort = NativeIpHelper.ToNetworkPort(connection.RemotePort)
        };

        uint result = NativeIpHelper.SetTcpEntry(ref row);
        if (result == 0)
        {
            message = $"Terminated TCPv4 connection {connection.LocalEndpoint} → {connection.RemoteEndpoint}.";
            return true;
        }

        message = $"Windows SetTcpEntry returned error code {result}. The socket may have already closed.";
        return false;
    }
}

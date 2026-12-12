using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetPulse.Core.Models;

namespace NetPulse.Windows.Monitoring;

public static class NetworkInterfaceHelper
{
    public static NetworkInterfaceInfo GetPrimaryInterface()
    {
        try
        {
            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0)
                .ThenByDescending(n => n.GetIPv4Statistics().BytesReceived + n.GetIPv4Statistics().BytesSent)
                .ToList();

            var nic = candidates.FirstOrDefault();
            if (nic is null)
            {
                return new NetworkInterfaceInfo();
            }

            var ipProps = nic.GetIPProperties();
            var ipv4 = ipProps.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?
                .Address.ToString() ?? "-";
            var ipv6 = ipProps.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6)?
                .Address.ToString() ?? "-";

            return new NetworkInterfaceInfo
            {
                Name = nic.Name,
                Description = nic.Description,
                InterfaceType = nic.NetworkInterfaceType.ToString(),
                IPv4Address = ipv4,
                IPv6Address = ipv6,
                SpeedBitsPerSecond = nic.Speed,
                IsUp = nic.OperationalStatus == OperationalStatus.Up
            };
        }
        catch
        {
            return new NetworkInterfaceInfo();
        }
    }
}

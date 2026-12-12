using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Windows.Monitoring;

public sealed class WindowsConnectionInspector : IConnectionInspector
{
    private readonly IProcessMetadataProvider _processMetadata;
    private readonly IDnsResolver _dnsResolver;
    private readonly ISettingsService _settingsService;
    private readonly ConcurrentDictionary<string, byte> _inFlightDns = new(StringComparer.OrdinalIgnoreCase);

    public WindowsConnectionInspector(
        IProcessMetadataProvider processMetadata,
        IDnsResolver dnsResolver,
        ISettingsService settingsService)
    {
        _processMetadata = processMetadata;
        _dnsResolver = dnsResolver;
        _settingsService = settingsService;
    }

    public IReadOnlyList<ActiveConnection> GetActiveConnections()
    {
        var results = new List<ActiveConnection>(128);
        var resolveHostnames = _settingsService.Load().ResolveHostnames;

        try
        {
            ReadTcp4(results, resolveHostnames);
            ReadTcp6(results, resolveHostnames);
            ReadUdp4(results);
            ReadUdp6(results);
        }
        catch
        {
            // Keep UI stable if OS table enumeration encounters a transient error.
        }

        return results;
    }

    private void ReadTcp4(List<ActiveConnection> list, bool resolveHostnames)
    {
        var rows = ReadTable<NativeIpHelper.MibTcpRowOwnerPid>(
            (ptr, ref size) => NativeIpHelper.GetExtendedTcpTable(
                ptr, ref size, false, NativeIpHelper.AfInet, NativeIpHelper.TcpTableOwnerPidAll, 0));

        foreach (var row in rows)
        {
            var meta = _processMetadata.Resolve(row.OwningPid);
            var remoteIp = NativeIpHelper.ConvertIPv4(row.RemoteAddr);
            var remotePort = NativeIpHelper.ConvertPort(row.RemotePort);
            var hostname = ResolveHostnameNonBlocking(remoteIp, resolveHostnames);

            list.Add(new ActiveConnection
            {
                ProcessId = row.OwningPid,
                ProcessName = meta.ProcessName,
                DisplayName = meta.DisplayName,
                ExePath = meta.ExePath,
                Protocol = "TCPv4",
                LocalAddress = NativeIpHelper.ConvertIPv4(row.LocalAddr),
                LocalPort = NativeIpHelper.ConvertPort(row.LocalPort),
                RemoteAddress = remoteIp,
                RemotePort = remotePort,
                RemoteHostname = hostname,
                State = NativeIpHelper.FormatTcpState(row.State)
            });
        }
    }

    private void ReadTcp6(List<ActiveConnection> list, bool resolveHostnames)
    {
        var rows = ReadTable<NativeIpHelper.MibTcp6RowOwnerPid>(
            (ptr, ref size) => NativeIpHelper.GetExtendedTcpTable(
                ptr, ref size, false, NativeIpHelper.AfInet6, NativeIpHelper.TcpTableOwnerPidAll, 0));

        foreach (var row in rows)
        {
            var meta = _processMetadata.Resolve(row.OwningPid);
            var remoteIp = NativeIpHelper.ConvertIPv6(row.RemoteAddr);
            var remotePort = NativeIpHelper.ConvertPort(row.RemotePort);
            var hostname = ResolveHostnameNonBlocking(remoteIp, resolveHostnames);

            list.Add(new ActiveConnection
            {
                ProcessId = row.OwningPid,
                ProcessName = meta.ProcessName,
                DisplayName = meta.DisplayName,
                ExePath = meta.ExePath,
                Protocol = "TCPv6",
                LocalAddress = NativeIpHelper.ConvertIPv6(row.LocalAddr),
                LocalPort = NativeIpHelper.ConvertPort(row.LocalPort),
                RemoteAddress = remoteIp,
                RemotePort = remotePort,
                RemoteHostname = hostname,
                State = NativeIpHelper.FormatTcpState(row.State)
            });
        }
    }

    private void ReadUdp4(List<ActiveConnection> list)
    {
        var rows = ReadTable<NativeIpHelper.MibUdpRowOwnerPid>(
            (ptr, ref size) => NativeIpHelper.GetExtendedUdpTable(
                ptr, ref size, false, NativeIpHelper.AfInet, NativeIpHelper.UdpTableOwnerPid, 0));

        foreach (var row in rows)
        {
            var meta = _processMetadata.Resolve(row.OwningPid);
            list.Add(new ActiveConnection
            {
                ProcessId = row.OwningPid,
                ProcessName = meta.ProcessName,
                DisplayName = meta.DisplayName,
                ExePath = meta.ExePath,
                Protocol = "UDPv4",
                LocalAddress = NativeIpHelper.ConvertIPv4(row.LocalAddr),
                LocalPort = NativeIpHelper.ConvertPort(row.LocalPort),
                RemoteAddress = "*",
                RemotePort = 0,
                RemoteHostname = "*",
                State = "Active"
            });
        }
    }

    private void ReadUdp6(List<ActiveConnection> list)
    {
        var rows = ReadTable<NativeIpHelper.MibUdp6RowOwnerPid>(
            (ptr, ref size) => NativeIpHelper.GetExtendedUdpTable(
                ptr, ref size, false, NativeIpHelper.AfInet6, NativeIpHelper.UdpTableOwnerPid, 0));

        foreach (var row in rows)
        {
            var meta = _processMetadata.Resolve(row.OwningPid);
            list.Add(new ActiveConnection
            {
                ProcessId = row.OwningPid,
                ProcessName = meta.ProcessName,
                DisplayName = meta.DisplayName,
                ExePath = meta.ExePath,
                Protocol = "UDPv6",
                LocalAddress = NativeIpHelper.ConvertIPv6(row.LocalAddr),
                LocalPort = NativeIpHelper.ConvertPort(row.LocalPort),
                RemoteAddress = "*",
                RemotePort = 0,
                RemoteHostname = "*",
                State = "Active"
            });
        }
    }

    private string ResolveHostnameNonBlocking(string remoteIp, bool resolveHostnames)
    {
        var cached = _dnsResolver.TryGetCached(remoteIp);
        if (cached is not null)
        {
            return cached;
        }

        if (resolveHostnames && _inFlightDns.TryAdd(remoteIp, 1))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _dnsResolver.ResolveAsync(remoteIp).ConfigureAwait(false);
                }
                finally
                {
                    _inFlightDns.TryRemove(remoteIp, out _);
                }
            });
        }

        return remoteIp;
    }

    private delegate uint TableFetchDelegate(IntPtr buffer, ref int size);

    private static List<TRow> ReadTable<TRow>(TableFetchDelegate fetcher) where TRow : struct
    {
        int bufferSize = 0;
        _ = fetcher(IntPtr.Zero, ref bufferSize);
        if (bufferSize <= 4)
        {
            return new List<TRow>();
        }

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            uint ret = fetcher(buffer, ref bufferSize);
            if (ret == NativeIpHelper.ErrorInsufficientBuffer)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = Marshal.AllocHGlobal(bufferSize);
                ret = fetcher(buffer, ref bufferSize);
            }

            if (ret != 0)
            {
                return new List<TRow>();
            }

            int numEntries = Marshal.ReadInt32(buffer);
            var rows = new List<TRow>(Math.Max(0, numEntries));
            int rowSize = Marshal.SizeOf<TRow>();
            IntPtr rowPtr = IntPtr.Add(buffer, sizeof(int));

            for (int i = 0; i < numEntries; i++)
            {
                rows.Add(Marshal.PtrToStructure<TRow>(rowPtr));
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }

            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

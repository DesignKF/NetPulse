using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;

namespace NetPulse.Windows.System;

public sealed class WindowsProcessMetadataProvider : IProcessMetadataProvider
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly ConcurrentDictionary<int, CachedProc> _pidCache = new();
    private readonly ConcurrentDictionary<string, ProcessMetadata> _pathCache = new(StringComparer.OrdinalIgnoreCase);

    public ProcessMetadata Resolve(int pid)
    {
        if (pid == 0)
        {
            return new ProcessMetadata(0, "Idle", "System::Idle", "System Idle Process", "Microsoft Corporation");
        }

        if (pid == 4)
        {
            return new ProcessMetadata(4, "System", "System::Kernel", "Windows Kernel & System", "Microsoft Corporation");
        }

        if (_pidCache.TryGetValue(pid, out var cached) &&
            DateTime.UtcNow - cached.ResolvedAtUtc < TimeSpan.FromSeconds(30))
        {
            return cached.Metadata;
        }

        string processName = $"PID {pid}";
        string exePath = $"pid://{pid}";

        try
        {
            var path = TryQueryImagePath(pid);
            if (!string.IsNullOrWhiteSpace(path))
            {
                exePath = path;
                processName = Path.GetFileNameWithoutExtension(path);
            }
            else
            {
                using var proc = Process.GetProcessById(pid);
                processName = proc.ProcessName;
                exePath = $"process://{processName}";
            }
        }
        catch
        {
            // Process may have exited between event emission and resolution.
            if (_pidCache.TryGetValue(pid, out var stale))
            {
                return stale.Metadata;
            }
        }

        var metadata = BuildMetadata(pid, processName, exePath);
        if (_pidCache.Count > 2048)
        {
            _pidCache.Clear();
        }

        _pidCache[pid] = new CachedProc(metadata, DateTime.UtcNow);
        return metadata;
    }

    public ProcessMetadata ResolveFromPath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new ProcessMetadata(-1, "Unknown", string.Empty, "Unknown Application", string.Empty);
        }

        if (_pathCache.TryGetValue(exePath, out var cached))
        {
            return cached;
        }

        var procName = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrWhiteSpace(procName))
        {
            procName = exePath;
        }

        return BuildMetadata(-1, procName, exePath);
    }

    private ProcessMetadata BuildMetadata(int pid, string processName, string exePath)
    {
        if (_pathCache.TryGetValue(exePath, out var fromPath))
        {
            return fromPath with { ProcessId = pid };
        }

        var displayName = processName;
        var publisher = string.Empty;

        if (!exePath.StartsWith("System::", StringComparison.Ordinal) &&
            !exePath.StartsWith("pid://", StringComparison.Ordinal) &&
            !exePath.StartsWith("process://", StringComparison.Ordinal) &&
            File.Exists(exePath))
        {
            try
            {
                var versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(versionInfo.FileDescription))
                {
                    displayName = versionInfo.FileDescription.Trim();
                }
                else if (!string.IsNullOrWhiteSpace(versionInfo.ProductName))
                {
                    displayName = versionInfo.ProductName.Trim();
                }

                if (!string.IsNullOrWhiteSpace(versionInfo.CompanyName))
                {
                    publisher = versionInfo.CompanyName.Trim();
                }
            }
            catch
            {
                // Ignore unreadable version info.
            }
        }

        var meta = new ProcessMetadata(pid, processName, exePath, displayName, publisher);
        if (_pathCache.Count > 2048)
        {
            _pathCache.Clear();
        }

        _pathCache[exePath] = meta;
        return meta;
    }

    private static string? TryQueryImagePath(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            if (QueryFullProcessImageName(handle, 0, buffer, ref size) && size > 0)
            {
                return new string(buffer, 0, (int)size);
            }
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private sealed record CachedProc(ProcessMetadata Metadata, DateTime ResolvedAtUtc);
}

using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Services;

namespace NetPulse.Windows.System;

public sealed class RegistryStartupManager : IStartupManager
{
    private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "NetPulse";
    private const string ScheduledTaskName = "NetPulseAutoStart";

    public bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (QueryScheduledTaskExists())
        {
            return true;
        }

        return HasLegacyRegistryRunEntry();
    }

    public void SetEnabled(bool enabled, string executablePath, string? arguments = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (enabled)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                throw new ArgumentException("Executable path is required to enable Windows startup.", nameof(executablePath));
            }

            if (ElevationHelper.IsAdministrator())
            {
                RegisterElevatedScheduledTask(executablePath, arguments);
                RemoveLegacyRegistryRunEntry();
            }
            else
            {
                SetLegacyRegistryRunEntry(executablePath, arguments);
            }
        }
        else
        {
            DeleteScheduledTask();
            RemoveLegacyRegistryRunEntry();
        }
    }

    private static bool QueryScheduledTaskExists()
    {
        var (exitCode, _) = RunSchtasks($"/Query /TN \"{ScheduledTaskName}\"", timeoutMs: 3000);
        return exitCode == 0;
    }

    private static void RegisterElevatedScheduledTask(string executablePath, string? arguments)
    {
        var userSid = GetCurrentUserSid();
        var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(executablePath, userSid, arguments);
        var tempXmlPath = Path.Combine(Path.GetTempPath(), $"netpulse-task-{Guid.NewGuid():N}.xml");

        try
        {
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
            var (exitCode, stderr) = RunSchtasks($"/Create /TN \"{ScheduledTaskName}\" /XML \"{tempXmlPath}\" /F", timeoutMs: 10000);
            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? $"Failed to register elevated startup task (exit code {exitCode})."
                        : stderr.Trim());
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                {
                    File.Delete(tempXmlPath);
                }
            }
            catch
            {
                // Ignore temporary file cleanup failures.
            }
        }
    }

    private static void DeleteScheduledTask()
    {
        _ = RunSchtasks($"/Delete /TN \"{ScheduledTaskName}\" /F", timeoutMs: 5000);
    }

    private static string? GetCurrentUserSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasLegacyRegistryRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void SetLegacyRegistryRunEntry(string executablePath, string? arguments)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        var value = string.IsNullOrWhiteSpace(arguments)
            ? $"\"{executablePath}\""
            : $"\"{executablePath}\" {arguments.Trim()}";
        key?.SetValue(AppValueName, value, RegistryValueKind.String);
    }

    private static void RemoveLegacyRegistryRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static (int ExitCode, string StdErr) RunSchtasks(string arguments, int timeoutMs)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.Start();
            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();

            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "schtasks.exe timed out.");
            }

            _ = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return (process.ExitCode, stderr);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

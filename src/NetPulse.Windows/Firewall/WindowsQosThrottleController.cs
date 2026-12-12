using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;
using NetPulse.Windows.System;

namespace NetPulse.Windows.Firewall;

public sealed class WindowsQosThrottleController : IBandwidthThrottleController
{
    private const string PolicyPrefix = "NetPulse_Throttle_";

    public ThrottleCapability GetCapability()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ThrottleCapability(ThrottleSupportStatus.UnsupportedEdition, "Windows QoS policies are only available on Windows.");
        }

        if (!ElevationHelper.IsAdministrator())
        {
            return new ThrottleCapability(
                ThrottleSupportStatus.RequiresAdmin,
                "Administrator privileges are required to manage Windows QoS bandwidth limits.");
        }

        var edition = ReadWindowsEditionId();
        if (!string.IsNullOrWhiteSpace(edition) &&
            (edition.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
             edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase)))
        {
            return new ThrottleCapability(
                ThrottleSupportStatus.UnsupportedEdition,
                $"Windows {edition} ignores outbound NetQoS throttle policies (requires Windows Pro/Enterprise/Education).");
        }

        return new ThrottleCapability(
            ThrottleSupportStatus.Supported,
            "Windows QoS Outbound Policy (ActiveStore) ready.");
    }

    public async Task<IReadOnlyList<AppThrottleRule>> GetManagedThrottlesAsync(CancellationToken ct = default)
    {
        if (!GetCapability().CanApply)
        {
            return Array.Empty<AppThrottleRule>();
        }

        const string script = """
            Get-NetQosPolicy -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like 'NetPulse_Throttle_*' } |
            Select-Object Name, AppPathNameMatchCondition, ThrottleRateActionBitsPerSecond |
            ConvertTo-Json -Compress
            """;

        var output = await RunPowerShellAsync(script, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
        {
            return Array.Empty<AppThrottleRule>();
        }

        var list = new List<AppThrottleRule>();
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    AddFromJson(el, list);
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddFromJson(doc.RootElement, list);
            }
        }
        catch
        {
            // Ignore malformed JSON from empty PowerShell output.
        }

        return list;
    }

    public async Task SetAppThrottleAsync(
        string exePath,
        string displayName,
        long bytesPerSecondLimit,
        CancellationToken ct = default)
    {
        var cap = GetCapability();
        if (cap.Status == ThrottleSupportStatus.RequiresAdmin)
        {
            throw new UnauthorizedAccessException(cap.Message);
        }
        if (cap.Status == ThrottleSupportStatus.UnsupportedEdition)
        {
            throw new NotSupportedException(cap.Message);
        }

        var policyName = BuildPolicyName(exePath);
        var escapedPolicy = UpdateScriptBuilder.EscapePsSingleQuoted(policyName);
        var escapedPath = UpdateScriptBuilder.EscapePsSingleQuoted(exePath);

        string script;
        if (bytesPerSecondLimit <= 0)
        {
            script = $"Remove-NetQosPolicy -Name '{escapedPolicy}' -PolicyStore ActiveStore -Confirm:$false -ErrorAction SilentlyContinue";
        }
        else
        {
            long bitsPerSecond = Math.Max(8_192, bytesPerSecondLimit * 8L);
            script = $"""
                Remove-NetQosPolicy -Name '{escapedPolicy}' -PolicyStore ActiveStore -Confirm:$false -ErrorAction SilentlyContinue
                New-NetQosPolicy -Name '{escapedPolicy}' -AppPathNameMatchCondition '{escapedPath}' -ThrottleRateActionBitsPerSecond {bitsPerSecond} -PolicyStore ActiveStore -NetworkProfile All | Out-Null
                """;
        }

        await RunPowerShellAsync(script, ct).ConfigureAwait(false);
    }

    public Task RemoveAppThrottleAsync(string exePath, CancellationToken ct = default) =>
        SetAppThrottleAsync(exePath, Path.GetFileNameWithoutExtension(exePath), 0, ct);

    public async Task ClearAllThrottlesAsync(CancellationToken ct = default)
    {
        var cap = GetCapability();
        if (!cap.CanApply)
        {
            return;
        }

        const string script = """
            Get-NetQosPolicy -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like 'NetPulse_Throttle_*' } |
            Remove-NetQosPolicy -Confirm:$false -ErrorAction SilentlyContinue
            """;

        await RunPowerShellAsync(script, ct).ConfigureAwait(false);
    }

    private static void AddFromJson(JsonElement el, List<AppThrottleRule> list)
    {
        var path = el.TryGetProperty("AppPathNameMatchCondition", out var p) ? p.GetString() : null;
        long bps = el.TryGetProperty("ThrottleRateActionBitsPerSecond", out var r) && r.TryGetInt64(out var val) ? val / 8 : 0;
        if (!string.IsNullOrWhiteSpace(path) && bps > 0)
        {
            list.Add(new AppThrottleRule
            {
                ExePath = path,
                DisplayName = Path.GetFileNameWithoutExtension(path),
                LimitBytesPerSec = bps
            });
        }
    }

    private static string BuildPolicyName(string exePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(exePath.ToUpperInvariant()));
        return PolicyPrefix + Convert.ToHexString(hash)[..10];
    }

    private static string? ReadWindowsEditionId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue("EditionID") as string;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> RunPowerShellAsync(string script, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(stderr))
        {
            throw new InvalidOperationException(stderr.Trim());
        }

        return stdout.Trim();
    }
}

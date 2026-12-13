using System.Diagnostics;
using NetPulse.Core.Interfaces;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Windows.System;

public sealed class WindowsUpdateApplier : IUpdateApplier
{
    public bool ApplyUpdateAndRestart(
        string downloadedExecutablePath,
        bool runElevated,
        out string? errorMessage,
        UpdateAssetKind assetKind = UpdateAssetKind.StandaloneExecutable)
    {
        errorMessage = null;

        try
        {
            if (string.IsNullOrWhiteSpace(downloadedExecutablePath) || !File.Exists(downloadedExecutablePath))
            {
                errorMessage = "Downloaded update file could not be found.";
                return false;
            }

            if (!IsValidWindowsExecutable(downloadedExecutablePath))
            {
                errorMessage = "Downloaded update file is not a valid Windows executable.";
                return false;
            }

            var targetExePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
            {
                errorMessage = "Unable to locate the running NetPulse executable path.";
                return false;
            }

            var updatesDir = Path.GetDirectoryName(downloadedExecutablePath)
                ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NetPulse",
                    "Updates");
            Directory.CreateDirectory(updatesDir);

            var scriptPath = Path.Combine(updatesDir, "apply-update.ps1");
            var script = assetKind == UpdateAssetKind.InstallerExecutable
                ? UpdateScriptBuilder.BuildRunInstallerAndRestartScript(
                    Environment.ProcessId,
                    downloadedExecutablePath,
                    targetExePath,
                    runElevated)
                : UpdateScriptBuilder.BuildReplaceAndRestartScript(
                    Environment.ProcessId,
                    targetExePath,
                    downloadedExecutablePath,
                    runElevated);

            File.WriteAllText(scriptPath, script);

            bool needsWriteElevation = !ElevationHelper.IsAdministrator() && !IsDirectoryWritable(Path.GetDirectoryName(targetExePath)!);

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = needsWriteElevation,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            if (needsWriteElevation)
            {
                startInfo.Verb = "runas";
            }

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static bool IsValidWindowsExecutable(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length < 1024)
            {
                return false;
            }

            using var fs = File.OpenRead(filePath);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDirectoryWritable(string directoryPath)
    {
        try
        {
            var probe = Path.Combine(directoryPath, $".netpulse-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "test");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

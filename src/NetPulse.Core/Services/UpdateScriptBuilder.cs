namespace NetPulse.Core.Services;

public static class UpdateScriptBuilder
{
    public static string BuildReplaceAndRestartScript(
        int currentPid,
        string targetExePath,
        string stagedExePath,
        bool runElevated)
    {
        if (string.IsNullOrWhiteSpace(targetExePath))
            throw new ArgumentException("Target executable path is required.", nameof(targetExePath));
        if (string.IsNullOrWhiteSpace(stagedExePath))
            throw new ArgumentException("Staged executable path is required.", nameof(stagedExePath));

        var escapedTarget = EscapePsSingleQuoted(targetExePath);
        var escapedStaged = EscapePsSingleQuoted(stagedExePath);
        var escapedBackup = EscapePsSingleQuoted(targetExePath + ".bak");
        var launchCmd = runElevated
            ? "Start-Process -FilePath $target -Verb RunAs"
            : "Start-Process -FilePath $target";

        return $$"""
            $ErrorActionPreference = 'Stop'
            $targetPid = {{currentPid}}
            $target = '{{escapedTarget}}'
            $staged = '{{escapedStaged}}'
            $backup = '{{escapedBackup}}'

            for ($i = 0; $i -lt 60; $i++) {
                $proc = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 500
            }

            $replaced = $false
            for ($attempt = 0; $attempt -lt 15; $attempt++) {
                try {
                    if (Test-Path -LiteralPath $backup) {
                        Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
                    }
                    if (Test-Path -LiteralPath $target) {
                        Move-Item -LiteralPath $target -Destination $backup -Force
                    }
                    Copy-Item -LiteralPath $staged -Destination $target -Force
                    Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue
                    $replaced = $true
                    break
                }
                catch {
                    if (Test-Path -LiteralPath $backup) {
                        if (Test-Path -LiteralPath $target) {
                            Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
                        }
                        Move-Item -LiteralPath $backup -Destination $target -Force -ErrorAction SilentlyContinue
                    }
                    Start-Sleep -Milliseconds 500
                }
            }

            if ($replaced) {
                Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
                {{launchCmd}}
            }
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;
    }

    public static string BuildRunInstallerAndRestartScript(
        int currentPid,
        string installerExePath,
        string relaunchExePath,
        bool runElevated)
    {
        if (string.IsNullOrWhiteSpace(installerExePath))
            throw new ArgumentException("Installer executable path is required.", nameof(installerExePath));
        if (string.IsNullOrWhiteSpace(relaunchExePath))
            throw new ArgumentException("Relaunch executable path is required.", nameof(relaunchExePath));

        var escapedInstaller = EscapePsSingleQuoted(installerExePath);
        var escapedRelaunch = EscapePsSingleQuoted(relaunchExePath);
        var launchCmd = runElevated
            ? "Start-Process -FilePath $relaunch -Verb RunAs"
            : "Start-Process -FilePath $relaunch";

        return $$"""
            $ErrorActionPreference = 'Continue'
            $targetPid = {{currentPid}}
            $installer = '{{escapedInstaller}}'
            $relaunch = '{{escapedRelaunch}}'

            for ($i = 0; $i -lt 60; $i++) {
                $proc = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
                if (-not $proc) { break }
                Start-Sleep -Milliseconds 500
            }

            if (Test-Path -LiteralPath $installer) {
                $proc = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/CLOSEAPPLICATIONS','/SP-' -PassThru -Wait
                Remove-Item -LiteralPath $installer -Force -ErrorAction SilentlyContinue
            }

            if (Test-Path -LiteralPath $relaunch) {
                {{launchCmd}}
            }
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;
    }

    public static string EscapePsSingleQuoted(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);
}

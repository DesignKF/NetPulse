using System.Security;

namespace NetPulse.Core.Services;

public static class StartupTaskXmlBuilder
{
    public static string BuildLogonTaskXml(string executablePath, string? userSid = null, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));
        }

        var workingDir = ExtractDirectory(executablePath);
        var escapedCommand = EscapeXml(executablePath);
        var escapedWorkingDir = EscapeXml(workingDir);
        var escapedUserSid = string.IsNullOrWhiteSpace(userSid) ? null : EscapeXml(userSid);
        var escapedArgs = string.IsNullOrWhiteSpace(arguments) ? null : EscapeXml(arguments.Trim());

        var triggerUserLine = escapedUserSid is not null
            ? $"\n      <UserId>{escapedUserSid}</UserId>"
            : string.Empty;
        var principalUserLine = escapedUserSid is not null
            ? $"\n      <UserId>{escapedUserSid}</UserId>"
            : string.Empty;
        var argsBlock = escapedArgs is not null
            ? $"\n      <Arguments>{escapedArgs}</Arguments>"
            : string.Empty;
        var workingDirBlock = string.IsNullOrWhiteSpace(escapedWorkingDir)
            ? string.Empty
            : $"\n      <WorkingDirectory>{escapedWorkingDir}</WorkingDirectory>";

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Launches NetPulse automatically at Windows logon with administrator privileges.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>{triggerUserLine}
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">{principalUserLine}
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedCommand}</Command>{argsBlock}{workingDirBlock}
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static string ExtractDirectory(string executablePath)
    {
        int idx = executablePath.LastIndexOfAny(['\\', '/']);
        if (idx <= 0)
        {
            return string.Empty;
        }
        return idx == 2 && executablePath[1] == ':' ? executablePath[..3] : executablePath[..idx];
    }

    private static string EscapeXml(string value) =>
        SecurityElement.Escape(value) ?? value;
}

#ifndef AppVersion
  #define AppVersion "1.3.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist\installer"
#endif

[Setup]
AppId={{7E8E6C42-3A5B-4B94-9C4E-8F2D19A5E103}
AppName=NetPulse
AppVersion={#AppVersion}
AppVerName=NetPulse {#AppVersion}
AppPublisher=DesignKF
AppPublisherURL=https://github.com/DesignKF/NetPulse
AppSupportURL=https://github.com/DesignKF/NetPulse/issues
AppUpdatesURL=https://github.com/DesignKF/NetPulse/releases
DefaultDirName={autopf}\NetPulse
DefaultGroupName=NetPulse
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=NetPulse-Setup-{#AppVersion}-win-x64
SetupIconFile=..\src\NetPulse.App\Assets\NetPulseIcon.ico
UninstallDisplayIcon={app}\NetPulse.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
CloseApplications=yes
VersionInfoVersion={#AppVersion}.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "Start NetPulse automatically with Windows (minimized to system tray)"; GroupDescription: "Startup:"

[Files]
Source: "{#SourceDir}\NetPulse.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\NetPulse"; Filename: "{app}\NetPulse.exe"
Name: "{group}\{cm:UninstallProgram,NetPulse}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\NetPulse"; Filename: "{app}\NetPulse.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\NetPulse.exe"; Parameters: "--register-autostart"; Flags: runhidden waituntilterminated; Tasks: autostart
Filename: "{app}\NetPulse.exe"; Description: "{cm:LaunchProgram,NetPulse}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "schtasks.exe"; Parameters: "/Delete /TN NetPulseAutoStart /F"; Flags: runhidden; RunOnceId: "RemoveNetPulseAutoStart"

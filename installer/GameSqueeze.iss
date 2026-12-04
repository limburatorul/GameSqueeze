; GameSqueeze installer. Build:  dotnet publish -c Release -r win-x64 --self-contained true -o publish
;                              then compile this file with Inno Setup 6 (ISCC.exe).

#define AppName "GameSqueeze"
#define AppVersion "1.4.1"
#define AppExe "GameSqueeze.exe"

[Setup]
AppId={{7D3B6C1E-4F2A-4B8E-9C5D-2A1F0E6B9D47}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; The app compresses folders under Program Files, so it runs elevated anyway.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=Output
OutputBaseFilename=GameSqueeze-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile=..\icon\gamesqueeze.ico
UninstallDisplayName={#AppName}
; Closes a running GameSqueeze (it lives in the tray) before updating or uninstalling.
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start GameSqueeze with Windows (in the notification area), so game updates get recompressed automatically"; GroupDescription: "Startup:"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; The app owns the scheduled-task logic; these calls just toggle it and exit.
Filename: "{app}\{#AppExe}"; Parameters: "--set-autostart=on"; Flags: runhidden waituntilterminated; Tasks: autostart
Filename: "{app}\{#AppExe}"; Parameters: "--set-autostart=off"; Flags: runhidden waituntilterminated; Tasks: not autostart
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--set-autostart=off"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutoStart"
; The tray icon keeps the process alive after the window closes.
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden; RunOnceId: "KillGameSqueeze"

; User data (%LOCALAPPDATA%\GameSqueeze: analyses, settings, history) is deliberately kept on uninstall.

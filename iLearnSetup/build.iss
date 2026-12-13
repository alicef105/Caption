#ifndef PublishDir
  #error Run scripts/package/windows.ps1 to build the installer.
#endif

[Setup]
AppId={{8F8A950E-8EAA-476E-AAD9-3CF33D211AFA}
AppName=Caption
AppVersion={#ProductVersion}
AppPublisher=Caption contributors
DefaultDirName={localappdata}\Programs\Caption
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
SetupIconFile=..\iLearn\Assets\Caption.ico
UninstallDisplayIcon={app}\Caption.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Caption"; Filename: "{app}\Caption.exe"
Name: "{autodesktop}\Caption"; Filename: "{app}\Caption.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Caption.exe"; Description: "{cm:LaunchProgram,Caption}"; Flags: nowait postinstall skipifsilent

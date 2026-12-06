[Setup]
AppName=BLACKFRAME
AppVersion=1.0.0
AppPublisher=BLACKFRAME
DefaultDirName={autopf}\BLACKFRAME
DefaultGroupName=BLACKFRAME
OutputDir=..\dist
OutputBaseFilename=BLACKFRAME-Setup
Compression=lzma2
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern
UninstallDisplayIcon={app}\BLACKFRAME.exe

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\BLACKFRAME"; Filename: "{app}\BLACKFRAME.exe"
Name: "{autodesktop}\BLACKFRAME"; Filename: "{app}\BLACKFRAME.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\BLACKFRAME.exe"; Description: "Launch BLACKFRAME"; Flags: nowait postinstall skipifsilent

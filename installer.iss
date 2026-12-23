; Скрипт для Inno Setup (https://jrsoftware.org/isinfo.php)
; Спершу: dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
[Setup]
AppName=Free DMDE
AppVersion=1.0.0
DefaultDirName={autopf}\FreeDmde
DefaultGroupName=Free DMDE
OutputDir=installer
OutputBaseFilename=FreeDmde-Setup
Compression=lzma
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible

[Tasks]
Name: "desktopicon"; Description: "Створити ярлик на робочому столі"

[Files]
Source: "publish\FreeDmde.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Free DMDE"; Filename: "{app}\FreeDmde.exe"
Name: "{autodesktop}\Free DMDE"; Filename: "{app}\FreeDmde.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\FreeDmde.exe"; Description: "Запустити Free DMDE"; Flags: nowait postinstall skipifsilent

; DeskSphere — installeur Inno Setup.
; Produit : dist\DeskSphere-Setup-<version>.exe (installation par utilisateur, sans admin).
; Compilation : ISCC.exe /DAppVersion=<version> installer\DeskSphere.iss
; Fichiers attendus : ..\dist\app (application publiée) et ..\dist\service (service publié).

#define MyAppName "DeskSphere"
#define MyAppPublisher "DeskSphere"
#define MyAppExeName "DeskSphere.App.exe"

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif

#ifndef DistDir
  #define DistDir "..\dist"
#endif

[Setup]
AppId={{fc53107f-67cd-4c02-b8c6-e14a4be1ee26}
AppName={#MyAppName}
AppVersion={#AppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\DeskSphere
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#DistDir}
OutputBaseFilename=DeskSphere-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}

[Languages]
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Application (publiée en single-file autonome win-x64) + fichiers compagnons
; (appsettings.json et Assets\Wallpapers sont publiés à côté de l'exe).
Source: "{#DistDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Service Windows optionnel : l'exe seul est installé ; son enregistrement reste manuel
; (sc.exe create, voir README).
Source: "{#DistDir}\service\DeskSphere.Service.exe"; DestDir: "{app}\service"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

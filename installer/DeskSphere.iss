; DeskSphere — installeur Inno Setup.
; Produit : dist\DeskSphere-Setup-<version>.exe (installation par utilisateur, sans admin).
; Compilation : ISCC.exe /DAppVersion=<version> installer\DeskSphere.iss
; Fichiers attendus : ..\dist\app (application publiée) et ..\dist\service (service publié).
; Langues : fr/en/es/ar viennent de l'installation Inno Setup ; le chinois simplifié
; (absent du pack par défaut) est vendorié dans Languages\ChineseSimplified.isl
; (fichier officiel Inno Setup 6.5+, projet jrsoftware/issrc).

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
; Design : thème « polar » (bleu clair en mode clair, bleu sombre en mode sombre),
; adapté automatiquement au réglage Windows (dynamic), barre de titre stylée incluse.
; Nécessite Inno Setup 7+ (le workflow CI localise ISCC 7 ou 6, voir release.yml).
WizardStyle=modern dynamic polar includetitlebar
; Fenêtre agrandie (+40% vs 100, +17% vs le défaut 120) : logo et images plus lisibles.
WizardSizePercent=140
; Icône des fenêtres de l'installateur : logo DeskSphere multi-tailles (généré depuis le logo 192).
SetupIconFile=..\src\DeskSphere.App\Resources\DeskSphere.ico
; Image du coin supérieur droit des pages (remplace la boîte/CD par défaut) :
; logo 192-192.png rogné au plus serré sur la sphère puis porté en 512x512
; (installer\WizardSmallImage.png) : il remplit la zone, donc paraît plus grand.
WizardSmallImageFile=WizardSmallImage.png
; Mode sombre dynamique (Windows sombre) : Inno utilise les directives *DynamicDark,
; sans elles il réutilise la petite image intégrée du thème (boîte/CD par défaut).
WizardSmallImageFileDynamicDark=WizardSmallImage.png
; Bannière latérale des pages Bienvenue/Fin (ratio 164:314) : bicolore indigo/cyan,
; grand logo en haut, capture de l'app encadrée en bas (installer\WizardImage.png,
; 492x942, sans texte pour rester neutre dans les 5 langues).
WizardImageFile=WizardImage.png
WizardImageFileDynamicDark=WizardImage.png
WizardImageBackColor=#0A0B10
UninstallDisplayName={#MyAppName}
; Icône dans « Applications installées » (Win11) : doit pointer sur un fichier
; INSTALLÉ ({app}), jamais sur le chemin de dev relatif (absent chez l'utilisateur).
UninstallDisplayIcon={app}\DeskSphere.ico

[Languages]
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "arabic"; MessagesFile: "compiler:Languages\Arabic.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Application (publiée en single-file autonome win-x64) + fichiers compagnons
; (appsettings.json et Assets\Wallpapers sont publiés à côté de l'exe).
Source: "{#DistDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Logo multi-tailles (généré depuis Resources\logo 192-192.png) : utilisé par
; « Applications installées » (UninstallDisplayIcon) et les raccourcis ci-dessous.
Source: "..\src\DeskSphere.App\Resources\DeskSphere.ico"; DestDir: "{app}"; Flags: ignoreversion
; Service Windows optionnel : l'exe seul est installé ; son enregistrement reste manuel
; (sc.exe create, voir README).
Source: "{#DistDir}\service\DeskSphere.Service.exe"; DestDir: "{app}\service"; Flags: ignoreversion
; Capture d'écran de l'app : embarquée (dontcopy = jamais installée sur le disque),
; extraite à la volée par la page Fonctionnalités ([Code], ExtractTemporaryFile).
Source: "AppScreenshot.png"; Flags: dontcopy

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\DeskSphere.ico"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\DeskSphere.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[CustomMessages]
; Page Fonctionnalités ([Code] ci-dessous) — défaut = anglais, surcharges par langue.
FeaturesCaption=Discover DeskSphere
FeaturesDescription=What DeskSphere can do for your desktop
CreateSampleProfiles=Create sample profiles (Development, Work, Personal) on first launch
english.FeaturesCaption=Discover DeskSphere
english.FeaturesDescription=What DeskSphere can do for your desktop
english.CreateSampleProfiles=Create sample profiles (Development, Work, Personal) on first launch
french.FeaturesCaption=Découvrir DeskSphere
french.FeaturesDescription=Ce que DeskSphere peut faire pour votre bureau
french.CreateSampleProfiles=Créer des profils d'exemple (Développement, Travail, Personnel) au premier démarrage
spanish.FeaturesCaption=Descubra DeskSphere
spanish.FeaturesDescription=Lo que DeskSphere puede hacer por su escritorio
spanish.CreateSampleProfiles=Crear perfiles de ejemplo (Desarrollo, Trabajo, Personal) en el primer inicio
chinesesimplified.FeaturesCaption=探索 DeskSphere
chinesesimplified.FeaturesDescription=DeskSphere 能为您的桌面做什么
chinesesimplified.CreateSampleProfiles=首次启动时创建示例配置文件（开发、工作、个人）
arabic.FeaturesCaption=اكتشف DeskSphere
arabic.FeaturesDescription=ما يمكن أن يفعله DeskSphere لسطح مكتبك
arabic.CreateSampleProfiles=إنشاء ملفات تعريف تجريبية (التطوير، العمل، الشخصي) عند أول تشغيل

[Code]
var
  FeaturesPage: TWizardPage;
  FeaturesProfilesCheck: TNewCheckBox;

procedure InitializeWizard;
var
  Img: TBitmapImage;
  SW, SH: Integer;
  ImgW, ImgH: Integer;
  BmpW, BmpH: Integer;
begin
  FeaturesPage := CreateCustomPage(wpWelcome,
    ExpandConstant('{cm:FeaturesCaption}'),
    ExpandConstant('{cm:FeaturesDescription}'));

  SW := FeaturesPage.Surface.ClientWidth;
  SH := FeaturesPage.Surface.ClientHeight;
  if SW < 100 then SW := 600;
  if SH < 100 then SH := 420;

  { Capture d'écran de l'application (fichier embarqué, voir [Files] dontcopy) }
  ExtractTemporaryFile('AppScreenshot.png');
  Img := TBitmapImage.Create(FeaturesPage);
  Img.Parent := FeaturesPage.Surface;
  Img.PngImage.LoadFromFile(ExpandConstant('{tmp}\AppScreenshot.png'));
  BmpW := Img.PngImage.Width;
  BmpH := Img.PngImage.Height;
  if (BmpW <= 0) or (BmpH <= 0) then begin BmpW := 1200; BmpH := 750; end;

  { Capture en grand : occupe l'essentiel de la page (ratio conservé),
    seuls le titre et la case profils restent en dehors de l'image }
  ImgW := (SW * 96) div 100;
  ImgH := (ImgW * BmpH) div BmpW;
  if ImgH > SH - 56 then
  begin
    ImgH := SH - 56;
    ImgW := (ImgH * BmpW) div BmpH;
  end;
  Img.Left := (SW - ImgW) div 2;
  Img.Top := 6;
  Img.Width := ImgW;
  Img.Height := ImgH;
  Img.Stretch := True;

  { Case « profils d'exemple » : cochée par défaut en interactif, jamais en silencieux }
  FeaturesProfilesCheck := TNewCheckBox.Create(FeaturesPage);
  FeaturesProfilesCheck.Parent := FeaturesPage.Surface;
  FeaturesProfilesCheck.Left := (SW * 3) div 100;
  FeaturesProfilesCheck.Top := SH - 34;
  FeaturesProfilesCheck.Width := (SW * 94) div 100;
  FeaturesProfilesCheck.Height := 28;
  FeaturesProfilesCheck.Caption := ExpandConstant('{cm:CreateSampleProfiles}');
  FeaturesProfilesCheck.Checked := not WizardSilent;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Marker: String;
begin
  { Marqueur lu par l'app au premier démarrage (seed-profiles.txt) : si aucun
    profil n'existe, l'app crée Développement / Travail / Personnel localisés. }
  if (CurStep = ssPostInstall) and Assigned(FeaturesProfilesCheck)
     and FeaturesProfilesCheck.Checked then
  begin
    ForceDirectories(ExpandConstant('{localappdata}\DeskSphere'));
    Marker := ExpandConstant('{localappdata}\DeskSphere\seed-profiles.txt');
    SaveStringToFile(Marker, 'desksphere-seed-v1', False);
  end;
end;

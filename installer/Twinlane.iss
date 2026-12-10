; Installateur de Twinlane (Inno Setup 6.7 — style Windows 11 clair/sombre automatique).
; Compilé par build.ps1 :  ISCC.exe /DAppVersion=2.1.0 installer\Twinlane.iss
; Produit dist\Twinlane-Setup.exe.
;
; - Installation par utilisateur (%LocalAppData%\Programs\Twinlane), sans droits administrateur.
; - Suit automatiquement le thème clair ou sombre de Windows, avec visuels dédiés.
; - Détecte OBS Studio pour proposer l'installation du plugin twinlane-obs.dll en un clic.
; - Migre automatiquement les anciennes installations FenixLink (réglages, démarrage, raccourcis, plugin OBS).
; - Mise à jour silencieuse : Twinlane-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /twinlaneupdate=1 /LANG=fr

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\dist"
#endif

#define AppName "Twinlane"
#define AppExe "Twinlane.exe"
#define AppMutex "Twinlane.SingleInstance.v1"
#define LegacyMutex "FenixLink.SingleInstance.v1"

[Setup]
; Conserve l'AppId existant pour remplacer proprement l'entrée de désinstallation de l'ancienne version FenixLink.
AppId={{90075547-C465-4712-807E-DEBC155A399B}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Zeeroz
AppPublisherURL=https://github.com/Zeeroz/Twinlane
AppSupportURL=https://github.com/Zeeroz/Twinlane/issues
AppUpdatesURL=https://github.com/Zeeroz/Twinlane/releases
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription=Installation de Twinlane pour Windows x64
DefaultDirName={autopf}\{#AppName}
UsePreviousAppDir=no
DisableWelcomePage=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=Twinlane-Setup
SetupIconFile=..\src\Twinlane\Assets\twinlane.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern dynamic windows11 hidebevels
WizardBackColor=#F3F3F3
WizardBackColorDynamicDark=#202020
WizardImageFile=assets\welcome-light.png
WizardImageFileDynamicDark=assets\welcome-dark.png
WizardImageStretch=yes
WizardSmallImageFile=assets\header-light.png
WizardSmallImageFileDynamicDark=assets\header-dark.png
WizardResizable=no
Compression=lzma2/max
SolidCompression=yes
ShowLanguageDialog=auto

[Languages]
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Messages]
fr.SetupWindowTitle=Installation de Twinlane
en.SetupWindowTitle=Twinlane Setup
fr.WelcomeLabel1=Installez Twinlane.
en.WelcomeLabel1=Install Twinlane.
fr.WelcomeLabel2=Twinlane {#AppVersion} — Deux PC. Un seul lien.%n%nL'application sera installée pour votre compte Windows, avec une entrée dans le menu Démarrer.%n%nAucun droit administrateur n'est requis. Vos réglages et vos scènes OBS existantes seront conservés.
en.WelcomeLabel2=Twinlane {#AppVersion} — Two PCs. One link.%n%nTwinlane will be installed for your Windows account, with a Start Menu shortcut.%n%nNo administrator rights required. Existing settings and OBS scenes are preserved.
fr.WizardSelectTasks=Options d'installation
en.WizardSelectTasks=Installation options
fr.SelectTasksDesc=Choisissez les raccourcis et composants à installer.
en.SelectTasksDesc=Choose shortcuts and optional components to install.
fr.SelectTasksLabel2=Le menu Démarrer est inclus. Sélectionnez les options souhaitées puis cliquez sur Installer :
en.SelectTasksLabel2=Start Menu shortcut is included. Select your preferred options and click Install:
fr.ButtonNext=Suivant >
fr.ButtonInstall=Installer
fr.FinishedHeadingLabel=Twinlane est prêt.
en.FinishedHeadingLabel=Twinlane is ready.
fr.FinishedLabel=Lancez Twinlane depuis le menu Démarrer ou votre Bureau.%n%nPC de stream : ajoutez la source « Twinlane (Direct GPU) » dans OBS Studio.%nPC de jeu : choisissez votre écran puis cliquez sur Passer en direct (Ctrl+L).
en.FinishedLabel=Launch Twinlane from the Start Menu or Desktop.%n%nStreaming PC: add a "Twinlane (Direct GPU)" source in OBS Studio.%nGaming PC: pick your display and click Go live (Ctrl+L).
fr.FinishedLabelNoIcons=Twinlane {#AppVersion} est installé.%n%nPC de stream : ajoutez la source « Twinlane (Direct GPU) » dans OBS Studio.%nPC de jeu : choisissez votre écran puis cliquez sur Passer en direct (Ctrl+L).
en.FinishedLabelNoIcons=Twinlane {#AppVersion} is installed.%n%nStreaming PC: add a "Twinlane (Direct GPU)" source in OBS Studio.%nGaming PC: pick your display and click Go live (Ctrl+L).
fr.ConfirmUninstall=Voulez-vous désinstaller Twinlane et ses raccourcis ?%n%nVos réglages dans %%AppData%%\Twinlane seront conservés pour une éventuelle réinstallation.
en.ConfirmUninstall=Uninstall Twinlane and its shortcuts?%n%nYour settings in %%AppData%%\Twinlane will be kept for future reinstalls.
fr.UninstalledAll=Twinlane et ses raccourcis ont été retirés.%n%nVos réglages restent dans %%AppData%%\Twinlane.
en.UninstalledAll=Twinlane and its shortcuts have been removed.%n%nYour settings remain in %%AppData%%\Twinlane.

[CustomMessages]
fr.CloseTwinlane=Twinlane est ouvert. Ferme-le (clic droit sur son icône près de l'horloge, puis Quitter), puis clique sur Réessayer.
en.CloseTwinlane=Twinlane is running. Close it (right-click its icon next to the clock, then Quit), then click Retry.
fr.TaskDesktop=Créer un raccourci sur le Bureau
en.TaskDesktop=Create a Desktop shortcut
fr.TaskAutostart=Lancer Twinlane au démarrage de Windows (réduit près de l'horloge)
en.TaskAutostart=Start Twinlane with Windows (minimized in system tray)
fr.TaskObsPlugin=Installer le plugin OBS « Twinlane (Direct GPU) » (OBS Studio détecté)
en.TaskObsPlugin=Install "Twinlane (Direct GPU)" OBS plugin (OBS Studio detected)
fr.GroupShortcuts=Raccourcis et démarrage
en.GroupShortcuts=Shortcuts and startup
fr.GroupComponents=OBS Studio
en.GroupComponents=OBS Studio
fr.LaunchApp=Ouvrir Twinlane
en.LaunchApp=Open Twinlane

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:GroupShortcuts}"
Name: "autostart"; Description: "{cm:TaskAutostart}"; GroupDescription: "{cm:GroupShortcuts}"; Flags: unchecked
Name: "obsplugin"; Description: "{cm:TaskObsPlugin}"; GroupDescription: "{cm:GroupComponents}"; Check: IsObsDetected

[Files]
Source: "{#SourceDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\obs-plugin\twinlane-obs.dll"; DestDir: "{app}\obs-plugin"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Deux PC. Un seul lien."
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Deux PC. Un seul lien."; Tasks: desktopicon

[InstallDelete]
; Nettoie les raccourcis et fichiers de l'ancienne installation FenixLink.
Type: files; Name: "{autoprograms}\FenixLink.lnk"
Type: files; Name: "{autodesktop}\FenixLink.lnk"
Type: filesandordirs; Name: "{localappdata}\Programs\FenixLink"
Type: filesandordirs; Name: "{localappdata}\FenixLink\native"

[Registry]
; Langue choisie dans l'installateur : Twinlane la reprend tant qu'aucune langue n'est choisie dans ses réglages.
Root: HKCU; Subkey: "Software\Twinlane"; ValueType: string; ValueName: "InstallerLanguage"; ValueData: "{language}"; Flags: uninsdeletekey
; « Lancer avec Windows » : activé si coché dans l'installeur, toujours retiré à la désinstallation.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Twinlane"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Twinlane"; Flags: uninsdeletevalue
; Identité des notifications Windows 10/11 (icône propre) : retirée à la désinstallation.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\Twinlane.Desktop.v1"; Flags: uninsdeletekey
; Nettoyage des anciennes clés FenixLink lors de la migration.
Root: HKCU; Subkey: "Software\FenixLink"; Flags: deletekey dontcreatekey
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\FenixLink.Desktop.v2"; Flags: deletekey dontcreatekey

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\Twinlane\native"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Parameters: "--updated"; Flags: nowait; Check: IsTwinlaneUpdate

[Code]
function IsTwinlaneUpdate(): Boolean;
begin
  Result := (ExpandConstant('{param:twinlaneupdate|0}') = '1')
         or (ExpandConstant('{param:fenixupdate|0}') = '1');
end;

function IsObsDetected(): Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf64}\obs-studio\bin\64bit\obs64.exe'))
         or DirExists(ExpandConstant('{commonappdata}\obs-studio'));
end;

function HasPreviousInstall(): Boolean;
var
  PrevDir: String;
begin
  Result := RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{90075547-C465-4712-807E-DEBC155A399B}_is1', 'InstallLocation', PrevDir)
         and (PrevDir <> '');
end;

{ Saute la page d'accueil lors d'une mise à jour interactive (comme Temhalo). }
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = wpWelcome) and HasPreviousInstall();
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

function IsAppRunning(): Boolean;
begin
  Result := CheckForMutexes('{#AppMutex}') or CheckForMutexes('{#LegacyMutex}');
end;

{ Mode silencieux : Twinlane (ou l'ancien FenixLink) vient de lancer l'installateur et se ferme, on lui laisse jusqu'à 15 s. }
function WaitForAppClose(): Boolean;
var
  i: Integer;
begin
  i := 0;
  while IsAppRunning() and (i < 60) do
  begin
    Sleep(250);
    i := i + 1;
  end;
  Result := not IsAppRunning();
end;

function EnsureAppClosed(silent: Boolean): Boolean;
begin
  if silent then
  begin
    Result := WaitForAppClose();
    exit;
  end;
  Result := True;
  while IsAppRunning() do
    if MsgBox(CustomMessage('CloseTwinlane'), mbError, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      exit;
    end;
end;

procedure InstallObsPluginAndMigrate();
var
  OldRunVal: String;
  OldObsDir, OldObsDll, NewObsDir, NewObsDll, BundledDll: String;
  WantObsPlugin: Boolean;
begin
  { Migre la clé de démarrage automatique de FenixLink vers Twinlane. }
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FenixLink', OldRunVal) then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FenixLink');
    RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Twinlane',
      '"' + ExpandConstant('{app}\{#AppExe}') + '" --tray');
  end;

  { Installe/met à jour le plugin OBS si la tâche est cochée OU si l'ancien plugin fenixlink-obs.dll était présent. }
  OldObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\fenixlink-obs');
  OldObsDll := OldObsDir + '\bin\64bit\fenixlink-obs.dll';
  NewObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\twinlane-obs\bin\64bit');
  NewObsDll := NewObsDir + '\twinlane-obs.dll';
  BundledDll := ExpandConstant('{app}\obs-plugin\twinlane-obs.dll');
  WantObsPlugin := WizardIsTaskSelected('obsplugin') or FileExists(OldObsDll) or FileExists(NewObsDll);

  if WantObsPlugin and FileExists(BundledDll) then
  begin
    if ForceDirectories(NewObsDir) and FileCopy(BundledDll, NewObsDll, False) then
    begin
      if DirExists(OldObsDir) then
        DelTree(OldObsDir, True, True, True);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallObsPluginAndMigrate();
end;

function InitializeSetup(): Boolean;
begin
  Result := EnsureAppClosed(WizardSilent());
end;

function InitializeUninstall(): Boolean;
begin
  Result := EnsureAppClosed(UninstallSilent());
end;

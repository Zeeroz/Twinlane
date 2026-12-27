; Installateur de Twinlane (Inno Setup 6.7 — style Windows 11 clair/sombre automatique, inspiré de Temhalo).
; Compilé par build.ps1 :  ISCC.exe /DAppVersion=0.1.0-preview.3 /DAppNumericVersion=0.1.0.0 installer\Twinlane.iss
; Produit dist\Twinlane-<AppVersion>-Setup-x64.exe.

#ifndef AppVersion
  #define AppVersion "0.1.0-preview.3"
#endif

#ifndef AppNumericVersion
  #define AppNumericVersion "0.1.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\dist"
#endif

#define AppName "Twinlane"
#define AppExe "Twinlane.exe"
#define AppMutex "Twinlane.SingleInstance.v1"
#define LegacyMutex "FenixLink.SingleInstance.v1"

[Setup]
; Conserve l'AppId existant pour remplacer proprement l'entrée de désinstallation d'une ancienne installation FenixLink.
AppId={{90075547-C465-4712-807E-DEBC155A399B}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Zeeroz
AppPublisherURL=https://github.com/Zeeroz/Twinlane
AppSupportURL=https://github.com/Zeeroz/Twinlane/issues
AppUpdatesURL=https://github.com/Zeeroz/Twinlane/releases
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoProductTextVersion={#AppVersion}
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
OutputBaseFilename=Twinlane-{#AppVersion}-Setup-x64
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
fr.BeveledLabel=Deux PC. Un seul lien.
en.BeveledLabel=Two PCs. One link.
fr.WelcomeLabel1=Deux PC. Un seul lien.
en.WelcomeLabel1=Two PCs. One link.
fr.WelcomeLabel2=Twinlane {#AppVersion}%nLien vidéo et audio Direct GPU (~3 ms)%n%nL'application sera installée pour votre compte Windows, avec une entrée dans le menu Démarrer.%n%nFermez Twinlane avant une mise à jour, une fois votre direct terminé.%n%nVos réglages et vos scènes OBS existantes seront conservés.
en.WelcomeLabel2=Twinlane {#AppVersion}%nDirect GPU video & audio link (~3 ms)%n%nTwinlane will be installed for your Windows account, with a Start Menu shortcut.%n%nClose Twinlane before updating, once your stream has ended.%n%nExisting settings and OBS scenes are preserved.
fr.WizardSelectComponents=Choisissez les composants
en.WizardSelectComponents=Select components
fr.SelectComponentsDesc=Choisissez les composants de Twinlane que vous souhaitez installer.
en.SelectComponentsDesc=Choose which components of Twinlane you want to install.
fr.SelectComponentsLabel2=Le menu Démarrer est inclus. Choisissez le raccourci Bureau et, si OBS Studio est détecté, l'installation du plugin Twinlane Direct.
en.SelectComponentsLabel2=Start Menu shortcut is included. Choose Desktop shortcut and, if OBS Studio is detected, the Twinlane Direct OBS plugin.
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
fr.CompApp=Twinlane et menu Démarrer
en.CompApp=Twinlane and Start Menu
fr.CompDesktop=Raccourci sur le Bureau
en.CompDesktop=Desktop shortcut
fr.CompAutostart=Lancer Twinlane au démarrage de Windows
en.CompAutostart=Start Twinlane with Windows
fr.CompObsPlugin=Plugin OBS « Twinlane (Direct GPU) »
en.CompObsPlugin=OBS Plugin "Twinlane (Direct GPU)"
fr.ObsPluginLocked=Le plugin OBS n'a pas pu être mis à jour, sans doute parce qu'OBS est ouvert.%n%nFermez OBS, puis cliquez sur « Mettre à jour » à côté du plugin OBS dans Twinlane.
en.ObsPluginLocked=The OBS plugin could not be updated, probably because OBS is open.%n%nClose OBS, then click “Update” next to the OBS plugin in Twinlane.
fr.CompObsMissing=Plugin OBS (OBS Studio non détecté)
en.CompObsMissing=OBS Plugin (OBS Studio not detected)
fr.LaunchApp=Ouvrir Twinlane
en.LaunchApp=Open Twinlane

[Types]
Name: "custom"; Description: "Personnalisée"; Flags: iscustom

[Components]
Name: "app"; Description: "{cm:CompApp}"; Types: custom; Flags: fixed
Name: "desktop"; Description: "{cm:CompDesktop}"; Types: custom
Name: "autostart"; Description: "{cm:CompAutostart}"
Name: "obsplugin"; Description: "{cm:CompObsPlugin}"; Types: custom; Check: IsObsDetected
Name: "obsplugin_missing"; Description: "{cm:CompObsMissing}"; Check: not IsObsDetected

[Files]
Source: "{#SourceDir}\{#AppExe}"; DestDir: "{app}"; Components: app; Flags: ignoreversion
Source: "{#SourceDir}\obs-plugin\twinlane-obs.dll"; DestDir: "{app}\obs-plugin"; Components: app; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Deux PC. Un seul lien."; Components: app
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Comment: "Deux PC. Un seul lien."; Components: desktop

[InstallDelete]
; Nettoie les raccourcis et fichiers de l'ancienne installation FenixLink.
Type: files; Name: "{autoprograms}\FenixLink.lnk"
Type: files; Name: "{autodesktop}\FenixLink.lnk"
Type: filesandordirs; Name: "{localappdata}\Programs\FenixLink"
Type: filesandordirs; Name: "{localappdata}\FenixLink\native"

[Registry]
; Langue choisie dans l'installateur : Twinlane la reprend tant qu'aucune langue n'est choisie dans ses réglages.
Root: HKCU; Subkey: "Software\Twinlane"; ValueType: string; ValueName: "InstallerLanguage"; ValueData: "{language}"; Flags: uninsdeletekey
; « Lancer avec Windows » : activé si le composant est coché, toujours retiré à la désinstallation.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Twinlane"; ValueData: """{app}\{#AppExe}"" --tray"; Components: autostart; Flags: uninsdeletevalue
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

function IsAppRunning(): Boolean;
begin
  Result := CheckForMutexes('{#AppMutex}') or CheckForMutexes('{#LegacyMutex}');
end;

procedure InitializeWizard();
var
  ImgW, RightEdge: Integer;
begin
  { Élargit l'image d'en-tête pour afficher le lockup horizontal [logo] Twinlane façon Temhalo. }
  RightEdge := WizardForm.WizardSmallBitmapImage.Left + WizardForm.WizardSmallBitmapImage.Width;
  ImgW := ScaleX(138);
  WizardForm.WizardSmallBitmapImage.Width := ImgW;
  WizardForm.WizardSmallBitmapImage.Left := RightEdge - ImgW;
  WizardForm.PageNameLabel.Width := WizardForm.WizardSmallBitmapImage.Left - WizardForm.PageNameLabel.Left - ScaleX(12);
  WizardForm.PageDescriptionLabel.Width := WizardForm.PageNameLabel.Width;

  { Masque la liste déroulante de type d'installation pour une page Composants épurée comme Temhalo. }
  WizardForm.TypesCombo.Visible := False;
  WizardForm.ComponentsList.Top := WizardForm.TypesCombo.Top;
  WizardForm.ComponentsList.Height := WizardForm.ComponentsList.Height + ScaleY(28);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectComponents then
  begin
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
    if not IsObsDetected() then
    begin
      { Désactive la ligne « OBS Studio non détecté » (gris + non cochable comme Stream Deck dans Temhalo). }
      if WizardForm.ComponentsList.Items.Count > 3 then
      begin
        WizardForm.ComponentsList.Checked[3] := False;
        WizardForm.ComponentsList.ItemEnabled[3] := False;
      end;
    end;
  end;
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

  { Installe/met à jour le plugin OBS si le composant est coché OU si un plugin existait déjà. }
  OldObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\fenixlink-obs');
  OldObsDll := OldObsDir + '\bin\64bit\fenixlink-obs.dll';
  NewObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\twinlane-obs\bin\64bit');
  NewObsDll := NewObsDir + '\twinlane-obs.dll';
  BundledDll := ExpandConstant('{app}\obs-plugin\twinlane-obs.dll');
  WantObsPlugin := WizardIsComponentSelected('obsplugin') or FileExists(OldObsDll) or FileExists(NewObsDll);

  if WantObsPlugin and FileExists(BundledDll) then
  begin
    if ForceDirectories(NewObsDir) and FileCopy(BundledDll, NewObsDll, False) then
    begin
      if DirExists(OldObsDir) then
        DelTree(OldObsDir, True, True, True);
    end
    else if not WizardSilent() then
      { OBS ouvert : Windows refuse de remplacer un plugin chargé. }
      MsgBox(CustomMessage('ObsPluginLocked'), mbInformation, MB_OK);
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

; Installateur de Twinlane (Inno Setup 6).
; Compilé par build.ps1 :  ISCC.exe /DAppVersion=2.1.0 installer\Twinlane.iss
; Produit dist\Twinlane-Setup.exe.
;
; - Installation pour l'utilisateur courant, sans droits administrateur (%LocalAppData%\Programs\Twinlane),
;   ce qui permet aussi les mises à jour silencieuses depuis Twinlane.
; - Mise à jour depuis Twinlane : Twinlane-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /twinlaneupdate=1 /LANG=fr
;   L'installateur attend la fermeture de Twinlane (ou d'un ancien FenixLink), remplace l'exe puis relance avec --updated.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

; Dossier contenant Twinlane.exe (par défaut dist\, à côté de l'installateur).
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
DefaultDirName={autopf}\{#AppName}
UsePreviousAppDir=no
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=Twinlane-Setup
SetupIconFile=..\src\Twinlane\Assets\twinlane.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
ShowLanguageDialog=auto

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"

[CustomMessages]
en.CloseTwinlane=Twinlane is running. Close it (right-click its icon next to the clock, then Quit), then click Retry.
fr.CloseTwinlane=Twinlane est ouvert. Ferme-le (clic droit sur son icône près de l'horloge, puis Quitter), puis clique sur Réessayer.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\obs-plugin\twinlane-obs.dll"; DestDir: "{app}\obs-plugin"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[InstallDelete]
; Nettoie les raccourcis et fichiers de l'ancienne installation FenixLink.
Type: files; Name: "{autoprograms}\FenixLink.lnk"
Type: files; Name: "{autodesktop}\FenixLink.lnk"
Type: filesandordirs; Name: "{localappdata}\Programs\FenixLink"
Type: filesandordirs; Name: "{localappdata}\FenixLink\native"

[Registry]
; Langue choisie dans l'installateur : Twinlane la reprend tant qu'aucune langue n'est choisie dans ses réglages.
Root: HKCU; Subkey: "Software\Twinlane"; ValueType: string; ValueName: "InstallerLanguage"; ValueData: "{language}"; Flags: uninsdeletekey
; « Lancer avec Windows » est réglé par Twinlane lui-même : la valeur est retirée à la désinstallation.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Twinlane"; Flags: uninsdeletevalue
; Identité des notifications Windows 10/11 (icône propre) : retirée à la désinstallation.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\Twinlane.Desktop.v1"; Flags: uninsdeletekey
; Nettoyage des anciennes clés FenixLink lors de la migration.
Root: HKCU; Subkey: "Software\FenixLink"; Flags: deletekey dontcreatekey
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\FenixLink.Desktop.v2"; Flags: deletekey dontcreatekey

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\Twinlane\native"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Parameters: "--updated"; Flags: nowait; Check: IsTwinlaneUpdate

[Code]
function IsTwinlaneUpdate(): Boolean;
begin
  Result := (ExpandConstant('{param:twinlaneupdate|0}') = '1')
         or (ExpandConstant('{param:fenixupdate|0}') = '1');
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

procedure MigrateLegacyArtifacts();
var
  OldRunVal: String;
  OldObsDir, OldObsDll, NewObsDir, NewObsDll, BundledDll: String;
begin
  { Migre la clé de démarrage automatique de FenixLink vers Twinlane. }
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FenixLink', OldRunVal) then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'FenixLink');
    RegWriteStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Twinlane',
      '"' + ExpandConstant('{app}\{#AppExe}') + '" --tray');
  end;

  { Si l'ancien plugin OBS fenixlink-obs.dll est présent, tente de le remplacer par twinlane-obs.dll. }
  OldObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\fenixlink-obs');
  OldObsDll := OldObsDir + '\bin\64bit\fenixlink-obs.dll';
  NewObsDir := ExpandConstant('{commonappdata}\obs-studio\plugins\twinlane-obs\bin\64bit');
  NewObsDll := NewObsDir + '\twinlane-obs.dll';
  BundledDll := ExpandConstant('{app}\obs-plugin\twinlane-obs.dll');
  if FileExists(OldObsDll) and FileExists(BundledDll) then
  begin
    if ForceDirectories(NewObsDir) and FileCopy(BundledDll, NewObsDll, False) then
      DelTree(OldObsDir, True, True, True);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    MigrateLegacyArtifacts();
end;

function InitializeSetup(): Boolean;
begin
  Result := EnsureAppClosed(WizardSilent());
end;

function InitializeUninstall(): Boolean;
begin
  Result := EnsureAppClosed(UninstallSilent());
end;

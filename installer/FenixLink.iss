; Installateur de FenixLink (Inno Setup 6).
; Compilé par build.ps1 :  ISCC.exe /DAppVersion=1.2.0 installer\FenixLink.iss
; Produit dist\FenixLink-Setup.exe.
;
; - Installation pour l'utilisateur courant, sans droits administrateur (%LocalAppData%\Programs\FenixLink),
;   ce qui permet aussi les mises à jour silencieuses depuis FenixLink.
; - Mise à jour depuis FenixLink : FenixLink-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /fenixupdate=1 /LANG=fr
;   L'installateur attend la fermeture de FenixLink, remplace l'exe puis le relance avec --updated.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

; Dossier contenant FenixLink.exe (par défaut dist\, à côté de l'installateur).
#ifndef SourceDir
  #define SourceDir "..\dist"
#endif

#define AppName "FenixLink"
#define AppExe "FenixLink.exe"
#define AppMutex "FenixLink.SingleInstance.v1"

[Setup]
AppId={{90075547-C465-4712-807E-DEBC155A399B}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Zeeroz
AppPublisherURL=https://github.com/Zeeroz/FenixLink
AppSupportURL=https://github.com/Zeeroz/FenixLink/issues
AppUpdatesURL=https://github.com/Zeeroz/FenixLink/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\dist
OutputBaseFilename=FenixLink-Setup
SetupIconFile=..\src\FenixLink\Assets\fenixlink.ico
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
en.CloseFenixLink=FenixLink is running. Close it (right-click its icon next to the clock, then Quit), then click Retry.
fr.CloseFenixLink=FenixLink est ouvert. Ferme-le (clic droit sur son icône près de l'horloge, puis Quitter), puis clique sur Réessayer.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\obs-plugin\fenixlink-obs.dll"; DestDir: "{app}\obs-plugin"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Langue choisie dans l'installateur : FenixLink la reprend tant qu'aucune langue n'est choisie dans ses réglages.
Root: HKCU; Subkey: "Software\FenixLink"; ValueType: string; ValueName: "InstallerLanguage"; ValueData: "{language}"; Flags: uninsdeletekey
; « Lancer avec Windows » est réglé par FenixLink lui-même : la valeur est retirée à la désinstallation.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "FenixLink"; Flags: uninsdeletevalue
; Identité des notifications Windows 10/11 (icône propre) : retirée à la désinstallation.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\FenixLink.Desktop.v2"; Flags: uninsdeletekey

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\FenixLink\native"

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Parameters: "--updated"; Flags: nowait; Check: IsFenixUpdate

[Code]
function IsFenixUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:fenixupdate|0}') = '1';
end;

{ Mode silencieux : FenixLink vient de lancer l'installateur et se ferme, on lui laisse jusqu'à 15 s. }
function WaitForFenixLink(): Boolean;
var
  i: Integer;
begin
  i := 0;
  while CheckForMutexes('{#AppMutex}') and (i < 60) do
  begin
    Sleep(250);
    i := i + 1;
  end;
  Result := not CheckForMutexes('{#AppMutex}');
end;

function EnsureFenixLinkClosed(silent: Boolean): Boolean;
begin
  if silent then
  begin
    Result := WaitForFenixLink();
    exit;
  end;
  Result := True;
  while CheckForMutexes('{#AppMutex}') do
    if MsgBox(CustomMessage('CloseFenixLink'), mbError, MB_RETRYCANCEL) = IDCANCEL then
    begin
      Result := False;
      exit;
    end;
end;

function InitializeSetup(): Boolean;
begin
  Result := EnsureFenixLinkClosed(WizardSilent());
end;

function InitializeUninstall(): Boolean;
begin
  Result := EnsureFenixLinkClosed(UninstallSilent());
end;

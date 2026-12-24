; ChipForge Studio — Inno Setup 6 Installer Script
; Supports per-user installation (no admin required) and optional /ALLUSERS.
; Passed via ISCC: /DMyAppVersion=<ver> /DMyRid=<win-x64|win-arm64> /DDistDir=<path> /DRepoRoot=<path> /DOutDir=<path>

#ifndef MyAppVersion
  #define MyAppVersion "0.2.0"
#endif
#ifndef MyRid
  #define MyRid "win-x64"
#endif
#ifndef DistDir
  #define DistDir "..\..\dist\win-x64"
#endif
#ifndef RepoRoot
  #define RepoRoot "..\.."
#endif
#ifndef OutDir
  #define OutDir "..\.."
#endif

#define MyAppName "ChipForge Studio"
#define MyAppPublisher "von Blankenburg"
#define MyAppURL "https://github.com/AndreR/chipforge-studio"
#define MyAppExeName "ChipForge.Gui.exe"

[Setup]
AppId={{8E9A3B12-4F6D-4D2B-9A11-7C3F6D2E8B5A}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
LicenseFile={#RepoRoot}\LICENSE
OutputDir={#OutDir}
OutputBaseFilename=ChipForgeStudio-Setup-{#MyAppVersion}-{#MyRid}
SetupIconFile={#RepoRoot}\src\ChipForge.Gui\Assets\chipforge.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
#if MyRid == "win-arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
ChangesAssociations=yes
ChangesEnvironment=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "finnish"; MessagesFile: "compiler:Languages\Finnish.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "hungarian"; MessagesFile: "compiler:Languages\Hungarian.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"
Name: "dutch"; MessagesFile: "compiler:Languages\Dutch.isl"
Name: "polish"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "swedish"; MessagesFile: "compiler:Languages\Swedish.isl"

[CustomMessages]
english.AssocChipforge=Associate .chipforge project files with ChipForge Studio
english.AssocSidfont=Associate .sidfont bank files with ChipForge Studio
english.AssocSng=Associate .sng (GoatTracker 2) files with ChipForge Studio
english.AssocMid=Associate .mid / .midi files with ChipForge Studio
english.AddCliPath=Add ChipForge.Cli to PATH
english.FileAssocGroup=File Associations:
english.CliGroup=Command Line:

german.AssocChipforge=.chipforge-Projektdateien mit ChipForge Studio verknüpfen
german.AssocSidfont=.sidfont-SoundFont-Dateien mit ChipForge Studio verknüpfen
german.AssocSng=.sng-Dateien (GoatTracker 2) mit ChipForge Studio verknüpfen
german.AssocMid=.mid- / .midi-Dateien mit ChipForge Studio verknüpfen
german.AddCliPath=ChipForge.Cli zum PATH hinzufügen
german.FileAssocGroup=Dateiverknüpfungen:
german.CliGroup=Kommandozeile:

finnish.AssocChipforge=Liitä .chipforge-projektitiedostot ChipForge Studioon
finnish.AssocSidfont=Liitä .sidfont-pankkitiedostot ChipForge Studioon
finnish.AssocSng=Liitä .sng-tiedostot (GoatTracker 2) ChipForge Studioon
finnish.AssocMid=Liitä .mid- / .midi-tiedostot ChipForge Studioon
finnish.AddCliPath=Lisää ChipForge.Cli PATH-muuttujaan
finnish.FileAssocGroup=Tiedostokytkennät:
finnish.CliGroup=Komentorivi:

french.AssocChipforge=Associer les projets .chipforge à ChipForge Studio
french.AssocSidfont=Associer les banques .sidfont à ChipForge Studio
french.AssocSng=Associer les fichiers .sng (GoatTracker 2) à ChipForge Studio
french.AssocMid=Associer les fichiers .mid / .midi à ChipForge Studio
french.AddCliPath=Ajouter ChipForge.Cli au PATH
french.FileAssocGroup=Associations de fichiers :
french.CliGroup=Ligne de commande :

hungarian.AssocChipforge=.chipforge projektfájlok társítása a ChipForge Studióval
hungarian.AssocSidfont=.sidfont hangbankfájlok társítása a ChipForge Studióval
hungarian.AssocSng=.sng (GoatTracker 2) fájlok társítása a ChipForge Studióval
hungarian.AssocMid=.mid / .midi fájlok társítása a ChipForge Studióval
hungarian.AddCliPath=ChipForge.Cli hozzáadása a PATH-hoz
hungarian.FileAssocGroup=Fájltársítások:
hungarian.CliGroup=Parancssor:

italian.AssocChipforge=Associa i progetti .chipforge a ChipForge Studio
italian.AssocSidfont=Associa i banchi .sidfont a ChipForge Studio
italian.AssocSng=Associa i file .sng (GoatTracker 2) a ChipForge Studio
italian.AssocMid=Associa i file .mid / .midi a ChipForge Studio
italian.AddCliPath=Aggiungi ChipForge.Cli al PATH
italian.FileAssocGroup=Associazioni file:
italian.CliGroup=Riga di comando:

dutch.AssocChipforge=.chipforge-projectbestanden koppelen aan ChipForge Studio
dutch.AssocSidfont=.sidfont-bankbestanden koppelen aan ChipForge Studio
dutch.AssocSng=.sng-bestanden (GoatTracker 2) koppelen aan ChipForge Studio
dutch.AssocMid=.mid- / .midi-bestanden koppelen aan ChipForge Studio
dutch.AddCliPath=ChipForge.Cli toevoegen aan PATH
dutch.FileAssocGroup=Bestandskoppelingen:
dutch.CliGroup=Opdrachtregel:

polish.AssocChipforge=Skojarz pliki projektów .chipforge z ChipForge Studio
polish.AssocSidfont=Skojarz pliki banków .sidfont z ChipForge Studio
polish.AssocSng=Skojarz pliki .sng (GoatTracker 2) z ChipForge Studio
polish.AssocMid=Skojarz pliki .mid / .midi z ChipForge Studio
polish.AddCliPath=Dodaj ChipForge.Cli do zmiennej PATH
polish.FileAssocGroup=Skojarzenia plików:
polish.CliGroup=Wiersz poleceń:

spanish.AssocChipforge=Asociar proyectos .chipforge con ChipForge Studio
spanish.AssocSidfont=Asociar bancos .sidfont con ChipForge Studio
spanish.AssocSng=Asociar archivos .sng (GoatTracker 2) con ChipForge Studio
spanish.AssocMid=Asociar archivos .mid / .midi con ChipForge Studio
spanish.AddCliPath=Añadir ChipForge.Cli al PATH
spanish.FileAssocGroup=Asociaciones de archivos:
spanish.CliGroup=Línea de comandos:

swedish.AssocChipforge=Associera .chipforge-projektfiler med ChipForge Studio
swedish.AssocSidfont=Associera .sidfont-bankfiler med ChipForge Studio
swedish.AssocSng=Associera .sng-filer (GoatTracker 2) med ChipForge Studio
swedish.AssocMid=Associera .mid- / .midi-filer med ChipForge Studio
swedish.AddCliPath=Lägg till ChipForge.Cli i PATH
swedish.FileAssocGroup=Filassociationer:
swedish.CliGroup=Kommandorad:

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "assoc_chipforge"; Description: "{cm:AssocChipforge}"; GroupDescription: "{cm:FileAssocGroup}"
Name: "assoc_sidfont"; Description: "{cm:AssocSidfont}"; GroupDescription: "{cm:FileAssocGroup}"
Name: "assoc_sng"; Description: "{cm:AssocSng}"; GroupDescription: "{cm:FileAssocGroup}"; Flags: unchecked
Name: "assoc_mid"; Description: "{cm:AssocMid}"; GroupDescription: "{cm:FileAssocGroup}"; Flags: unchecked
Name: "add_cli_path"; Description: "{cm:AddCliPath}"; GroupDescription: "{cm:CliGroup}"

[InstallDelete]
; Remove obsolete split layout directories left behind when upgrading from v0.1.0-beta
Type: filesandordirs; Name: "{app}\gui"
Type: filesandordirs; Name: "{app}\cli"

[Files]
Source: "{#DistDir}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#RepoRoot}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#RepoRoot}\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Register application in "Open With" for all supported formats
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".chipforge"; ValueData: ""; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".sidfont"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".sng"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".mid"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\SupportedTypes"; ValueType: string; ValueName: ".midi"; ValueData: ""
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey

; .chipforge
Root: HKA; Subkey: "Software\Classes\.chipforge"; ValueType: string; ValueName: ""; ValueData: "ChipForgeStudio.Project"; Flags: uninsdeletevalue; Tasks: assoc_chipforge
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Project"; ValueType: string; ValueName: ""; ValueData: "ChipForge Studio Project"; Flags: uninsdeletekey; Tasks: assoc_chipforge
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Project\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assoc_chipforge
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Project\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assoc_chipforge

; .sidfont
Root: HKA; Subkey: "Software\Classes\.sidfont"; ValueType: string; ValueName: ""; ValueData: "ChipForgeStudio.SidFont"; Flags: uninsdeletevalue; Tasks: assoc_sidfont
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.SidFont"; ValueType: string; ValueName: ""; ValueData: "ChipForge SidFont Bank"; Flags: uninsdeletekey; Tasks: assoc_sidfont
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.SidFont\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assoc_sidfont
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.SidFont\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assoc_sidfont

; .sng (GoatTracker 2)
Root: HKA; Subkey: "Software\Classes\.sng"; ValueType: string; ValueName: ""; ValueData: "ChipForgeStudio.Sng"; Flags: uninsdeletevalue; Tasks: assoc_sng
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Sng"; ValueType: string; ValueName: ""; ValueData: "GoatTracker 2 Song"; Flags: uninsdeletekey; Tasks: assoc_sng
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Sng\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assoc_sng
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Sng\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assoc_sng

; .mid / .midi
Root: HKA; Subkey: "Software\Classes\.mid"; ValueType: string; ValueName: ""; ValueData: "ChipForgeStudio.Midi"; Flags: uninsdeletevalue; Tasks: assoc_mid
Root: HKA; Subkey: "Software\Classes\.midi"; ValueType: string; ValueName: ""; ValueData: "ChipForgeStudio.Midi"; Flags: uninsdeletevalue; Tasks: assoc_mid
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Midi"; ValueType: string; ValueName: ""; ValueData: "MIDI Sequence"; Flags: uninsdeletekey; Tasks: assoc_mid
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Midi\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assoc_mid
Root: HKA; Subkey: "Software\Classes\ChipForgeStudio.Midi\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assoc_mid

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait; Check: IsRelaunchRequested

[Code]
function EnvPathRootKey(): Integer;
begin
  if IsAdminInstallMode then
    Result := HKEY_LOCAL_MACHINE
  else
    Result := HKEY_CURRENT_USER;
end;

function EnvPathSubKey(): string;
begin
  if IsAdminInstallMode then
    Result := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
  else
    Result := 'Environment';
end;

procedure AddDirToPath(Dir: string);
var
  Paths: string;
begin
  if not RegQueryStringValue(EnvPathRootKey(), EnvPathSubKey(), 'Path', Paths) then
    Paths := '';
  if Pos(';' + UpperCase(Dir) + ';', ';' + UpperCase(Paths) + ';') > 0 then
    Exit;
  if (Paths <> '') and (Paths[Length(Paths)] <> ';') then
    Paths := Paths + ';';
  Paths := Paths + Dir;
  RegWriteExpandStringValue(EnvPathRootKey(), EnvPathSubKey(), 'Path', Paths);
end;

procedure RemoveDirFromPath(Dir: string);
var
  Paths, UpperPaths, UpperDir: string;
  P: Integer;
begin
  if not RegQueryStringValue(EnvPathRootKey(), EnvPathSubKey(), 'Path', Paths) then
    Exit;
  UpperPaths := ';' + UpperCase(Paths) + ';';
  UpperDir := ';' + UpperCase(Dir) + ';';
  P := Pos(UpperDir, UpperPaths);
  if P = 0 then
    Exit;
  Delete(Paths, P, Length(Dir) + 1);
  if (Paths <> '') and (Paths[1] = ';') then
    Delete(Paths, 1, 1);
  if (Paths <> '') and (Paths[Length(Paths)] = ';') then
    Delete(Paths, Length(Paths), 1);
  RegWriteExpandStringValue(EnvPathRootKey(), EnvPathSubKey(), 'Path', Paths);
end;

function IsRelaunchRequested(): Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    // Remove obsolete v0.1.0-beta CLI PATH entry when upgrading to shared {app} layout
    RemoveDirFromPath(ExpandConstant('{app}\cli'));
    if WizardIsTaskSelected('add_cli_path') then
      AddDirToPath(ExpandConstant('{app}'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromPath(ExpandConstant('{app}'));
end;

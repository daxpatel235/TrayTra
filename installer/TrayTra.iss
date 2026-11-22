; TrayTra online installer for Windows (Inno Setup 6), one per CPU: x64 or arm64. Build it with
; tools\build-installer.ps1, which first publishes the app into artifacts\publish\app-<arch>
; (self-contained .NET + frozen Python worker).
;
; Pages: Welcome -> License -> Install location -> Choose languages -> Options -> Ready ->
;        Download (progress, SHA-256 check, retry) -> Install -> Finish (launch TrayTra).
; Every language whose model is published can be chosen in setup (English is preselected). The
; chosen models are downloaded into C:\ProgramData\TrayTra\models\<id>\, the layout of the app's
; model catalog; languages can also be added or removed later in TrayTra's Settings → Models.

#ifndef AppVersion
  #define AppVersion "0.2.0"
#endif
; x64 or arm64; PublishDir must hold a build for the same architecture.
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\app-" + Arch
#endif

#define AppName "TrayTra"
#define AppExe "TrayTra.exe"
; Held by the running TrayTra.exe (src\TrayTra\Platform\SingleInstance.cs).
#define AppMutexName "TrayTra.SingleInstance.7d3f"
; The speech models come from the app's own model catalog (src\TrayTra.Core\Models\models.json):
; tools\build-installer.ps1 turns it into models-components.iss and models-code.iss in ModelsDir, so
; setup and app always offer the same, pinned files. Every file is checked against its SHA-256.
#ifndef ModelsDir
  #error Build with tools\build-installer.ps1: it generates the model list from models.json.
#endif

[Setup]
AppId={{6B1E2C34-8F0D-4A3B-9C1E-7D3F2A9B5E61}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
#if Arch == "arm64"
; Native build for Windows on ARM (Windows 11, ARM64).
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
MinVersion=10.0.22000
#elif Arch == "x64"
; x64 PCs; also runs on Windows 11 ARM PCs through x64 emulation.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004 (build 19041) or later, as the app requires.
MinVersion=10.0.19041
#else
  #error Arch must be x64 or arm64
#endif
LicenseFile=THIRD-PARTY-NOTICES.txt
OutputDir=..\artifacts\installer
OutputBaseFilename=TrayTra-Setup-{#AppVersion}-{#Arch}
SetupIconFile=..\assets\icons\app.ico
; Logo in the top-right corner of the setup pages (Inno picks the size for the display scale).
WizardSmallImageFile=..\assets\icons\wizard-small-55.bmp,..\assets\icons\wizard-small-69.bmp,..\assets\icons\wizard-small-83.bmp,..\assets\icons\wizard-small-110.bmp,..\assets\icons\wizard-small-138.bmp
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Setup asks to close a running TrayTra first. The uninstaller closes it itself (usAppMutexCheck in
; [Code]), so "Uninstall TrayTra…" in the tray menu works without extra prompts.
AppMutex={#AppMutexName}
CloseApplications=yes
; Languages are pre-ticked from what is installed now (InitializeWizard), not from the last setup
; (UsePreviousSetupType also covers the remembered component choices).
UsePreviousSetupType=no
; The autostart entry is per user (HKCU), written for the user running setup.
UsedUserAreasWarning=no

[Types]
Name: "full"; Description: "Recommended (app + English model)"
Name: "custom"; Description: "Custom"; Flags: iscustom

[Components]
Name: "app"; Description: "TrayTra app (about 250 MB installed)"; Types: full custom; Flags: fixed
; One per published language model, with its download size (English: Types full).
#include AddBackslash(ModelsDir) + "models-components.iss"

[Tasks]
Name: "autostart"; Description: "Start TrayTra when I sign in to Windows"
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[InstallDelete]
; An upgrade (or switching x64 <-> arm64) replaces the worker completely: old DLLs whose names changed
; between versions must not stay next to the new ones.
Type: filesandordirs; Name: "{app}\worker"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: app
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion; Components: app

[Dirs]
; Users may download and remove models from TrayTra's Settings → Models (no admin rights needed).
Name: "{commonappdata}\TrayTra\models"; Permissions: users-modify

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autoprograms}\{#AppName} Settings"; Filename: "{app}\{#AppExe}"; Parameters: "--settings"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TrayTra"; ValueData: """{app}\{#AppExe}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Start TrayTra now"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
; The worker normally exits with the tray; make sure no transcription process keeps files open.
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM TrayTra.Worker.exe"; Flags: runhidden; RunOnceId: "KillWorker"

[Code]
type
  // One catalog model. Component is '' for the voice detector, which every language needs.
  TModel = record
    Id, Component, Language: String;
    First, Count: Integer;  // its files in Files[]
  end;
  TModelFile = record
    Name, Url, Sha256: String;
    Size: Int64;
  end;

var
  DownloadPage: TDownloadWizardPage;
  Models: array of TModel;
  Files: array of TModelFile;
  Pending: array of Boolean;  // per model: downloaded on the Ready page, moved into place after install

procedure AddModel(const Id, Component, Language: String);
var
  N: Integer;
begin
  N := GetArrayLength(Models);
  SetArrayLength(Models, N + 1);
  Models[N].Id := Id;
  Models[N].Component := Component;
  Models[N].Language := Language;
  Models[N].First := GetArrayLength(Files);
  Models[N].Count := 0;
end;

procedure AddModelFile(const Name, Url, Sha256: String; Size: Int64);
var
  N: Integer;
begin
  N := GetArrayLength(Files);
  SetArrayLength(Files, N + 1);
  Files[N].Name := Name;
  Files[N].Url := Url;
  Files[N].Sha256 := Sha256;
  Files[N].Size := Size;
  Models[GetArrayLength(Models) - 1].Count := Models[GetArrayLength(Models) - 1].Count + 1;
end;

// RegisterCatalog: AddModel/AddModelFile calls for every published model (generated).
#include AddBackslash(ModelsDir) + "models-code.iss"

function ModelsDir(): String;
begin
  Result := ExpandConstant('{commonappdata}\TrayTra\models');
end;

// Same test as the app (ModelStore.IsInstalled): every file present with the catalog's size.
function IsInstalled(M: Integer): Boolean;
var
  I: Integer;
  Size: Int64;
begin
  Result := True;
  for I := Models[M].First to Models[M].First + Models[M].Count - 1 do
    if not FileSize64(ModelsDir() + '\' + Models[M].Id + '\' + Files[I].Name, Size) or (Size <> Files[I].Size) then
    begin
      Result := False;
      Exit;
    end;
end;

function IsVad(M: Integer): Boolean;
begin
  Result := Models[M].Component = '';
end;

function AnyLanguage(SelectedOnly: Boolean): Boolean;
var
  M: Integer;
begin
  Result := False;
  for M := 0 to GetArrayLength(Models) - 1 do
    if not IsVad(M) and (WizardIsComponentSelected(Models[M].Component) or (not SelectedOnly and IsInstalled(M))) then
      Result := True;
end;

// Chosen and not yet on this PC; the voice detector comes with any chosen language.
function NeedsDownload(M: Integer): Boolean;
begin
  if IsVad(M) then
    Result := AnyLanguage(True) and not IsInstalled(M)
  else
    Result := WizardIsComponentSelected(Models[M].Component) and not IsInstalled(M);
end;

// Downloads go to {tmp}\<model id>.<file name>: different models share file names.
function TempName(F, M: Integer): String;
begin
  Result := Models[M].Id + '.' + Files[F].Name;
end;

// TrayTra is already installed (this setup is an upgrade or a repair).
function IsUpgrade(): Boolean;
begin
  // The AppId from [Setup], without Inno's escaping "{{".
  Result := RegKeyExists(HKA, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6B1E2C34-8F0D-4A3B-9C1E-7D3F2A9B5E61}_is1');
end;

procedure InitializeWizard();
var
  M: Integer;
  Choice: String;
begin
  RegisterCatalog();
  SetArrayLength(Pending, GetArrayLength(Models));
  // On an upgrade, tick exactly the languages that are installed now: a language the user removed
  // in Settings → Models is not downloaded again (UsePreviousSetupType is off, see [Setup]).
  if IsUpgrade() then
  begin
    Choice := '';
    for M := 0 to GetArrayLength(Models) - 1 do
      if not IsVad(M) then
      begin
        if Choice <> '' then
          Choice := Choice + ',';
        if IsInstalled(M) then
          Choice := Choice + Models[M].Component
        else
          Choice := Choice + '!' + Models[M].Component;
      end;
    if Choice <> '' then
      WizardSelectComponents(Choice);
  end;
  WizardForm.SelectComponentsLabel.Caption :=
    'Choose the languages to download now. Each language has its own speech model. ' +
    'You can add or remove languages later in TrayTra''s Settings → Models.';
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the speech models. This can take a few minutes.', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  M, F: Integer;
  Any: Boolean;
begin
  Result := True;

  if (CurPageID = wpSelectComponents) and not AnyLanguage(False) then
  begin
    Result := SuppressibleMsgBox('Without a language model TrayTra cannot transcribe anything.' + #13#10 +
      'You can download one later in TrayTra''s Settings → Models.' + #13#10#13#10 + 'Continue without one?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDYES) = IDYES;
    Exit;
  end;

  if CurPageID = wpReady then
  begin
    DownloadPage.Clear;
    Any := False;
    for M := 0 to GetArrayLength(Models) - 1 do
    begin
      Pending[M] := NeedsDownload(M);
      if Pending[M] then
      begin
        Any := True;
        // The SHA-256 is checked by the download page; a mismatch counts as a failed download.
        for F := Models[M].First to Models[M].First + Models[M].Count - 1 do
          DownloadPage.Add(Files[F].Url, TempName(F, M), Files[F].Sha256);
      end;
    end;
    if not Any then
      Exit;
    DownloadPage.Show;
    try
      repeat
        try
          DownloadPage.Download;
          Result := True;
        except
          if DownloadPage.AbortedByUser then
          begin
            Result := False;
            Break;
          end;
          Result := False;
          if SuppressibleMsgBox('The download failed:' + #13#10 + GetExceptionMessage + #13#10#13#10 +
               'Check your internet connection and try again.', mbError, MB_RETRYCANCEL, IDCANCEL) = IDCANCEL then
            Break;
        end;
      until Result;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

// Copies a verified download from {tmp} into its model folder. A copy (not a move) so the file
// inherits the folder's permissions (users-modify, see [Dirs]): a file moved from the elevated
// account's temp folder would keep that account's private permissions, and other users, or a
// standard user who approved setup with an admin's password, could not read or remove it.
function InstallFile(F, M: Integer): Boolean;
var
  Src, Dst: String;
begin
  Src := ExpandConstant('{tmp}\') + TempName(F, M);
  Dst := ModelsDir() + '\' + Models[M].Id + '\' + Files[F].Name;
  ForceDirectories(ExtractFileDir(Dst));
  DeleteFile(Dst);
  Result := FileCopy(Src, Dst, False);
  DeleteFile(Src); // free the temp space right away (large files)
end;

procedure InstallModels();
var
  M, F: Integer;
  Ok: Boolean;
begin
  for M := 0 to GetArrayLength(Models) - 1 do
    if Pending[M] then
    begin
      WizardForm.StatusLabel.Caption := 'Installing the ' + Models[M].Language + ' model...';
      Ok := True;
      for F := Models[M].First to Models[M].First + Models[M].Count - 1 do
        Ok := InstallFile(F, M) and Ok;
      if not Ok then
        SuppressibleMsgBox('The ' + Models[M].Language + ' model could not be installed. ' +
          'Download it in TrayTra''s Settings → Models, or run this setup again.', mbError, MB_OK, IDOK);
    end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    InstallModels();
end;

// Closes a running TrayTra before files are removed: first asks it to quit (it saves any recording
// for recovery and stops the worker), then ends it if it is still running after 5 seconds.
procedure CloseRunningTrayTra();
var
  Code, I: Integer;
begin
  if not CheckForMutexes('{#AppMutexName}') then
    Exit;
  Log('TrayTra is running; asking it to quit.');
  Exec(ExpandConstant('{app}\{#AppExe}'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  for I := 1 to 50 do
  begin
    if not CheckForMutexes('{#AppMutexName}') then
      Exit;
    Sleep(100);
  end;
  Log('TrayTra did not quit in time; ending it.');
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(500);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  // Runs after the user confirmed the uninstall, just before the "app is running" check.
  if CurUninstallStep = usAppMutexCheck then
    CloseRunningTrayTra();

  if CurUninstallStep = usUninstall then
  begin
    // Autostart may also have been switched on from TrayTra's own Settings window.
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'TrayTra');
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    if UninstallSilent then
      Exit;
    if MsgBox('Also delete the downloaded speech models, your TrayTra settings, logs and any unfinished recordings?' + #13#10#13#10 +
              'Your transcripts in Documents\Transcripts are never deleted.' + #13#10#13#10 +
              'Choose No to keep them (for example, to reinstall later without downloading again).',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DelTree(ExpandConstant('{commonappdata}\TrayTra'), True, True, True);
      DelTree(ExpandConstant('{userappdata}\TrayTra'), True, True, True);
      DelTree(ExpandConstant('{localappdata}\TrayTra'), True, True, True);
    end;
  end;
end;

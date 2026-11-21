; TrayTra online installer (Inno Setup 6). Build it with tools\build-installer.ps1, which first
; publishes the app into artifacts\publish\app (self-contained .NET + frozen Python worker).
;
; Pages: Welcome -> License -> Install location -> Choose models -> Options -> Ready ->
;        Download (progress, SHA-256 check, retry) -> Install -> Finish (launch TrayTra).
; Models are downloaded from the official sherpa-onnx GitHub releases and installed into
; C:\ProgramData\TrayTra\models\ (the same layout tools\get-models.ps1 creates).

#ifndef AppVersion
  #define AppVersion "0.1.0"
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
#define ModelBase "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models"
#define ParakeetFile "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2"
#define ParakeetSha "6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714"
#define VadFile "silero_vad.onnx"
#define VadSha "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6"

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
; TrayTra.exe holds this mutex (src\TrayTra\Platform\SingleInstance.cs); setup and uninstall ask
; to close it first.
AppMutex=TrayTra.SingleInstance.7d3f
CloseApplications=yes
; The autostart entry is per user (HKCU), written for the user running setup.
UsedUserAreasWarning=no

[Types]
Name: "full"; Description: "Recommended (app + English model)"
Name: "custom"; Description: "Custom"; Flags: iscustom

[Components]
Name: "app"; Description: "TrayTra app (about 250 MB installed)"; Types: full custom; Flags: fixed
Name: "english"; Description: "English model: NVIDIA Parakeet TDT 0.6B v2 + Silero VAD (about 465 MB download, 650 MB installed)"; Types: full

[Tasks]
Name: "autostart"; Description: "Start TrayTra when I sign in to Windows"
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: app
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion; Components: app

[Dirs]
Name: "{commonappdata}\TrayTra\models"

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
var
  DownloadPage: TDownloadWizardPage;

function ModelsDir(): String;
begin
  Result := ExpandConstant('{commonappdata}\TrayTra\models');
end;

function EnglishInstalled(): Boolean;
begin
  Result := FileExists(ModelsDir() + '\parakeet-v2-en\tokens.txt')
        and FileExists(ModelsDir() + '\parakeet-v2-en\encoder.int8.onnx')
        and FileExists(ModelsDir() + '\silero-vad\{#VadFile}');
end;

function NeedEnglishDownload(): Boolean;
begin
  Result := WizardIsComponentSelected('english') and not EnglishInstalled();
end;

procedure InitializeWizard();
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the speech model. This can take a few minutes.', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if (CurPageID = wpSelectComponents) and not WizardIsComponentSelected('english') and not EnglishInstalled() then
  begin
    Result := SuppressibleMsgBox('Without the English model TrayTra cannot transcribe anything.' + #13#10 +
      'You can install it later by running this setup again.' + #13#10#13#10 + 'Continue without it?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDYES) = IDYES;
    Exit;
  end;

  if (CurPageID = wpReady) and NeedEnglishDownload() then
  begin
    DownloadPage.Clear;
    // The SHA-256 is checked by the download page; a mismatch counts as a failed download.
    DownloadPage.Add('{#ModelBase}/{#ParakeetFile}', '{#ParakeetFile}', '{#ParakeetSha}');
    DownloadPage.Add('{#ModelBase}/{#VadFile}', '{#VadFile}', '{#VadSha}');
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

procedure InstallEnglishModel();
var
  Target, Archive: String;
  Code: Integer;
begin
  Target := ModelsDir() + '\parakeet-v2-en';
  Archive := ExpandConstant('{tmp}\{#ParakeetFile}');
  WizardForm.StatusLabel.Caption := 'Installing the English speech model...';
  ForceDirectories(Target);
  // tar.exe (bsdtar) ships with Windows 10 1803+. The archive has one top-level folder; strip it.
  if not Exec(ExpandConstant('{sys}\tar.exe'), '-xjf "' + Archive + '" -C "' + Target + '" --strip-components=1',
              '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
  begin
    SuppressibleMsgBox('The English model could not be unpacked (tar exit code ' + IntToStr(Code) + ').' + #13#10 +
      'Run this setup again to retry.', mbError, MB_OK, IDOK);
    Exit;
  end;
  DelTree(Target + '\test_wavs', True, True, True); // samples inside the archive, not needed

  ForceDirectories(ModelsDir() + '\silero-vad');
  if not FileCopy(ExpandConstant('{tmp}\{#VadFile}'), ModelsDir() + '\silero-vad\{#VadFile}', False) then
    SuppressibleMsgBox('The voice detection model could not be installed. Run this setup again to retry.', mbError, MB_OK, IDOK);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and NeedEnglishDownload() then
    InstallEnglishModel();
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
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

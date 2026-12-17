; Linpack OC installer (Inno Setup 7). Built by build.ps1, which passes AppVersion and StageDir.
;   ISCC /DAppVersion=1.0.0 /DStageDir=..\build\app LinpackOC.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef StageDir
  #define StageDir "..\build\app"
#endif
; Shown in "Installed apps" and in the file properties. Change it to your name or handle.
#define AppPublisher "AoTofu"
#define AppURL "https://github.com/AoTofu/LinpackOC"

[Setup]
; Keep this id forever: Windows uses it to recognize upgrades and to uninstall.
AppId={{6F3B2C1E-8A4D-4E7B-9C21-5D0A7E93B4F2}
AppName=Linpack OC
AppVersion={#AppVersion}
AppVerName=Linpack OC {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Linpack OC Setup
VersionInfoProductName=Linpack OC
; Per-user install by default, so no administrator rights are needed; the user may choose all users.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
DefaultDirName={autopf}\LinpackOC
DisableProgramGroupPage=yes
DefaultGroupName=Linpack OC
UninstallDisplayName=Linpack OC
UninstallDisplayIcon={app}\LinpackOC.exe
; WinUI 3 needs Windows 10 1809 or later; the app and the benchmark are x64 only.
MinVersion=10.0.17763
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
LicenseFile=eula-de.txt
SetupIconFile=..\app\Assets\app.ico
WizardStyle=modern dynamic
WizardSizePercent=110
OutputDir=..\dist
OutputBaseFilename=LinpackOC-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
; ask to close a running copy before files are replaced (the app holds this mutex)
AppMutex=LinpackOC-SingleInstance
CloseApplications=yes
RestartApplications=no
#ifdef Sign
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; files of an older version that a newer one no longer has
Type: filesandordirs; Name: "{app}\engine"

[Icons]
Name: "{autoprograms}\Linpack OC"; Filename: "{app}\LinpackOC.exe"; Comment: "CPU-OC-Stabilität schnell prüfen"
Name: "{autodesktop}\Linpack OC"; Filename: "{app}\LinpackOC.exe"; Comment: "CPU-OC-Stabilität schnell prüfen"; Tasks: desktopicon

[Run]
Filename: "{app}\LinpackOC.exe"; Description: "{cm:LaunchProgram,Linpack OC}"; Flags: nowait postinstall skipifsilent

[Code]
// Test history lives in %LOCALAPPDATA%\LinpackOC. Keep it unless the user asks to delete it,
// so that uninstalling to reinstall does not lose the reference results.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  DataDir := ExpandConstant('{localappdata}\LinpackOC');
  if not DirExists(DataDir) then Exit;
  if SuppressibleMsgBox('Sollen auch Testverlauf und Einstellungen gelöscht werden?' + #13#10 + #13#10 +
       'Wenn Sie die Anwendung nur neu installieren möchten, wählen Sie „Nein“.' + #13#10 + DataDir,
       mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
    DelTree(DataDir, True, True, True);
end;

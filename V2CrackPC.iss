; V2CrackPC Inno Setup 6 script
; Build via build-installer.ps1 or:
;   ISCC.exe /DSourceDir="dist\stage" /DMyAppVersion="1.0.0-beta.1" V2CrackPC.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0-beta.10.1"
#endif

#ifndef SourceDir
  #define SourceDir "dist\stage"
#endif

#ifndef OutputDir
  #define OutputDir "dist"
#endif

[Setup]
AppId={{B4E7F9C1-5C2E-4A3E-9F63-8E7A1D2C4B09}
AppName=V2CrackPC
AppVersion={#MyAppVersion}
AppVerName=V2CrackPC {#MyAppVersion}
AppPublisher=wifitldev
AppPublisherURL=https://github.com/wifitldev/v2crackpc
AppSupportURL=https://t.me/v2crackNG
AppUpdatesURL=https://github.com/wifitldev/v2crackpc
DefaultDirName={autopf}\V2CrackPC
DefaultGroupName=V2CrackPC
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutputDir}
OutputBaseFilename=v2crackPC-Setup
SetupIconFile=V2CrackPC.ico
UninstallDisplayIcon={app}\V2CrackPC.exe
UninstallDisplayName=V2CrackPC
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic
DisableProgramGroupPage=yes
CloseApplications=yes
CloseApplicationsFilter=V2CrackPC.exe
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.LaunchApp=Запустить V2CrackPC
english.LaunchApp=Launch V2CrackPC
russian.AutostartTask=Запускать вместе с Windows (в трее)
english.AutostartTask=Start with Windows (minimized to tray)
russian.WebView2Missing=На этом ПК не найден Microsoft Edge WebView2 Runtime. Он необходим для отображения интерфейса V2CrackPC.%n%nОткрыть официальную загрузку Microsoft WebView2 Runtime прямо сейчас?
english.WebView2Missing=Microsoft Edge WebView2 Runtime was not detected on this PC. It is required to render the V2CrackPC interface.%n%nOpen the official Microsoft WebView2 Runtime download now?
russian.DeleteUserData=Удалить также сохранённые профили, подписки и настройки V2CrackPC?
english.DeleteUserData=Also delete saved V2CrackPC profiles, subscriptions, and settings?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Main executable and WebView2 assemblies
Source: "{#SourceDir}\V2CrackPC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Microsoft.Web.WebView2.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Microsoft.Web.WebView2.WinForms.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion

; WebView2 UI assets
Source: "{#SourceDir}\ui\index.html"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "{#SourceDir}\ui\lucide.min.js"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "{#SourceDir}\ui\qr.js"; DestDir: "{app}\ui"; Flags: ignoreversion
Source: "{#SourceDir}\ui\LICENSE-lucide.txt"; DestDir: "{app}\ui"; Flags: ignoreversion

; Xray core, geo databases, and Wintun driver
Source: "{#SourceDir}\cores\xray\xray.exe"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\wintun.dll"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\geoip.dat"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\geosite.dat"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\geoip-countries.dat"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\LICENSE"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\LICENSE-Wintun"; DestDir: "{app}\cores\xray"; Flags: ignoreversion
Source: "{#SourceDir}\cores\xray\README.md"; DestDir: "{app}\cores\xray"; Flags: ignoreversion

; qWDTT native latency probe engine
Source: "{#SourceDir}\cores\qwdtt\qwdtt.exe"; DestDir: "{app}\cores\qwdtt"; Flags: ignoreversion
Source: "{#SourceDir}\cores\qwdtt\LICENSE"; DestDir: "{app}\cores\qwdtt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\V2CrackPC"; Filename: "{app}\V2CrackPC.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\V2CrackPC"; Filename: "{app}\V2CrackPC.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "V2CrackPC"; ValueData: """{app}\V2CrackPC.exe"" --minimized"; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\V2CrackPC.exe"; Description: "{cm:LaunchApp}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[Code]
const
  WebView2Guid = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function HasWebView2Runtime(): Boolean;
var
  Ver: String;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\' + WebView2Guid, 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2Guid, 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\' + WebView2Guid, 'pv', Ver) and (Ver <> '') and (Ver <> '0.0.0.0'));
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrCode: Integer;
begin
  if (CurStep = ssPostInstall) and (not WizardSilent) and (not HasWebView2Runtime()) then
  begin
    if MsgBox(CustomMessage('WebView2Missing'), mbConfirmation, MB_YESNO or MB_DEFBUTTON1) = IDYES then
      ShellExec('open', 'https://go.microsoft.com/fwlink/p/?LinkId=2124703', '', '', SW_SHOWNORMAL, ewNoWait, ErrCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'V2CrackPC');
    DataDir := ExpandConstant('{localappdata}\V2CrackPC');
    if (not UninstallSilent) and DirExists(DataDir) then
    begin
      if MsgBox(CustomMessage('DeleteUserData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;

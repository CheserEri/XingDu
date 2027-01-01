#ifndef MyAppVersion
  #define MyAppVersion "0.14.6"
#endif

#ifndef PublishDir
  #define PublishDir "..\build\XingDu-Windows"
#endif

#ifndef OutputDir
  #define OutputDir "..\build"
#endif

#ifndef OutputBaseFilename
  #define OutputBaseFilename "XingDu-Windows-x64-Setup"
#endif

#define MyAppName "星渡"
#define MyAppPublisher "XingDu"
#define MyAppURL "https://sanzhisan.xyz/xingdu"
#define MyAppExeName "XingDu.exe"

[Setup]
AppId={{9C3B6E4A-2F17-4D8B-B5A6-1E7D0C93F256}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
DefaultDirName={autopf}\XingDu
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\src\XingDu.App\Resources\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Windows Installer (Controller & Host)
VersionInfoProductName={#MyAppName}

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl,ChineseSimplified.isl"
Name: "chinesetraditional"; MessagesFile: "compiler:Default.isl,ChineseTraditional.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
chinesesimplified.ShortcutComment=星渡 - 免费开源远程控制与单应用无缝窗口工具
chinesetraditional.ShortcutComment=星渡 - 免費開源遠端控制與單應用無縫視窗工具
english.ShortcutComment=XingDu - Free open-source remote control & seamless app windows
japanese.ShortcutComment=星渡 - 無料・オープンソースのリモート操作＆シームレスアプリウィンドウツール
korean.ShortcutComment=XingDu - 무료 오픈소스 원격 제어 및 개별 앱 창 도구
german.ShortcutComment=XingDu – Kostenlose Open-Source-Fernsteuerung & nahtlose App-Fenster
spanish.ShortcutComment=XingDu - Control remoto gratuito y de código abierto con ventanas integradas
french.ShortcutComment=XingDu - Contrôle à distance gratuit et open source avec fenêtres d'applications transparentes
brazilianportuguese.ShortcutComment=XingDu - Controle remoto gratuito e open source com janelas individuais
russian.ShortcutComment=XingDu — бесплатное удалённое управление и бесшовные окна приложений

; NOTE: Setup intentionally exposes no [Tasks] picker: the "Select Additional Tasks" wizard page
; is only created when [Tasks] entries exist. The SYSTEM background service is always installed
; (Setup itself is PrivilegesRequired=admin, so elevation is requested by UAC once at launch) and
; the desktop shortcut is always created. Boot auto-start is NOT an install-time choice — it is a
; user setting inside the app (Settings -> Launch at startup), which switches the service start type.

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "{cm:ShortcutComment}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "{cm:ShortcutComment}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--install-service"; Flags: runhidden waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall-service"; RunOnceId: "UninstallXingDuService"; Flags: runhidden waituntilterminated

[Code]
const
  EVENT_MODIFY_STATE = $0002;

function OpenEventW(dwDesiredAccess: Cardinal; bInheritHandle: BOOL; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  EvHandle: THandle;
  ResultCode: Integer;
begin
  Result := '';
  // Stop XingDuService (if installed) so XingDu.exe is unlocked before overwriting.
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop XingDuService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  EvHandle := OpenEventW(EVENT_MODIFY_STATE, False, 'Global\XingDu.ServiceHost.Stop.v1');
  if EvHandle <> 0 then
  begin
    SetEvent(EvHandle);
    CloseHandle(EvHandle);
  end;

  EvHandle := OpenEventW(EVENT_MODIFY_STATE, False, 'Local\XingDu.TakeoverExit.v1');
  if EvHandle <> 0 then
  begin
    SetEvent(EvHandle);
    CloseHandle(EvHandle);
  end;

  Sleep(1200);
end;

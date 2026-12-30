#ifndef MyAppVersion
  #define MyAppVersion "1.0.3"
#endif

#define MyAppName "HubSMX"
#define MyAppPublisher "SMX"
#define MyAppExeName "HubSMX.exe"
#define MyAppURL "https://github.com/sunmanxu/HubSMX"

[Setup]
AppId={{7C3E6A2D-9B4F-4D7E-A1C5-2F8B6E3D1A90}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=HubSMX 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
DefaultDirName=E:\Program Files\HubSMX
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\..\dist-installer
OutputBaseFilename=HubSMX-Setup-v{#MyAppVersion}-win-x64
SetupIconFile=..\..\src\HubSMX\Assets\hubsmx.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
CloseApplications=no
RestartApplications=no
SetupLogging=yes
DisableWelcomePage=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#SourcePath}ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce
Name: "autostart"; Description: "登录 Windows 后自动在托盘运行（开机自启）"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
Source: "..\..\dist-installer\app\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "HubSMX 桌面控制中枢"
Name: "{autoprograms}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Comment: "HubSMX 桌面控制中枢"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/End /TN ""HubSMX"""; Flags: runhidden; RunOnceId: "HubSMXStopTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""HubSMX"" /F"; Flags: runhidden; RunOnceId: "HubSMXDeleteTask"
Filename: "{sys}\taskkill.exe"; Parameters: "/IM HubSMX.exe /F /T"; Flags: runhidden; RunOnceId: "HubSMXKillProcess"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN "HubSMX"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM HubSMX.exe /F /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(700);
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('autostart') then
      Exec(ExpandConstant('{sys}\schtasks.exe'),
        '/Create /TN "HubSMX" /TR "\"' + ExpandConstant('{app}\{#MyAppExeName}') + '\" --tray" /SC ONLOGON /RL HIGHEST /F',
        '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
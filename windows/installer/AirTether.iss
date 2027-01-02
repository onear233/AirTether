; AirTether Inno Setup 6 安装包脚本
; 通常由 windows\pack.ps1 自动传入版本号与路径，也可直接用 ISCC.exe 编译

#ifndef MyAppVersion
  #define MyAppVersion "1.4.0"
#endif

#ifndef MyPublishDir
  #define MyPublishDir "..\publish\installer-win-x64"
#endif

#ifndef MyOutputDir
  #define MyOutputDir "..\dist"
#endif

#ifndef MyOutputBaseFilename
  #define MyOutputBaseFilename "AirTether-Setup-" + MyAppVersion + "-win-x64"
#endif

#define MyAppName "AirTether"
#define MyAppExeName "AirTether.exe"
#define MyAppPublisher "AirTether"
#define MyAppURL "https://github.com/onear233/AirTether"

[Setup]
AppId={{8F6D3C9A-4B2E-4D71-9E15-3A8C7B2E6F01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 默认每用户免管理员安装，与程序 HKCU 开机自启及右键菜单权限保持一致
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\Assets\AirTether.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir={#MyOutputDir}
OutputBaseFilename={#MyOutputBaseFilename}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; 复用程序全局互斥锁，升级/卸载时自动检测正在运行的托盘实例
AppMutex=Global\AirTetherTrayAppMutex
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no

[Languages]
; 若本机已放入 ChineseSimplified.isl 则自动启用简体中文，否则回退为内置默认语言
#if FileExists(AddBackslash(SourcePath) + "ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
#elif FileExists(CompilerPath + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#else
Name: "english"; MessagesFile: "compiler:Default.isl"
#endif

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; Flags: unchecked
Name: "autostart"; Description: "开机自动启动 {#MyAppName}"; Flags: unchecked

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; 设置 AppUserModelID="AirTether.App" 与 IncomingCallNotifier.cs 保持一致，确保原生通知可用
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; AppUserModelID: "AirTether.App"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; AppUserModelID: "AirTether.App"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AirTether"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // 清理应用内可能写入的开机自启与资源管理器右键菜单注册表项
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'AirTether');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shell\AirTetherSendToPhone');
  end;
end;

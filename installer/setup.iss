; ============================================================
;  Aurora —— Inno Setup 安装包脚本
;
;  用法：
;    iscc installer\setup.iss /DAppVersion=0.1
;    （或直接运行 installer\build-installer.ps1，它会先发布再调用本脚本）
;
;  安装位置策略：
;    默认「为所有用户安装」→ C:\Program Files\Aurora（需要管理员）
;    也可以在安装向导第一步选「仅为我安装」→ %LocalAppData%\Programs\...
;    两种方式都允许自定义目录。
; ============================================================

#ifndef AppVersion
  #define AppVersion "0.2.1"
#endif

#define AppName "Aurora"
#define AppPublisher "lishangi688"
#define AppExeName "Aurora.exe"
#define SourceDir "..\dist\Aurora"

; 直接运行 ISCC 和运行打包脚本都复用启动页插画，图片只嵌入安装器。
#define PowerShell GetEnv("SystemRoot") + "\System32\WindowsPowerShell\v1.0\powershell.exe"
#if Exec(PowerShell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File build-artwork.ps1", SourcePath, 1, SW_HIDE) != 0
  #error Failed to prepare the Aurora wizard artwork
#endif

[Setup]
AppId={{B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/lishangi688/adofai-aurora
AppSupportURL=https://github.com/lishangi688/adofai-aurora/issues
AppUpdatesURL=https://github.com/lishangi688/adofai-aurora/releases

; 默认装到 Program Files（所有用户）；允许在向导里改为「仅为我安装」
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

; Inno 在 UAC 提权之前确定范围，升级时自动沿用原范围，避免把用户级安装升级到 Program Files。
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
UsePreviousPrivileges=yes
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes

OutputDir=..\dist\installer
OutputBaseFilename=Aurora-Setup-{#AppVersion}
SetupIconFile=..\src\AdofaiModManager\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
; 旧版卸载日志包含递归删除 Resources 的指令。不能追加它，否则连后来放进去的用户文件也会被删。
UninstallLogMode=overwrite
LicenseFile=..\LICENSE

Compression=lzma2/max
SolidCompression=yes
#if Ver >= EncodeVer(6, 6, 0)
WizardStyle=modern dynamic
; 动态主题会单独加载暗色资源，省略时会回退到 Inno 自带的插画。
WizardImageFileDynamicDark=..\dist\aurora-finish.bmp
WizardSmallImageFileDynamicDark=..\src\AdofaiModManager\Assets\app-128.png
#else
WizardStyle=modern
#endif
WizardImageFile=..\dist\aurora-finish.bmp
#if Ver >= EncodeVer(6, 5, 2)
WizardSmallImageFile=..\src\AdofaiModManager\Assets\app-128.png
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=yes
MinVersion=10.0.17763
DisableWelcomePage=yes
DisableDirPage=no
DisableReadyPage=yes

; 跟随 Windows 界面语言自动选择；不弹语言选择框（中文优先）
LanguageDetectionMethod=uilanguage
ShowLanguageDialog=no

[Languages]
; 第一项是默认语言
Name: "chinese"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
; 安装范围决定 UAC、注册表和默认目录，必须在创建向导前通过 Inno 的原生选择框设置。
chinese.PrivilegesRequiredOverrideTitle=Aurora 安装范围
english.PrivilegesRequiredOverrideTitle=Aurora install scope
chinese.PrivilegesRequiredOverrideInstruction=谁可以在这台电脑上使用 Aurora？
english.PrivilegesRequiredOverrideInstruction=Who can use Aurora on this computer?
chinese.PrivilegesRequiredOverrideText1=为所有用户安装 %1 需要管理员权限。下一步可以快速安装，或更改目录和快捷方式。
english.PrivilegesRequiredOverrideText1=Installing %1 for all users requires administrator permission. Next, install right away or customize the folder and shortcuts.

[CustomMessages]
chinese.InstallTitle=安装 Aurora {#AppVersion}
english.InstallTitle=Install Aurora {#AppVersion}
chinese.UpgradeTitle=升级 Aurora   %1  →  {#AppVersion}
english.UpgradeTitle=Update Aurora   %1  →  {#AppVersion}
chinese.InstallHint=选择“快速安装”即表示接受 MIT 许可证。
english.InstallHint=By installing Aurora you agree to the MIT license.
chinese.UpgradeHint=保留游戏实例、收藏、配置及快捷方式设置。请等待 Mod 和加载器操作完成后再升级。
english.UpgradeHint=Games, favorites, settings and shortcuts are kept. Finish any mod or loader changes before updating.
chinese.QuickInstall=快速安装(&I)
english.QuickInstall=&Install now
chinese.Upgrade=覆盖升级(&U)
english.Upgrade=&Update
chinese.Options=安装选项(&O)
english.Options=&Options
chinese.Collapse=收起选项(&O)
english.Collapse=Hide &options
chinese.StartMenu=创建开始菜单快捷方式(&S)
english.StartMenu=Create &Start menu shortcuts
chinese.ScopeUser=仅当前用户
english.ScopeUser=Current user
chinese.ScopeAll=所有用户
english.ScopeAll=All users
chinese.Location=安装位置(&P)  ·  %1
english.Location=Install &path  ·  %1
chinese.License=查看许可证(&L)
english.License=View &license
chinese.Writing=Aurora 正在写入游戏目录。请等待 Mod 或加载器操作完成，再重试安装。
english.Writing=Aurora is writing to the game folder. Wait for the mod or loader operation to finish, then try again.
chinese.Progress=正在安装 Aurora
english.Progress=Installing Aurora

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 固实压缩时将首页图片放在最前，打开向导无需先解压整个应用。
Source: "..\dist\aurora-banner.bmp"; Flags: dontcopy
; 注意：排除安装器自身的输出目录，避免递归
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
#include "wizard.iss"

// 卸载时询问是否删除用户数据（配置/收藏/日志）。
// 默认按钮是「否」——保守起见不删；静默卸载也一律不删。
// 注意：无论选什么，都不会碰游戏目录里的 mod。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir, LocalDir: string;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;

  if UninstallSilent then
    exit;

  DataDir := ExpandConstant('{userappdata}\AdofaiModManager');
  LocalDir := ExpandConstant('{localappdata}\AdofaiModManager');

  if (not DirExists(DataDir)) and (not DirExists(LocalDir)) then
    exit;

  if MsgBox('是否同时删除本软件的配置、收藏与日志？' + #13#10 + #13#10 +
            '选择「否」会保留它们，以后重新安装仍然有效。' + #13#10 +
            '无论选什么，都不会影响游戏目录里的 mod。',
            mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    DelTree(DataDir, True, True, True);
    DelTree(LocalDir, True, True, True);
  end;
end;

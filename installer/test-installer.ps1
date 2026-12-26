# 仅在一次性 Windows runner 上调用真实安装程序。安装记录和快捷方式使用与正式版相同的标识。
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or !$env:RUNNER_TEMP -or ![Environment]::Is64BitProcess) {
    throw '请仅在 GitHub 托管的 Windows x64 runner 上运行此脚本。'
}

$uninstall = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34}_is1'
$userDesktop = Join-Path ([Environment]::GetFolderPath('DesktopDirectory', 'DoNotVerify')) 'Aurora.lnk'
$commonDesktop = Join-Path ([Environment]::GetFolderPath('CommonDesktopDirectory', 'DoNotVerify')) 'Aurora.lnk'
$protectedPaths = @(
    "HKCU:\$uninstall", "HKLM:\$uninstall", $userDesktop, $commonDesktop,
    "$env:LOCALAPPDATA\Programs\Aurora", "$env:ProgramFiles\Aurora",
    "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Aurora",
    "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Aurora"
)
foreach ($path in $protectedPaths) {
    if (Test-Path -LiteralPath $path) { throw "发现已有的 Aurora 安装记录或文件，停止测试：$path" }
}

# 在 runner 临时目录复现打包脚本的相对路径。用真实的 Release 程序和版本标记验证文件覆盖，
# 无需为每次测试压缩两份完整的自包含运行时。
$repo = Split-Path -Parent $PSScriptRoot
$root = Join-Path $env:RUNNER_TEMP "Aurora-Setup-$([Guid]::NewGuid().ToString('N'))"
$payload = Join-Path $root 'dist\Aurora'
New-Item -ItemType Directory -Path "$root\src\AdofaiModManager", "$payload\Resources" | Out-Null
Copy-Item -LiteralPath $PSScriptRoot -Destination "$root\installer" -Recurse
Copy-Item -LiteralPath "$repo\LICENSE" -Destination $root
Copy-Item -LiteralPath "$repo\src\AdofaiModManager\Assets" -Destination "$root\src\AdofaiModManager" -Recurse
Copy-Item -LiteralPath "$repo\src\AdofaiModManager\bin\Release\net10.0-windows\Aurora.exe" -Destination $payload

# 测试包只有 apphost，没有完整的 .NET 发布目录。仅替换临时脚本中 [Run] 的执行目标，
# 保留正式包的 Description 和 Flags，验证两种完成动作和静默安装是否按预期执行任务。
$setupFile = "$root\installer\setup.iss"
$setup = Get-Content -LiteralPath $setupFile -Raw
$runTarget = 'Filename: "{app}\{#AppExeName}"; Description:'
if (!$setup.Contains($runTarget)) { throw '未找到预期的 Aurora 启动任务。' }
$setup.Replace($runTarget, 'Filename: "{sys}\whoami.exe"; BeforeInstall: RecordLaunch; Description:') |
    Set-Content -LiteralPath $setupFile -Encoding utf8BOM
@'
[Code]
procedure RecordLaunch;
begin
  Log('Aurora postinstall launch');
end;
'@ | Add-Content -LiteralPath $setupFile -Encoding utf8

# 仅在临时旧版安装包中还原历史卸载规则，检查升级后是否仍会误删用户文件。
# 非静默启动时只给测试向导自身投递 WM_CLOSE，检查取消前的控件状态。
@'
#include "setup.iss"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Resources"

[Code]
<event('CurPageChanged')>
procedure SmokeClose(PageID: Integer);
var
  ControlsOK: Boolean;
begin
  if (not WizardSilent) and (PageID = wpSelectDir) then
  begin
    ControlsOK := (ActiveLanguage = 'chinese') and HeroTitle.Visible and (HeroTitle.Caption = 'Aurora') and
      (WizardForm.NextButton.Caption = CustomMessage('QuickInstall')) and LicenseButton.Visible and
      OptionsButton.Visible and WizardForm.DirEdit.ReadOnly and not DesktopCheck.Visible and
      (Pos('MIT License', WizardForm.LicenseMemo.Lines.Text) > 0);
    ToggleOptions(OptionsButton);
    ControlsOK := ControlsOK and (not WizardForm.DirEdit.ReadOnly) and
      WizardForm.DirBrowseButton.Visible and DesktopCheck.Visible and StartMenuCheck.Visible and
      (WizardForm.DirEdit.Text = ExpandConstant('{param:DIR|}')) and
      (DesktopCheck.Checked <> StartMenuCheck.Checked);
    ToggleOptions(OptionsButton);
    if ControlsOK and WizardForm.DirEdit.ReadOnly and not DesktopCheck.Visible then
    begin
      if DesktopCheck.Checked <> IsAdminInstallMode then
        Log('Aurora smoke options passed')
      else
        Log('Aurora smoke alternate scope passed');
    end;
    PostMessage(WizardForm.Handle, $0010, 0, 0);
  end;
end;

<event('CancelButtonClick')>
procedure SmokeCancel(PageID: Integer; var Cancel, Confirm: Boolean);
begin
  if PageID = wpSelectDir then
    Log('Aurora smoke cancelled at wpSelectDir');
  Confirm := False;
end;
'@ | Set-Content -LiteralPath "$root\installer\legacy.iss" -Encoding utf8BOM

# 在临时脚本中驱动升级向导，当前用户选择「稍后启动」，所有用户选择「启动 Aurora」。
@'
#include "setup.iss"

[Code]
<event('CurPageChanged')>
procedure SmokeUpgrade(PageID: Integer);
begin
  if WizardSilent then Exit;
  if PageID = wpSelectDir then
  begin
    if (PreviousVersion = '0.1.0') and (Pos('0.1.0', HeroVersion.Caption) > 0) and
       (Pos('0.2.0', HeroVersion.Caption) > 0) and WizardForm.DirEdit.ReadOnly and
       not OptionsButton.Visible and (WizardForm.NextButton.Caption = CustomMessage('Upgrade')) then
      Log('Aurora upgrade confirmation passed');
    PostMessage(WizardForm.NextButton.Handle, $00F5, 0, 0);
  end
  else if PageID = wpInstalling then
  begin
    if WizardForm.ProgressGauge.Visible and PercentLabel.Visible and not LicenseButton.Visible then
      Log('Aurora progress passed');
  end
  else if PageID = wpFinished then
  begin
    Log('Aurora finish: ' + HeroTitle.Caption + ' / ' + WizardForm.NextButton.Caption +
      ' / ' + PercentLabel.Caption + ' / tasks=' + IntToStr(WizardForm.RunList.Items.Count));
    if CloseButton.Visible and not WizardForm.RunList.Visible and
       (WizardForm.NextButton.Caption = CustomMessage('Launch')) and
       (HeroTitle.Caption = '升级完成') and (PercentLabel.Caption = '100%') then
      Log('Aurora finish passed');
    if IsAdminInstallMode then PostMessage(WizardForm.NextButton.Handle, $00F5, 0, 0)
    else PostMessage(CloseButton.Handle, $00F5, 0, 0);
  end;
end;

<event('NextButtonClick')>
function SmokeFinish(PageID: Integer): Boolean;
begin
  Result := True;
  if (PageID = wpFinished) and not WizardSilent then
    if WizardForm.RunList.Checked[0] = IsAdminInstallMode then Log('Aurora launch choice passed');
end;
'@ | Set-Content -LiteralPath "$root\installer\upgrade.iss" -Encoding utf8BOM

$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (!(Test-Path -LiteralPath $iscc)) { $iscc = (Get-Command ISCC.exe).Source }
foreach ($version in '0.1.0', '0.2.0') {
    Set-Content -LiteralPath "$payload\Resources\version.txt" -Value $version -NoNewline
    $source = if ($version -eq '0.1.0') { 'legacy.iss' } else { 'upgrade.iss' }
    & $iscc "/DAppVersion=$version" "$root\installer\$source"
    if ($LASTEXITCODE -ne 0) { throw "ISCC 编译 $version 失败，退出码 $LASTEXITCODE" }
}

# 仅在一次性 runner 上给 Inno 自己的原生范围框发送 TDM_CLICK_BUTTON，
# 不操作桌面焦点。模板默认 admin，因此 IDYES 为所有用户，IDNO 为当前用户。
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class AuroraScopeDialog {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr window, int message, int id, int value);
}
'@

function Invoke-AuroraSetup([string]$file, [string]$options, [string]$stage,
                            [int]$expectedExitCode = 0, [switch]$interactive, [int]$scopeButton = 0) {
    Write-Host "==> $stage"
    $log = Join-Path $root "$stage.log"
    $mode = if ($interactive) { '/SP-' } else { '/VERYSILENT /SUPPRESSMSGBOXES' }
    $arguments = "$mode /NORESTART /LOG=`"$log`" $options"
    $process = Start-Process -FilePath $file -ArgumentList $arguments -Wait:(!$interactive) -PassThru -WindowStyle Hidden
    if ($scopeButton) {
        $title = 'Aurora 安装范围'
        # PowerShell 会把 IntPtr.Zero 转换为真，必须显式判断窗口句柄并等到对话框可见。
        $dialog = [IntPtr]::Zero
        for ($i = 0; $i -lt 100 -and !$process.HasExited; $i++) {
            $dialog = [AuroraScopeDialog]::FindWindow('#32770', $title)
            if ($dialog -ne [IntPtr]::Zero -and [AuroraScopeDialog]::IsWindowVisible($dialog)) { break }
            Start-Sleep -Milliseconds 100
        }
        if ($dialog -eq [IntPtr]::Zero -or ![AuroraScopeDialog]::IsWindowVisible($dialog) -or
            ![AuroraScopeDialog]::PostMessage($dialog, 0x466, $scopeButton, 0)) {
            throw "$stage 未找到或未能操作安装范围选择框。"
        }
    }
    if ($interactive -and !$process.WaitForExit(30000)) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 40 }
        throw "$stage 向导未在 30 秒内退出。"
    }
    if ($process.ExitCode -ne $expectedExitCode) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 40 }
        throw "$stage 失败，预期退出码 $expectedExitCode，实际 $($process.ExitCode)"
    }
}

function Test-AuroraInstall([string]$scope, [string]$key, [string]$desktop, [bool]$createShortcut) {
    $target = Join-Path $root "Aurora $scope"
    $task = if ($createShortcut) { 'desktopicon' } else { '!desktopicon' }
    $sentinel = Join-Path $target 'Resources\user-file.txt'
    $currentUser = $scope -eq 'CURRENTUSER'
    $menuRoot = if ($currentUser) { $env:APPDATA } else { $env:ProgramData }
    $menu = Join-Path $menuRoot 'Microsoft\Windows\Start Menu\Programs\Aurora\Aurora.lnk'

    $options = "/$scope /DIR=`"$target`" /TASKS=$task"
    if ($currentUser) { $options += ' /LANG=chinese /NOICONS' }
    else { $options += ' /LANG=english' } # 旧命令行也应进入中文向导
    $initial = "$root\dist\installer\Aurora-Setup-0.1.0.exe"
    $update = "$root\dist\installer\Aurora-Setup-0.2.0.exe"

    Invoke-AuroraSetup $initial $options "$scope-cancel" -expectedExitCode 2 -interactive
    $cancelLog = Get-Content -LiteralPath "$root\$scope-cancel.log" -Raw
    if (!$cancelLog.Contains('Aurora smoke options passed') -or
        !$cancelLog.Contains('Aurora smoke cancelled at wpSelectDir') -or
        (Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath $key) -or
        (Test-Path -LiteralPath $menu) -or (Test-Path -LiteralPath $desktop)) {
        throw "$scope 首页选项或取消行为异常，或取消后仍有安装记录、目录或快捷方式。"
    }

    # 去掉预选范围，改从原生选择框选择另一范围。同样的路径和快捷方式应被保留。
    # /NOSTYLE 让 Inno 在深色 runner 上也使用系统 TaskDialog。
    $choose = $options.Replace("/$scope ", '') + ' /NOSTYLE /NOCLOSEAPPLICATIONS'
    $button = if ($currentUser) { 6 } else { 7 }
    Invoke-AuroraSetup $initial $choose "$scope-switch" -expectedExitCode 2 -interactive -scopeButton $button
    $switchLog = Get-Content -LiteralPath "$root\$scope-switch.log" -Raw
    if (!$switchLog.Contains('Aurora smoke alternate scope passed') -or
        !$switchLog.Contains('Aurora smoke cancelled at wpSelectDir') -or
        !$switchLog.Contains('/NOCLOSEAPPLICATIONS') -or !$switchLog.Contains('/NORESTART') -or
        (Test-Path -LiteralPath $target)) {
        throw "$scope 选择另一安装范围后未保留选项，或在取消前写入了目标目录。"
    }

    function Assert-AuroraInstall([string]$version) {
        $entry = Get-ItemProperty -LiteralPath $key
        if ($entry.DisplayVersion -ne $version -or $entry.InstallLocation.TrimEnd('\') -ne $target -or
            !(Test-Path -LiteralPath "$target\Aurora.exe") -or
            (Get-Content -LiteralPath "$target\Resources\version.txt" -Raw) -ne $version) {
            throw "$scope $version 安装目录、版本或文件不符。"
        }
        $selected = $entry.'Inno Setup: Selected Tasks' -split ',' -contains 'desktopicon'
        if ($selected -ne $createShortcut -or (Test-Path -LiteralPath $desktop) -ne $createShortcut) {
            throw "$scope $version 桌面快捷方式设置不符。"
        }
        if ((Test-Path -LiteralPath $menu) -ne (!$currentUser)) {
            throw "$scope $version 开始菜单快捷方式设置不符。"
        }
    }

    Invoke-AuroraSetup $initial $options "$scope-install"
    if ((Get-Content -LiteralPath "$root\$scope-install.log" -Raw).Contains('Aurora postinstall launch')) {
        throw "$scope 静默安装意外启动了应用。"
    }
    Assert-AuroraInstall '0.1.0'
    Set-Content -LiteralPath $sentinel -Value 'keep' -NoNewline

    # 只传旧客户端的更新参数。关键操作期间应在 PrepareToInstall 阶段阻止更新，
    # 释放互斥体后再升级，检查安装器是否自动恢复范围、目录和桌面选项。
    $options = '/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS'
    # 与 CriticalWork.Begin 一致，只保留对象句柄，不获取线程所有权。
    $mutex = [Threading.Mutex]::new($false, 'Local\Aurora.B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34.CriticalWork')
    try {
        Invoke-AuroraSetup $update $options "$scope-busy" -expectedExitCode 7
        Assert-AuroraInstall '0.1.0'
    } finally {
        $mutex.Dispose()
    }
    Invoke-AuroraSetup $update $options "$scope-upgrade" -interactive
    $log = Get-Content -LiteralPath "$root\$scope-upgrade.log" -Raw
    foreach ($phase in 'upgrade confirmation', 'progress', 'finish', 'launch choice') {
        if (!$log.Contains("Aurora $phase passed")) {
            Get-Content -LiteralPath "$root\$scope-upgrade.log" -Tail 30
            throw "$scope 升级向导检查失败：$phase"
        }
    }
    if ($log.Contains('Aurora postinstall launch') -ne (!$currentUser)) {
        throw "$scope 完成页启动行为与用户选择不符。"
    }
    Assert-AuroraInstall '0.2.0'

    Invoke-AuroraSetup $update $options "$scope-silent-reinstall"
    if ((Get-Content -LiteralPath "$root\$scope-silent-reinstall.log" -Raw).Contains('Aurora postinstall launch')) {
        throw "$scope 静默重装意外启动了应用。"
    }
    Assert-AuroraInstall '0.2.0'

    Invoke-AuroraSetup "$target\unins000.exe" '' "$scope-uninstall"
    if ((Test-Path -LiteralPath $key) -or (Test-Path -LiteralPath "$target\Aurora.exe") -or
        (Test-Path -LiteralPath $menu) -or (Test-Path -LiteralPath $desktop) -or
        (Get-Content -LiteralPath $sentinel -Raw) -ne 'keep') {
        throw "$scope 卸载后仍有安装记录、程序或快捷方式，或修改了用户文件。"
    }
}

Test-AuroraInstall 'CURRENTUSER' "HKCU:\$uninstall" $userDesktop $true
Test-AuroraInstall 'ALLUSERS' "HKLM:\$uninstall" $commonDesktop $false

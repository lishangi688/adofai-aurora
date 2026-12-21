# 无参数时只检查自包含程序的必要文件。-Launch 还会在隔离目录验证启动及旧版配置迁移。
param(
    [string]$PublishDirectory = (Join-Path $PSScriptRoot '..\dist\Aurora'),
    [switch]$Launch
)

$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$required = @(
    'Aurora.exe', 'Aurora.dll', 'Aurora.pri', 'Aurora.deps.json', 'Aurora.runtimeconfig.json',
    'coreclr.dll', 'hostfxr.dll', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.WinUI.dll',
    'Microsoft.UI.Xaml.dll', 'Microsoft.UI.Xaml.Controls.pri', 'Microsoft.Windows.Storage.Pickers.Projection.dll',
    'Assets\app.ico', 'Assets\app-128.png', 'Assets\aurora.jpg', 'libwebp.dll', 'libwebpdemux.dll',
    'Resources\UmmLoader\UnityModManager.dll', 'Resources\UmmLoader\kernel.json',
    'Resources\UmmLoader\winhttp_x64.dll', 'Resources\UmmLoader\winhttp_x86.dll', 'LICENSE'
)
foreach ($relative in $required) {
    $path = Join-Path $publish $relative
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "发布目录缺少文件或文件为空：$relative"
    }
}
Write-Host '已检查 WinUI、.NET 运行时、应用资源和内置加载器。'
if (!$Launch) { return }

# 单实例机制会唤起已运行的进程。不能把用户的窗口当成本次测试启动的窗口。
if (Get-Process -Name Aurora -ErrorAction SilentlyContinue) {
    throw '已有 Aurora 在运行，无法进行独立的启动测试。'
}
$root = Join-Path (Split-Path -Parent $PSScriptRoot) "artifacts\winui-$([Guid]::NewGuid().ToString('N'))"
$game = Join-Path $root 'Game'
$settings = Join-Path $root 'Roaming\settings.json'
$crash = Join-Path $root 'Local\logs\crash.log'
New-Item -ItemType Directory -Path "$game\Mods", "$root\Roaming" | Out-Null
Set-Content -LiteralPath "$game\A Dance of Fire and Ice.exe" -Value 'Aurora smoke test'
# 旧版把启动偏好放在独立文件里，且只有一个 GamePath。新程序应保留它和手工版本号。
[IO.File]::WriteAllText("$root\Roaming\launch-mode.txt", 'Direct')
@{
    GamePath = $game
    GameVersionOverride = '3.4.0'
    HasCompletedSetup = $true
    ApiBaseUrl = ''
    CheckUpdatesOnStartup = $false
    CheckGitHubUpdates = $false
} | ConvertTo-Json | Set-Content -LiteralPath $settings -Encoding UTF8

$info = [Diagnostics.ProcessStartInfo]::new((Join-Path $publish 'Aurora.exe'))
$info.WorkingDirectory = $publish
$info.UseShellExecute = $false
$info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$info.EnvironmentVariables['AURORA_DATA_ROOT'] = $root
$process = [Diagnostics.Process]::Start($info)
try {
    $timeout = [DateTime]::UtcNow.AddSeconds(45)
    do {
        if ($process.WaitForExit(200)) { throw "程序在显示主窗口前退出，退出码 $($process.ExitCode)。" }
        $process.Refresh()
        if (Test-Path -LiteralPath $crash) { throw "启动期间发生异常，请检查 $crash。" }
        if ([DateTime]::UtcNow -gt $timeout) { throw '等待 Aurora 主窗口超时。' }
    } while (!$process.MainWindowHandle -or $process.MainWindowTitle -ne 'Aurora')

    # 显示窗口之后仍会触发页面的 Loaded 事件，需等待首轮异步初始化。
    if ($process.WaitForExit(2500) -or !$process.Responding -or (Test-Path -LiteralPath $crash)) {
        throw "启动页未能完成加载，请检查 $root。"
    }
    foreach ($name in 'coreclr.dll', 'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.dll') {
        if ((Join-Path $publish $name) -notin $process.Modules.FileName) {
            throw "进程没有使用发布目录中的 $name。"
        }
    }
    $saved = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
    $active = $saved.GameInstances[0]
    if ($saved.GameInstances.Count -ne 1 -or $active.Id -ne $saved.ActiveInstanceId -or
        $active.Path -ne $game -or $active.GameVersionOverride -ne '3.4.0' -or $active.PreferSteam -ne $false) {
        throw "旧版配置迁移失败，请检查 $settings。"
    }

    $second = [Diagnostics.Process]::Start($info)
    try {
        if (!$second.WaitForExit(15000) -or $second.ExitCode -ne 0 -or $process.HasExited) {
            throw '第二次启动没有正常返回原有实例。'
        }
    }
    finally {
        if (!$second.HasExited) { $second.Kill() }
        $second.Dispose()
    }
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(10000) -or $process.ExitCode -ne 0 -or
        (Test-Path -LiteralPath $crash)) {
        throw "窗口未正常关闭，请检查 $root。"
    }
    Write-Host '启动、应用本地运行时、旧配置迁移、单实例和关闭检查通过。'
}
finally {
    # 只处理测试直接启动的进程，保留本次配置及日志以便排查。
    if (!$process.HasExited) { $process.Kill() }
    $process.Dispose()
}

[CmdletBinding()]
param(
    [string]$Distribution = 'Ubuntu-24.04',
    [string]$PackageDirectory
)

$ErrorActionPreference = 'Stop'
if (!$PackageDirectory) { $PackageDirectory = $PSScriptRoot }
if ($Distribution -notmatch '^[a-zA-Z0-9._-]+$') { throw 'Invalid distribution name.' }
$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter 'Aurora-*-linux-x64.tar.gz' -File)
if ($packages.Count -ne 1) { throw 'Place one release archive next to this script or supply -PackageDirectory.' }
$archive = $packages[0]
$hashes = Get-Content -LiteralPath (Join-Path $PackageDirectory 'SHA256SUMS.txt')
$expected = @($hashes | Where-Object { $_ -match ('^[0-9a-f]{64}\s+\*?' + [regex]::Escape($archive.Name) + '$') })
if ($expected.Count -ne 1 -or (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash -ne $expected[0].Substring(0, 64)) {
    throw 'Release archive did not match SHA256SUMS.txt.'
}

# Ubuntu 可以关闭 Windows 驱动器自动挂载。通过 WSL 文件共享传递压缩包，在 Linux 文件系统中解压以保留执行位。
$temp = (wsl.exe --distribution $Distribution --exec mktemp -d /tmp/aurora-wsl.XXXXXXXX).Trim()
if ($LASTEXITCODE -ne 0 -or $temp -cnotmatch '^/tmp/aurora-wsl\.[a-zA-Z0-9]{8}$') { throw 'Could not create the temporary directory in WSL.' }
$share = "\\wsl.localhost\$Distribution" + $temp.Replace('/', '\')
Copy-Item -LiteralPath $archive.FullName -Destination (Join-Path $share 'package.tar.gz')
# 只清理本次解压目录。配置、日志和游戏数据由 Linux 用户持有，启动脚本不改动它们。
$run = 'test $PWD = $1 || exit 1; trap ''cd / && rm -rf -- $1'' EXIT; tar -xzf package.tar.gz; ./Aurora/Aurora'
wsl.exe --distribution $Distribution --cd $temp --exec sh -ec $run sh $temp
if ($LASTEXITCODE -ne 0) { throw "Aurora exited with status $LASTEXITCODE." }

#!/usr/bin/env bash
set -euo pipefail

# 默认在 Linux 上构建。也可传入用其他系统交叉发布的 linux-x64 目录及版本号。
cd "$(dirname "$0")/.."
out="$PWD/dist/linux"
mkdir -p "$out"
cp installer/Start-AuroraWSL.ps1 "$out/"
stage=$(mktemp -d "$out/.stage-XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT

if [[ $# -eq 0 ]]; then
    project=src/Aurora.Linux/Aurora.Linux.csproj
    version=$(dotnet msbuild "$project" -nologo -getProperty:Version)
    dotnet publish "$project" -c Release -r linux-x64 --self-contained true -o "$stage/Aurora"
elif [[ $# -eq 2 ]]; then
    version=$2
    cp -a -- "$1" "$stage/Aurora"
else
    echo "Usage: bash installer/build-linux.sh [absolute-publish-directory version]" >&2
    exit 2
fi
[[ $version =~ ^[0-9]+(\.[0-9]+){2,3}$ ]] || { echo "Invalid version: $version" >&2; exit 1; }
cd "$stage/Aurora"
for f in Aurora Aurora.dll Aurora.runtimeconfig.json libcoreclr.so libSkiaSharp.so LICENSE \
    Resources/UmmLoader/{UnityModManager.dll,winhttp_x64.dll,aurora-umm.sh,libdoorstop_x64.so,NOTICE-Linux.txt,UnityDoorstop-v4.5.0-source.tar.gz}; do
    [[ -s $f ]] || { echo "Missing file: $f" >&2; exit 1; }
done
# 交叉发布到 Windows 文件系统会丢失执行位。归档时也要避免把本机用户信息带进发布包。
find . -type f -exec chmod 644 {} +
chmod 755 Aurora createdump
find . -type d -exec chmod 755 {} +
package="Aurora-$version-linux-x64.tar.gz"
cd "$out"
tar -C "$stage" --sort=name --owner=0 --group=0 --numeric-owner -czf "$package" Aurora
sha256sum "$package" > SHA256SUMS.txt
sha256sum -c SHA256SUMS.txt

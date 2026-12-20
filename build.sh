#!/usr/bin/env bash
set -euo pipefail

# ZIP 解压可能丢失执行位和 .git 目录。所有路径都以此文件为基准。
unset CDPATH
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
project=src/Aurora.Linux/Aurora.Linux.csproj
output="$PWD/dist/publish-linux"
run=false
system_only=false
for arg in "$@"; do
    case "$arg" in
        --run) run=true ;;
        --system-sdk) system_only=true ;;
        -h|--help)
            echo '用法: bash build.sh [--run] [--system-sdk]'
            echo '编译到 dist/publish-linux/Aurora。缺少 .NET 10 或更新 SDK 时会下载并校验微软 SDK。'
            echo '  --run         编译成功后启动桌面程序'
            echo '  --system-sdk  只使用 PATH 中的 SDK，仍可从 NuGet 还原项目依赖'
            exit 0 ;;
        *) echo "未知参数 $arg，请用 bash build.sh --help 查看用法。" >&2; exit 2 ;;
    esac
done

fail() {
    echo "Aurora: $*" >&2
    exit 1
}

dependency_hint() (
    # 仅提供本发行版的排错提示。普通用户构建不调用包管理器，也不依赖发行版名称。
    if [[ -r /etc/os-release ]]; then
        source /etc/os-release
    fi
    case " ${ID:-} ${ID_LIKE:-} " in
        *' debian '*|*' ubuntu '*) echo '用 apt 检查 ca-certificates、curl、libicu、libssl3 和 libstdc++6，包名随系统版本变化。' ;;
        *' arch '*) echo '用 pacman 检查 ca-certificates、curl、icu、openssl-3、krb5 和 zlib。' ;;
        *' fedora '*|*' rhel '*) echo '用 dnf 检查 ca-certificates、curl、libicu、libstdc++ 和 OpenSSL 3 运行库。' ;;
        *' suse '*|*' opensuse '*) echo '用 zypper 检查 ca-certificates、curl、libicu、libstdc++6 和 libopenssl3。' ;;
        *) echo '请检查 HTTPS 根证书、ICU、OpenSSL 3 和 libstdc++。' ;;
    esac
)

[[ -f $project && -d src/AdofaiModManager ]] || fail '请先下载并解压完整源码，再运行仓库根目录中的 build.sh。'
[[ $(uname -s) == Linux && $(uname -m) == x86_64 ]] || fail '此版本需要 x86-64 Linux，随附的 UnityDoorstop 仅支持 x64。'
# 以实际 C 运行库判断兼容性，衍生发行版无需逐个列入白名单。
if ! libc=$(getconf GNU_LIBC_VERSION 2>/dev/null) || [[ $libc != 'glibc '* ]]; then
    fail '需要 glibc 版 Linux 和 getconf。当前不支持 Alpine 等 musl 系统。'
fi

export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1

# 版本和 SHA-512 来自微软 10.0 发布清单，更新时须同步替换。
# https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json
sdk_version=10.0.405
sdk_hash=04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5

fetch_sdk() (
    # 先在私有临时目录校验、解压，再一次性放入缓存。中途断网不会留下半套 SDK。
    umask 077
    for tool in tar gzip sha512sum; do
        command -v "$tool" >/dev/null || fail "缺少 $tool，请安装后重试。"
    done
    mkdir -p -- "$cache"
    tmp=$(mktemp -d "$cache/.download-XXXXXXXX")
    trap 'rm -rf -- "$tmp"' EXIT
    cd -- "$tmp"
    url="https://builds.dotnet.microsoft.com/dotnet/Sdk/$sdk_version/dotnet-sdk-$sdk_version-linux-x64.tar.gz"
    echo "正在下载微软 .NET SDK $sdk_version，缓存目录为 $sdk"
    if command -v curl >/dev/null; then
        curl --fail --location --proto '=https' --retry 3 --connect-timeout 20 --output sdk.tar.gz "$url"
    elif command -v wget >/dev/null; then
        wget --https-only --tries=3 --timeout=30 -O sdk.tar.gz "$url"
    else
        dependency_hint >&2
        fail '需要 curl 或 wget 才能下载 SDK。也可以自行安装 .NET 10 SDK。'
    fi
    printf '%s  sdk.tar.gz\n' "$sdk_hash" | sha512sum -c - || fail 'SDK 校验失败，已停止解压。'
    mkdir sdk
    tar -xzf sdk.tar.gz -C sdk
    [[ -x sdk/dotnet ]] || fail '无法执行 SDK，请检查缓存目录所在文件系统的执行权限。'
    mv -Tn sdk "$sdk"
)

if command -v dotnet >/dev/null && version=$(dotnet --version) && [[ $version =~ ^([0-9]+)\. ]] && (( BASH_REMATCH[1] >= 10 )); then
    echo "使用已有 .NET SDK $version"
else
    if $system_only; then
        fail '未找到可用的 .NET 10 或更新 SDK。去掉 --system-sdk 可自动获取 SDK。'
    fi
    cache=${XDG_CACHE_HOME:-}
    [[ $cache == /* ]] || cache="${HOME:?请设置 HOME 或 XDG_CACHE_HOME}/.cache"
    cache="$cache/adofai-aurora"
    sdk="$cache/dotnet-$sdk_version-linux-x64"
    if [[ ! -e $sdk ]]; then
        fetch_sdk
    fi
    export DOTNET_ROOT="$sdk"
    export PATH="$sdk:$PATH"
    if [[ ! -x $sdk/dotnet ]] || [[ $("$sdk/dotnet" --version) != "$sdk_version" ]]; then
        dependency_hint >&2
        fail "无法使用 $sdk，请检查执行权限及 docs/linux.md 中的系统依赖。"
    fi
    echo "使用缓存的 .NET SDK $sdk_version"
fi

# 固定可移植 RID，避免使用 Arch 等发行版特有的 RID 还原错误的原生资源。
echo "编译 Aurora Linux x64 ($libc)"
if ! dotnet publish "$project" -c Release -r linux-x64 --self-contained true -o "$output"; then
    dependency_hint >&2
    fail '编译失败，请检查上方的 .NET 诊断，以及到 NuGet 的网络连接。'
fi
for file in Aurora Aurora.dll Aurora.runtimeconfig.json libcoreclr.so libSkiaSharp.so \
    Resources/UmmLoader/{UnityModManager.dll,libdoorstop_x64.so,aurora-umm.sh}; do
    [[ -s $output/$file ]] || fail "缺少发布文件 $file"
done
[[ -x $output/Aurora ]] || fail '输出目录不允许执行程序，请将源码放到可执行的 Linux 文件系统。'
printf '编译完成，请保留整个 dist/publish-linux 目录。\n运行命令: %q\n' "$output/Aurora"
if $run; then
    [[ -n ${DISPLAY:-} ]] || fail '已完成编译。请在启用了 X11 或 XWayland 的桌面会话中运行 Aurora。'
    exec "$output/Aurora"
fi

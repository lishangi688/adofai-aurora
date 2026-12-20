#!/bin/sh
# Aurora 为 Linux 原生版《冰与火之舞》部署的 UMM 启动脚本。
set -eu

# Steam 有时会把运行时和启动器放在游戏命令前面。只在游戏前插入本脚本，
# 不给 Steam 辅助进程预加载 Doorstop。逐项保留原参数，避免重新解释路径里的空格等字符。
game=ADanceOfFireAndIce
if [ "$#" -eq 0 ]; then
    set -- "./$game"
fi
if [ "${1##*/}" != "$game" ]; then
    inserted=0
    for arg do
        if [ "$inserted" -eq 0 ] && [ "${arg##*/}" = "$game" ]; then
            set -- "$@" /bin/sh "$PWD/aurora-umm.sh"
            inserted=1
        fi
        set -- "$@" "$arg"
        shift
    done
    if [ "$inserted" -eq 0 ]; then
        echo "无法在 Steam 启动参数中找到 $game，请检查游戏版本和启动选项。" >&2
        exit 1
    fi
    exec "$@"
fi

# LD_PRELOAD 会按空格拆分绝对路径。让动态链接器在 UMM 目录中按文件名查找，
# 避开默认 Steam 安装目录里的空格，同时保留 Steam 的覆盖层和其他运行时设置。
loader="$PWD/${game}_Data/Managed/UnityModManager"
export DOORSTOP_ENABLED=1
export DOORSTOP_TARGET_ASSEMBLY="$loader/UnityModManager.dll"
export LD_LIBRARY_PATH="$loader${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export LD_PRELOAD="libdoorstop.so${LD_PRELOAD:+:$LD_PRELOAD}"
exec "$@"

#!/usr/bin/env bash
set -euo pipefail

# 在独立的临时 HOME 中启动刚刚打包的版本，不访问开发者的游戏和用户设置。
package=$(realpath "${1:?Usage: test-linux.sh Aurora-version-linux-x64.tar.gz}")
sandbox=$(mktemp -d)
pid=
cleanup() {
    if [[ -n $pid ]] && kill -0 "$pid" 2>/dev/null; then
        kill "$pid"
        wait "$pid" || [[ $? -eq 143 ]]
    fi
    rm -rf -- "$sandbox"
}
trap cleanup EXIT
export HOME="$sandbox/home"
mkdir -p "$HOME"
unset SteamPath XDG_CONFIG_HOME XDG_CACHE_HOME XDG_STATE_HOME XDG_DATA_HOME
tar -xzf "$package" -C "$sandbox"
cd "$sandbox/Aurora"
./Aurora &
pid=$!
# 等待 X11 窗口真正出现，避免只验证了 .NET 进程启动。
for ((i=0; i<100; i++)); do
    kill -0 "$pid"
    if xwininfo -root -tree | grep -F '("Aurora" "Aurora")' >/dev/null; then
        timeout 8 ./Aurora
        kill -0 "$pid"
        echo 'Aurora desktop startup and single-instance activation passed.'
        exit 0
    fi
    sleep 0.2
done
echo 'Aurora window did not appear.' >&2
exit 1

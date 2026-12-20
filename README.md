# Aurora

《冰与火之舞》（A Dance of Fire and Ice）的 Windows 和 Linux 启动器与 Mod 管理器。

Aurora 将多个来源的 Mod 集中到同一个界面，方便浏览、搜索、安装和检查更新，同时提供本地 Mod 管理和 UnityModManager 加载器维护功能。界面以中文为主，默认连接 ADOFAI Tools，也支持 modrift、TUF、modlist 和兼容接口的自定义站点。

> 项目原名 ADOFAI Mod Manager（AMM），从 v0.1.6 起更名为 Aurora，以避免与另一个同名工具混淆。
>
> 本项目是第三方工具，与 7th Beat Games、UnityModManager 官方及各 Mod 资源站没有隶属关系。

## 从 Linux 源码启动

用 Git 克隆仓库或从 GitHub 下载并解压完整的 ZIP。在包含 `build.sh` 的目录打开终端，执行以下命令即可编译并启动。

```bash
bash build.sh --run
```

只编译时运行 `bash build.sh`，以后直接运行 `./dist/publish-linux/Aurora`。复制到另一台机器时请保留整个 `dist/publish-linux` 目录，里面包含 .NET 运行时和 Mod 加载器。

- 适用于采用 glibc 的 x86-64 Linux，如 Ubuntu、Debian、Linux Mint、Arch、Manjaro、Fedora 和 openSUSE。运行图形界面需要 X11 或 XWayland 和中文字体。
- 脚本优先使用现有 .NET 10 或更新 SDK。缺少时会通过 curl 或 wget 从微软下载固定版本、校验 SHA-512 并缓存到 `${XDG_CACHE_HOME:-$HOME/.cache}/adofai-aurora`。首次还原依赖需要能访问 NuGet。
- 无需 sudo。使用 `bash build.sh --system-sdk` 可禁止下载 SDK。常见系统依赖和发行版差异见 [Linux 指南](docs/linux.md#build-from-a-source-download)。

## 功能

### 在线 Mod

- 切换 ADOFAI Tools、modrift、TUF、modlist 和自定义来源
- 浏览、搜索、排序和分类筛选 Mod，具体选项取决于来源支持的功能
- 查看 Mod 介绍和版本，安装指定版本
- 识别已安装和可更新的 Mod
- 显示来源信息及原站页面链接
- 安装前校验下载内容，避免将网页等错误内容当作压缩包
- 标注需要 MelonLoader 的 Mod；目前不支持这类 Mod 的自动安装，也不安装 MelonLoader 加载器

### 已安装 Mod

- 启用、禁用、更新、卸载和打开 Mod 文件夹
- 从本地 ZIP 安装尚未收录到资源站、自己制作或从其他渠道获得的 Mod
- 手动绑定 GitHub 仓库，在软件内检查和获取更新
- 从多个来源检查更新
- 检测重复安装，减少更新后留下旧副本的情况

### UMM 环境

- 检测、安装、修复和卸载 UnityModManager 加载器
- 单独更新或回滚 UMM loader
- 使用内置文件、资源站下载或本地导入的加载器文件
- 通过 Steam 或直接运行游戏程序启动游戏

### 其他功能

- 收藏不同来源的 Mod，并使用对应来源安装
- 启动时检查已安装 Mod 的更新
- 检查 Aurora 自身更新。Windows 支持应用内升级，Linux 支持下载并校验新版压缩包
- 首次启动引导
- 浅色、深色和跟随系统主题
- 启动页可使用本地静态图片或动图作为背景

## 系统要求

- Windows 10 / 11（x64），或 Linux x86-64 图形桌面（已在 Ubuntu 24.04 的 WSLg 环境验证）
- Steam 版《冰与火之舞》

发布包已包含 .NET 运行时，无需另行安装。

## 下载与升级

前往 [Releases](../../releases) 下载：

| 版本 | 说明 |
| --- | --- |
| 安装包 | 可选择安装范围和目录，并创建快捷方式 |
| 绿色版 ZIP | 解压后运行 `Aurora.exe`，不写入注册表 |
| Linux x64 压缩包 | 将 `Aurora-<版本号>-linux-x64.tar.gz` 解压至可执行的 Linux 文件系统，运行 `./Aurora/Aurora` |

配置、日志和缓存保存在用户目录中，不写入程序安装目录，安装到 `Program Files` 也可以正常使用。

从旧版 AMM 升级时，安装版可直接覆盖安装，绿色版可解压覆盖原目录。原有设置、收藏和日志会保留，GitHub 旧地址也会自动重定向到新地址。

## 第一次使用

首次启动时设置游戏目录、UMM 加载器和 Mod 来源。默认启用 ADOFAI Tools，可在“设置 → Mod 来源”中选择其他站点。完成后在“在线 Mod”页面选择来源，即可查找和安装 Mod。

### Linux

在存放发布包的目录中运行以下命令。升级时请先切换到空目录，将新版本解压到独立目录中。程序会沿用当前用户的配置与收藏。

```bash
sha256sum -c SHA256SUMS.txt --ignore-missing
tar -xzf Aurora-0.2.1-linux-x64.tar.gz
./Aurora/Aurora
```

在 Windows 上可将 `Start-AuroraWSL.ps1`、一个 Linux 发布包和 `SHA256SUMS.txt` 放在同一目录，从 PowerShell 执行 `.\Start-AuroraWSL.ps1`。默认使用 WSL2 Ubuntu-24.04 和 WSLg，无需将 Windows 盘挂载到 Ubuntu。此脚本只负责临时解压和启动 Linux 程序。

在「版本管理」中添加原生版或 Steam 使用 Proton 的 Windows 版游戏目录。在「UMM 环境」中安装内核。原生版通过 Aurora 直接启动时会自动加载 UMM。使用 Steam 启动时，在游戏「属性 → 通用 → 启动选项」填入对应内容，卸载 UMM 后移除这段设置。

| 游戏版本 | 游戏目录中的主程序 | 通过 Steam 加载 UMM 的启动选项 |
| --- | --- | --- |
| Linux 原生版 | `ADanceOfFireAndIce` | `sh ./aurora-umm.sh %command%` |
| Windows 版（Proton） | `A Dance of Fire and Ice.exe` | `WINEDLLOVERRIDES="winhttp=n,b" %command%` |

Proton 实例需要由 Linux Steam 管理。WSLg 可用于运行 Aurora 界面，无法代替 Linux Steam 或 Proton。只支持使用 Mono 的游戏版本，含 Windows 原生组件的 Mod 可能无法在 Linux 原生版使用。详见 [Linux 构建、路径与兼容性说明](docs/linux.md)。

## 启动页背景

在「设置 → 外观与游戏 → 启动页背景」点击「选择图片」，导入 PNG、JPEG、BMP、GIF、APNG 或 WebP。保存后可以移动原文件。动图可点「播放预览」，点「恢复默认」可换回静态的极光与双星。背景会居中裁切，建议用 2:1 横图，左侧留给启动按钮。

动态背景推荐 **480p60（854 × 480，60 帧/秒）**，动作更流畅；偏好清晰度可选 **720p30（1280 × 720，30 帧/秒）**。更高规格可能增加资源占用或导致播放变慢，不推荐使用。Aurora 不会因超过推荐规格而拒绝导入或自动转码。如果手上是视频，请先转换为动态 WebP 或 APNG。

离开启动页、最小化窗口、游戏启动或运行时会停止播放。Windows 关闭动画或启用高对比度时只显示静态图。文件缺失或无法解码时仍可启动游戏。详见[格式限制和兼容性说明](docs/launch-backgrounds.md)。

## 管理多份游戏

在“版本管理 → 添加实例”中选择包含对应平台主程序的已有游戏目录。Aurora 不下载或复制游戏。登记多个目录后，可以在启动页切换当前实例。

- 每个实例单独记忆启动方式和手动填写的游戏版本。启动页仅在确认目录为 Steam 安装位置时提供 Steam 启动。Steam 始终运行其游戏库中安装的版本；要运行自定义目录中的游戏，请选择“直接启动”。
- Mod 和 UMM 操作针对当前目录。收藏列表共享，安装状态按当前目录重新识别。游戏本身在目录外保存的存档和设置仍可能共用。
- 游戏目录移动后，用“重新定位”关联新路径。“移除记录”保留目录中的游戏、Mod 和配置文件。

## Mod 来源

默认站点和自定义站点在“设置”中配置，日常浏览时在“在线 Mod”页面切换来源。

| 来源 | 说明 |
| --- | --- |
| [ADOFAI Tools](https://adofaitools.top/) | 默认来源，已内置公共 API key，开箱即用（也可以填自己的 key） |
| [modrift](https://modrift.org) | 无需 API key，提供公开 API |
| [TUF（The Universal Forums）](https://tuforums.com/mods) | 无需 API key，提供 Mod 目录和下载服务 |
| [modlist](https://modlist.org) | 无需 API key，提供公开 API |
| 自定义站点 | 实现兼容接口后，可在“设置 → 自定义站点”中添加 |

Aurora 不绑定单一资源站。来自各站点的内容会注明出处，并提供对应的原站页面链接。

从某个来源安装 Mod 后，更新时会优先使用该来源。“已安装”页面的更新检查也会查询其他来源，查找较新的版本。手动检查会刷新相关数据，启动时的自动检查则使用缓存。

Aurora 内置了一个 Aurora 专用的公共 API key，默认站点开箱即用，所有用户共用，可能触发限流；如果遇到这种情况，可以在“设置”里填写自己的 key（自己的 key 优先）。这个 key 会随开源客户端公开，可在站点后台随时撤销或更换。Mod 下载通过各来源的下载接口完成，并使用本地缓存减少重复请求。

自定义站点的接口要求见[资源站接口规范](docs/RESOURCE-SITE-API.md)。

## 使用说明

- 新版本不一定适合当前游戏环境，更新前请查看 Mod 作者提供的说明。
- Mod 或资源站提供的兼容性信息仅供参考，不代表 Aurora 能自动判断其是否适配当前游戏版本。
- 当前不提供“一键更新全部 Mod”，需要逐个选择更新。
- 在线功能依赖对应资源站。站点暂时不可用时，仍可从本地 ZIP 安装 Mod。

## 诊断与反馈

在「设置 → 诊断与反馈」中查看日志开关或打开日志文件夹。默认开启诊断日志，Windows 日志位于 `%LocalAppData%\AdofaiModManager\logs\debug.log`，Linux 默认使用 `~/.local/state/AdofaiModManager/logs/debug.log`。

选择「导出诊断包」会在桌面（Windows）或指定目录（Linux）生成 ZIP。包内可能包含游戏和 UMM 日志，分享前请检查是否有个人信息。

## 开发

需要 .NET 10 SDK。

开发 Linux 版时使用独立的 Avalonia 解决方案：

```bash
dotnet build Aurora.Linux.slnx -c Release
dotnet test --project tests/Aurora.Linux.Tests -c Release --no-build
dotnet run --project src/Aurora.Linux
bash installer/build-linux.sh
```

Windows 调试运行：

```powershell
dotnet run --project src/AdofaiModManager
```

构建发布包：

```powershell
powershell -ExecutionPolicy Bypass `
  -File installer/build-installer.ps1 `
  -Version <版本号> -Installer
```

默认只生成绿色版 ZIP，发布目录为 `dist\Aurora\`。加上 `-Installer` 参数会同时生成安装包、资源站用的合并包和 `SHA256SUMS.txt`。

发布到 GitHub 时，请把 `SHA256SUMS.txt` 和安装包、绿色版 ZIP 一起上传：Aurora 自动更新时会用它核对下载的文件（包括从资源站下载的合并包）。

## 致谢

- 感谢 [ADOFAI Tools](https://adofaitools.top/) 站长 [small-lizi](https://github.com/small-lizi/) 允许 Aurora 接入，并提供在线 Mod 数据和下载服务。相关代码见 [ADOFAI Tools 仓库](https://github.com/small-lizi/ADOFAI-Tools)。
- 感谢 [modrift](https://modrift.org) 作者 Ilythra 提供公开 API，并允许 Aurora 接入。
- 感谢 [TUF（The Universal Forums）](https://tuforums.com/mods) 维护团队（[GitHub：T21C](https://github.com/T21C)）提供 Mod 目录、推荐与下载服务。Aurora 内展示的 TUF 数据会标注来源并回链到 TUF 站点。
- 感谢 [modlist.org](https://modlist.org) 作者 square3ang 提供公开 API，并允许 Aurora 接入。相关项目见 [modlist-org](https://github.com/modlist-org)。
- 感谢 [UnityModManager](https://github.com/newman55/unity-mod-manager) 及其作者 [newman55](https://github.com/newman55/) 提供加载器基础。

## 贡献者

- [@create-xiaoyu](https://github.com/create-xiaoyu)：安装安全、更新检查与稳定性修复（[PR #2](https://github.com/lishangi688/adofai-aurora/pull/2)）。
- [@xbodwf](https://github.com/xbodwf)：Markdown 渲染器；多加载器可行性调研（[PR #1](https://github.com/lishangi688/adofai-aurora/pull/1)）。
- [@ModsTag](https://github.com/ModsTag)：修复「打开 Mod 文件夹」时分隔符混用导致跳转到「文档」的问题（[PR #4](https://github.com/lishangi688/adofai-aurora/pull/4)），并促成了 0.1.13 的游戏目录路径处理改进。

## 许可证

本项目以 [MIT 许可证](LICENSE) 发布。

随程序分发的第三方组件许可证位于：

```text
src/AdofaiModManager/Resources/UmmLoader/
src/AdofaiModManager/Resources/WebP/
```

## 免责声明

- 使用前建议备份游戏文件、存档和 Mod，使用本软件的风险由用户自行承担。
- 在线功能依赖第三方资源站，其可用性和内容由对应站点负责。
- 安装 Mod 前请遵守 Mod 作者和资源站的许可与使用规定。

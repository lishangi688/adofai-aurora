# Aurora 性能改造 · 启动器化 · 多实例管理 方案

> 状态：开发中。当前进度和执行顺序以[开发清单](aurora-progress.md)为准。下文保留原方案，版本号待定。
> 范围：0.1.14（性能）/ 0.2.0（启动器首页 + 版本管理）
> 原则：功能基本冻结，只做「让现有体验变顺」和「启动器化」两件事；不做大重构，不改名，不动自动更新/ATL 兼容面。

## TL;DR

1. **先性能，后结构**：收益最大的是渲染与数据路径改造，不是把代码改成 MVVM。先加测量，再按 P0 清单逐项修。
2. **启动器化 = 新壳 + 视觉重绘 + 首页调整**：由审美更好的模型直接改 XAML 建 PR；新增「启动」首页作为默认页，大按钮 + 状态行 + 实例选择；Mod 管理页面保留功能、换成新视觉，降为二级。不新增启动器招牌功能。
3. **版本管理 = 多游戏实例**：管理本地已有的多个 ADOFAI 目录（不同版本/不同副本），切换、启动、各自独立的 Mod 状态；不做「从 Steam 下载旧版本」。
4. 实施顺序：**Phase 0 测量 → Phase 1 P0 性能（0.1.14）→ Phase 2 启动首页（0.2.0）→ Phase 3 多实例（0.2.0/0.2.1）**。

---

## 1. 背景

- 功能已基本齐全（多来源在线/安装/更新/卸载、UMM 内核管理、收藏、自动更新），进入冻结期。
- 使用中的两个体感问题：
  - **切页顿一下**（点击侧栏后明显延迟出内容）；
  - **间歇性冻结**（加入多下载源后开始明显）。
- 真实使用数据点：最高频的操作是「启动游戏」，而它现在藏在「UMM 环境」页的按钮里。
- 玩家常同时保留多份 ADOFAI（旧版本副本、不同 Mod 组合），希望有「版本管理」。
- 社区参考：PCL2（`Meloong-Git/PCL`，VB.NET + WPF）同技术栈但明显更顺，值得借鉴其加载/动画模型。

## 2. 目标与非目标

**目标**

- 切页不卡、长会话不冻结；启动快。
- 首页变成「启动」，一眼看到游戏版本、Mod 状态、内核状态，一键启动并记住启动方式。
- 支持多个本地游戏实例：添加、切换、重命名、移除、启动、各自的状态展示。

**非目标（本期不做）**

- 不改名（保留 Aurora；仓库名、产物名 `Aurora-*`、ATL slug `adofai-mod-manager` 一律不动）。
- 不做全量代码组织重构（MVVM、拆 1000 行页面）——只在动到的页面顺手清理。
- 不新增 Mod 功能：不做自动更新 Mod、不做自动禁用/启用、不做 Mod 方案切换。
- 不做游戏版本下载 / Steam depot 切换。
- 不改变现有安全策略：安装前哈希校验、备份、硬链接、不写程序目录等。

## 3. 现状诊断

### 3.1 切页顿一下（确定）

| 证据 | 位置 |
|---|---|
| 每次导航都新建页面实例（`Activator.CreateInstance`，无缓存） | `Services/NavigationViewPageProvider.cs`、`MainWindow.xaml.cs` 构造函数 |
| 导航回调里 `sender.Navigate(pageType, null)`，页面构造 + `Loaded` 同步刷新都发生在 Wpf.Ui 切页动画期间 | `MainWindow.xaml.cs` `RootNavigation_SelectionChanged` |
| 已安装页 `Reload` 日志 2–109ms 波动（13 个 Mod 时） | `Views/Pages/InstalledModsPage.xaml.cs` `[perf] 已安装页 Reload` |
| 现有 `[perf] 导航` 记录永远是 0ms（`Navigate` 是异步的，测不到实际渲染完成） | `MainWindow.xaml.cs` 日志行 |

### 3.2 间歇性冻结（多源后明显，待测量确认）

可疑路径：

1. **在线页聚合**：每个来源的结果都往同一个 `ObservableCollection<ModListItem> _mods` 里追加（`FetchRemoteAsync`、`FillRemainingPagesAsync`），列表非虚拟化，每加一条都重新布局。来源越多、页数越多，UI 线程连续工作时间越长。
2. **UI 线程上的解析与磁盘 IO**：`await` 的 continuation 回到 UI 线程；`ApiCache` 用同步 `File.ReadAllText/WriteAllText`，大 JSON 反序列化可能落在 UI 线程。
3. **启动更新检查**：`UpdateCenter.CheckAllAsync` 6 路并发 + 每个结果触发 `Changed` 事件；`RunStartupUpdateCheckAsync` 里 `ModService.Scan()` 在 UI 线程同步执行。
4. **列表未虚拟化**：已安装页是 `ItemsControl`（无虚拟化）；在线页 `ListBox` 设了 `ScrollViewer.CanContentScroll="False"`，等于关掉虚拟化。
5. **图标加载**：`OnlineModsPage.LoadIconsAsync` 批量加载/解码图标（需确认是否有解码尺寸限制与缓存上限）。

### 3.3 常驻渲染成本（需实测，可能是「整体发黏」的来源）

- 所有窗口 `WindowBackdropType="Mica"`（`ThemeService.cs` 还挂了 `SystemThemeWatcher`）；低端显卡 / 远程桌面 / 高刷屏上可能拖慢整窗渲染。
- 自定义 `SmoothScroll`（`Services/SmoothScroll.cs`）在滚动期间订阅 `CompositionTarget.Rendering`；列表 + 平滑滚动叠加时可能掉帧。
- 诊断日志常开时，`AppPaths.AppendDebugLog` 是 `lock` + `File.AppendAllText` 同步写盘。

### 3.4 现有日志不够用

`[perf] 导航 -> X 0ms` 无效（只测到 `Navigate` 调用，不是渲染完成），也没有 UI 线程卡顿记录。**先补测量再动手**。

## 4. Phase 0：可观测性（先做，约半天）

### 4.1 UI 线程心跳 / 卡顿记录

- 一个 `DispatcherTimer`（50ms 间隔）或 `CompositionTarget.Rendering` 回调，记录相邻两次的间隔；
- 间隔 > 150ms 记一条 `[stall] 180ms @ 阶段=online.fetch`，带当前「阶段标记」；同一时刻只记一条，带上是否在切页/滚动/加载；
- 阶段标记由关键操作设置：`startup`、`nav:OnlineModsPage`、`page.reload`、`online.fetch`、`online.append`、`online.icons`、`update.check`、`detail.render`、`idle`；
- 只在开了诊断日志时记录（默认开），单条 < 1KB，轮转已有，不额外占空间。

### 4.2 启动 / 切页时间线

- 启动：进程启动 → `App` 初始化完成 → `MainWindow` 构造完成 → 窗口可见 → 当前页首帧就绪 → 启动检查开始/结束；
- 切页：侧栏点击 → 页面实例创建 → `Loaded` 完成 → 首帧（用 `Dispatcher.BeginInvoke(Render)`/`ContentRendered` 近似）→ 数据填充完成；
- 写到 `debug.log`，格式沿用 `[perf]`。

### 4.3 验收方式

在当前开发机、4 个来源全开、13 个 Mod 的状态下采集一轮基线：冷启动、逐页切换 5 次、在线页翻 3 页、启动时更新检查。记录到本文档附录（实现时补）。

## 5. Phase 1：P0 性能修复（0.1.14）

按「收益 / 风险」排序，每一项独立可回滚：

### P1.1 页面生命周期与缓存

- `NavigationViewPageProvider` 改为缓存页面实例（按 `Type` 懒创建，进程内常驻）；`NavigationView.Navigate` 复用同一个实例。
- 页面不再依赖 `Loaded` 做同步扫描；改为明确的生命周期：
  - `OnFirstLoad`（首次创建，后台加载数据）
  - `OnActivated`（每次切到该页，轻量刷新，必要时后台重载）
  - 数据变更事件驱动刷新：`UpdateCenter.Changed`、实例切换、安装/卸载完成。
- 切页时只做：切换可见性 + 轻量状态更新；任何 IO / 扫描 / 建控件都放到下一帧之后或后台。

### P1.2 数据加载后台化与批量化

- 在线页：
  - 解析与缓存读写移出 UI 线程（`Task.Run` / 内部 `ConfigureAwait(false)`，`ApiCache` 加异步版本或包进后台任务）；
  - 一个来源拉取完成后的列表更新改为**整批替换**（`ObservableCollection` 换成一次性赋值 `ItemsSource`，或 `DeferRefresh` 批量），减少逐条插入触发的布局；
  - 来源切换 / 搜索变化用 `CancellationToken` 取消旧请求，过期结果直接丢弃（详情已有 `requestId` 机制，列表也照做）；
  - 首屏先显示第一页，剩余页在后台补（保持现状思路，但补页结果合并成一次更新）。
- 启动检查：`ModService.Scan()` 等移到后台线程；`UpdateCenter.CheckAllAsync` 的 `Changed` 事件做 UI 合并（同一帧只刷一次）；启动检查延后到首页首帧之后（`DispatcherPriority.ApplicationIdle`）。

### P1.3 列表虚拟化与图像

- 在线页：去掉 `ScrollViewer.CanContentScroll="False"`（恢复虚拟化），或改用 `VirtualizingStackPanel` + `VirtualizationMode=Recycling`；确认自定义 `ItemContainerStyle` 不破坏虚拟化。
- 已安装页：`ItemsControl` 换成 `ListBox`/`ListView` + `VirtualizingStackPanel`（`CanContentScroll=True`），保留现有卡片样式；13 个 Mod 看不出差别，Mod 多时才体现。
- 图标：`BitmapImage` 加 `DecodePixelWidth`（按显示尺寸解码，约 40–64px）；内存缓存加数量上限；滚动回收时取消未开始的加载。

### P1.4 启动路径

- `App` 启动只做最小初始化，窗口尽快显示；
- `MainWindow_Loaded` 里：`Navigate` 之后不再同步扫盘；更新检查延后到首帧后，并且可取消；
- 首页（Phase 2 之前是当前默认页）数据先出壳再填充。

### P1.5 视觉与动画（参考 PCL2 的加载模型）

PCL2 同技术栈但流畅，关键在模型而非动画库：

| PCL2 做法 | Aurora 对应改法 |
|---|---|
| `MyPageRight.PageLoaderInit`：加载器在工作线程，页面先显示加载态；加载完成后才在 UI 线程建内容，并故意延后 20ms 再切状态（注释：「大量初始化控件会导致掉帧」） | 切页先显示页面壳（标题/骨架/加载态），数据就绪后再填内容；不要在切页动画进行中构造大量控件 |
| `ModAnimation`：`AaX/AaY/AaOpacity` 统一驱动，注释强调 `TranslateTransform`「不会造成布局更新」 | 切页/悬停动画只碰 `RenderTransform` 和 `Opacity`，不要动画 `Width/Height/Margin` |
| 页面生命周期与动画错开（退出动画期间不做 UI 操作） | `NavigationView_SelectionChanged` 先切页再异步加载；必要时把 Wpf.Ui 的 `Transition` 关掉或缩短 |

另加两个「降级开关」：

- **窗口透明效果（Mica）**：设置里加开关（默认开）；关闭时用纯色背景，救低端机 / 远程桌面。
- **平滑滚动**：保留，但若数据表明它带来掉帧，则只对短列表启用或默认关。

### P1.6 验收指标（目标值，以 Phase 0 基线校准）

| 指标 | 目标 |
|---|---|
| 冷启动到窗口可见 | < 0.8s（SSD） |
| 切页点击到内容首帧（已缓存页） | < 100ms |
| 首次进入某页到数据出现 | 壳 < 100ms，数据 < 1s（本地缓存命中时 < 300ms） |
| 10 分钟日常操作（4 来源）中 > 200ms 的 UI 卡顿 | 0 次（或仅出现在网络超时等非 UI 阶段） |
| 空闲 CPU | < 1%（关诊断日志时） |

## 6. Phase 2：启动器首页 + 新壳 / 视觉重绘（0.2.0）

> 本阶段与「UI 重绘」合并进行：新壳、设计系统、组件、启动首页、版本页一起上，现有页面逐个换皮。
> 视觉实现的详细交接要求见 `docs/plans/ui-redesign-brief.md`。下文只定结构与行为。

### 6.1 导航结构

```
启动        ← 新，默认首页
在线 Mod
已安装
收藏
版本        ← 新（Phase 3，多实例）
UMM 环境
设置
```

### 6.2 启动首页内容

```
┌──────────────────────────────────────────────────────┐
│  当前实例  [Steam 3.4.0 ▾]           游戏版本 3.4.0   │
│                                                      │
│      ▶  启动游戏            ○ Steam 启动  ● 直接启动  │
│                                                      │
│  已安装 13 个 Mod · 2 个可更新 · UMM 内核 0.33.3 ✓    │
│  [ 打开游戏目录 ]  [ 检查更新 ]  [ UMM 环境 ]          │
└──────────────────────────────────────────────────────┘
```

细节：

- **启动方式**：两种沿用现有 `LoaderService.LaunchGame`（`steam://rungameid/{AppId}`）和 `LaunchGameDirectly`（直接运行游戏 exe）。记住上次选择（全局默认 + 实例级覆盖，见 §7.4）。
- **Steam 启动只对 Steam 安装的那份有效**：`steam://rungameid` 永远启动 Steam 里的安装路径。非 Steam 实例（副本/旧版本）只提供「直接启动」，选择 Steam 启动时提示并回退直接启动。
- **状态行**：已装 Mod 数（`ModService.Scan`，后台）、可更新数（`UpdateCenter` 的结果，不阻塞显示）、内核状态（已部署版本 vs 站点推荐版本，已有逻辑）。加载器未安装 / 不完整时显示警告并给「去安装」按钮。
- 游戏运行中（`SteamGameLocator.IsGameRunning`）：按钮变成「游戏运行中」并禁用（启动后轮询恢复）。
- 「检查更新」按钮触发现有全量检查（后台跑，进度在按钮旁显示），不阻塞启动。
- 启动按钮**不等**更新检查完成：点了就启动。

### 6.3 文案与身份

- 保留 Aurora 名称；副标题 / README 首段改为「Aurora —— ADOFAI 启动器，兼 Mod 管理」。
- 仓库名、产物名、ATL slug、更新检查 URL 一律不改。

## 7. Phase 3：多实例（版本管理）

### 7.1 目标

管理本地已有的多个 ADOFAI 安装（不同版本副本、不同 Mod 组合的副本）。**不下载、不复制游戏文件**。

### 7.2 数据模型（`AppSettings`）

```jsonc
"ActiveInstanceId": "…",
"GameInstances": [
  {
    "Id": "8f3c…",            // 稳定 GUID
    "Name": "Steam 3.4.0",     // 可改名
    "Path": "D:\\SteamLibrary\\steamapps\\common\\A Dance of Fire and Ice",
    "IsSteamInstall": true,    // 添加时按 Steam 安装路径判定，可重新检测
    "LaunchMode": "Direct",    // "Steam" | "Direct"，每实例记住
    "GameVersionOverride": ""  // 可选，替代全局同名字段
  }
]
```

- **`GamePath` 继续保留**，始终等于当前活动实例的路径。这样 `ModService(gamePath)`、`LoaderService(gamePath)` 等现有代码零改动。
- 迁移：旧设置里 `GamePath` 存在但 `GameInstances` 为空 → 自动生成一个实例（Name 用目录名或「默认」）并设为活动。
- `GameVersionOverride` 从全局迁移到实例级（旧的全局值作为首个实例的覆盖）。

### 7.3 状态检测（计算得出，不落盘）

每个实例实时计算：路径是否存在、游戏 exe 是否存在、游戏版本（`GameVersionReader.TryRead`）、Mod 数（后台扫描）、加载器状态（`LoaderService.Detect` + 已部署内核版本）。损坏/被移动的实例标记「路径无效」，允许重新定位。

### 7.4 交互

- **版本页**（新页面）：实例卡片列表（名称、路径、游戏版本、Mod 数、内核状态、「当前」标记）；
  - 操作：启动（直接/Steam 视实例而定）、设为当前、重命名、重新定位、从列表移除（只删记录，不删文件）。
  - 添加：选目录 → 校验含游戏 exe → 按规范化路径去重（`SteamGameLocator.NormalizePath`）→ 自动命名（优先「目录名」或「游戏版本」）。
- **首页**：实例下拉切换，切换后首页状态、版本页等跟着刷新。
- **切换当前实例**：写 `ActiveInstanceId` + `GamePath`，发 `InstanceChanged` 事件；各页面在下次激活时后台刷新（不要在切换瞬间同步重扫）。
- **移除活动实例**：切到列表里另一个；没有别的实例则清空 `GamePath`（回到未设置状态）。
- **启动**：按实例路径直接启动；Steam 模式仅当实例路径 = Steam 安装路径时可用。
- **去重与边界**：路径大小写、末尾分隔符、符号链接；同一路径不能重复添加；移除最后一个实例前提示。

### 7.5 对现有代码的影响

- 大多数服务都按 `gamePath` 参数创建（`new ModService(path)`、`new LoaderService(path)`），影响面主要在设置页、首页和刷新逻辑；
- 需要检查的全局状态：`UpdateCenter`（已装 Mod 的更新结果应随实例切换清空/重算）、`InstallMap`（Mod Id → 来源映射是全局的，可接受）、首次向导（默认只建一个实例）。

## 8. 实施顺序与版本

| 阶段 | 内容 | 版本 | 验收 |
|---|---|---|---|
| 0 | 卡顿/启动/切页测量（`[stall]`/`[perf]` 日志） | 无发版（或并入 0.1.14） | 基线数据落档 |
| 1 | P0 性能修复（P1.1–P1.5） | 0.1.14 | 指标达成；功能不变 |
| 2 | 启动首页 + 导航调整 + 副标题文案 | 0.2.0 | 首页秒开；启动按钮可用；旧页面功能不回退 |
| 3 | 多实例（版本页 + 首页实例下拉 + 设置迁移） | 0.2.0 / 0.2.1 | 老设置无缝迁移；切换实例正常 |

每个阶段走正常流程：分支 → PR → CI（构建 + 56 项单测 + LoaderSmokeTest）→ 构建产物核对 → 发版前由维护者优化更新日志。

## 9. 风险与回滚

- **页面缓存后数据变旧**：靠明确的刷新触发（事件 + 激活时刷新），并且每个页保留手动刷新按钮；任何缓存异常可退回「每次新建」。
- **后台化引入线程问题**：只改数据获取/解析，不碰安装、部署、写文件等路径；保持现有的 `CriticalWork` 与锁。
- **多实例设置迁移**：用旧 `settings.json` 做迁移测试；解析失败回退到单一 `GamePath` 逻辑。
- **Mica 默认值**：如果关闭后流畅度差异明显，考虑默认关闭或在低端机自动关闭。
- 每个阶段单独发版，出问题可单独回退版本。

## 10. 待确认

1. **多实例是否仅限本地已有安装**（不做版本下载）——本文按「是」设计。
2. **Mica 透明效果**：保留默认开 + 开关，还是直接默认关？（等 Phase 1 测量结果再定）
3. **启动方式记忆**：按我上面写的「实例级记住 + 全局默认」是否可以？
4. **版本号**：0.1.14 只做性能；0.2.0 做启动器首页 + 多实例，是否 OK？
5. 首页除了启动/状态/快捷入口，是否需要放「最近更新」之类内容？（我倾向 v1 不放，保持轻量）

## 附录：PCL2 参考点

- 仓库：`https://github.com/Meloong-Git/PCL`（VB.NET + WPF，.NET Framework）
- `Plain Craft Launcher 2/Modules/Base/ModAnimation.vb`：自研动画模块（约 1000 行），`AaX/AaY/AaOpacity` 等；统一 tick 驱动；`AaTranslateX/Y` 使用 `TranslateTransform`，注释说明「不会造成布局更新」。
- `Plain Craft Launcher 2/Controls/MyPageRight.vb`：`PageLoaderInit` 把 `LoaderTask` 放工作线程；`FinishedInvoke` 在 UI 线程执行；注释「由于大量初始化控件会导致掉帧，延迟触发 State 改变事件」；`PageOnEnter/PageOnExit` 驱动进入/退出动画。
- 只借鉴设计思路，不复制其代码。

# Aurora UI 重绘交接书

> 给负责视觉/实现的重绘模型。先读这份，再动手。
> 配套文档：`docs/plans/aurora-0.2-launcher-plan.md`（整体方案：性能 / 启动器 / 多实例）
> 状态：待评审（2026-12-19）

## 0. 你的角色

- 你负责 **View 层**：`src/AdofaiModManager/Views/`、`Controls/`、`Resources/`、`App.xaml`、`MainWindow.xaml`、`ThemeService.cs` 等，以及为支撑新界面而做的**纯 UI 逻辑**（页面缓存、虚拟化、视图状态）。
- 你**不负责**业务逻辑：`Services/` 里安装、下载、更新、内核部署、哈希校验、设置读写等一律不改（除 `ThemeService.cs` / `SmoothScroll.cs` 这类纯视觉设施）。
- 你**不负责**发版：不改版本号、不写更新日志、不打 tag。

## 1. 产品定位与信息架构

Aurora = **ADOFAI 启动器，兼 Mod 管理**。名字不变（ATL slug、仓库名、产物名都绑定在 Aurora 上）。

导航结构（顺序固定）：

```
启动        ← 新增，默认首页
在线 Mod
已安装
收藏
版本        ← 新增（多实例管理）
UMM 环境
设置
```

- 默认页从「已安装」改为「启动」；`LastPage` 旧的页面名（`OnlineModsPage` 等）必须还能识别，否则回退到「启动」。
- 副标题 / README 首段可以改成「ADOFAI 启动器，兼 Mod 管理」，但不要改产品名。

## 2. 技术栈与代码地图

- WPF + .NET 10（`net10.0-windows`），Wpf.Ui 4.3.0（`FluentWindow` / `TitleBar` / `NavigationView` / 按钮 / InfoBar / SymbolIcon 等）。**可以保留 Wpf.Ui 的基础控件，也可以自建壳**；但必须满足第 6 节的性能约束。
- 目录（`src/AdofaiModManager/`）：
  - `MainWindow.xaml(.cs)`：壳 + `NavigationView` + 顶部两条提示条（应用更新 / 内核更新）+ `RootNavigation_SelectionChanged` 切页入口 + 启动流程（`MainWindow_Loaded`）。
  - `Views/Pages/`：`OnlineModsPage`、`InstalledModsPage`、`FavoritesPage`、`LoaderPage`、`SettingsPage`。
  - `Views/Dialogs/`：`FirstRunWizard`、`KernelSourceDialog`、`ModFileChoiceDialog`、`TextInputDialog`。
  - `Controls/MarkdownViewer.xaml(.cs)`：Markdig → FlowDocument 的简介/更新说明渲染。
  - `Services/NavigationViewPageProvider.cs`：当前每次导航 `Activator.CreateInstance` 新建页面（要改缓存，见第 6 节）。
  - `Services/ThemeService.cs`：深/浅色切换、`AmmCard*` 画笔、`SystemThemeWatcher`（Mica 跟随系统）。
  - `Services/SmoothScroll.cs`：自定义平滑滚动（`CompositionTarget.Rendering`）。
  - `App.xaml(.cs)`：资源字典（Wpf.Ui Dark 主题 + 控件字典）、启动流程（`AppServices.Initialize` → 首次向导 → `MainWindow.Show()`）。
  - `Models/`：视图用的模型（`ModListItem`、`ModVersionFile` 等）；**不要改字段语义**。
- 构建 / 测试命令：

```powershell
dotnet build AdofaiModManager.slnx -c Release
dotnet test tests/Aurora.Tests -c Release
dotnet run --project tools/LoaderSmokeTest -c Release
```

- 调试预览：`set AURORA_PREVIEW_FILE_CHOICE=1` 启动 Debug 版，直接弹出 `ModFileChoiceDialog`（不需要联网更新 Mod）。
- 数据目录：设置 `%AppData%\AdofaiModManager\settings.json`，日志 `%LocalAppData%\AdofaiModManager\logs\`，缓存 `%LocalAppData%\AdofaiModManager\cache\`。**测试时不要破坏本机设置/游戏目录**。

## 3. 现有页面功能清单（逐项保留，不许为了好看删掉）

### 3.1 壳（MainWindow）

- 标题栏：应用图标、标题 Aurora、最小化/最大化/关闭（`ExtendIntoTitleBar`）。
- 顶部提示条（可关闭 / 条件显示）：
  - **应用更新**：`Aurora 有新版本 vX（来源：…）· 当前 vY` + 按钮「立即更新」「打开发布页」「忽略此版本」；
  - **内核更新**：`UMM 内核有新版本 vX（当前 vY）· 来源：ADOFAITools · 更新后重启游戏生效` + 「去更新」「忽略此版本」。
  - 行为不变：仅当站点推荐版本 > 已部署版本时显示（逻辑已实现，不要改）。
- 首次启动（设置 `HasCompletedSetup == false`）：`FirstRunWizard` 模态向导；顺序固定为 **① 游戏目录 → ② UMM 加载器 → ③ 来源（默认只启用 ADOFAITools 等默认项）**。

### 3.2 启动页（新增，规格见 §4.1）

### 3.3 在线 Mod（OnlineModsPage）

- 顶栏：标题、来源 `ComboBox`（启用来源：ADOFAITools / modrift / TUF / modlist / 自定义；**modrift 必须是第 2 项**，顺序不能变）、搜索框（回车/按钮搜索）、排序 `ComboBox`（最近更新 / 下载量 / 收藏量）、类型 `ComboBox`、来源署名/回链文字、刷新按钮。
- 左列：Mod 卡片列表（图标、名称、作者、简介、本地状态「已安装 / 可更新」、标签）；选中高亮；**滚动/加载更多**（`加载更多` 按钮 + 页码文字；原实现会后台补页）。
- 右列详情（选中后出现）：
  - 图标、名称、作者、简介、站点链接「在 ADOFAITools 上打开」、版本 `ComboBox`、**文件 `ComboBox`（同版本多文件时出现，显示名称 + 大小）**、安装按钮（状态随已安装/可更新变化）、收藏按钮、进度条 + 状态文字；
  - 「简介」区：Markdown 渲染（`MarkdownViewer`，空时显示「暂无介绍」）；
  - 「版本与文件」列表（每个版本的版本号、更新说明、文件列表）。
- 状态条 `InfoBar`（错误/成功）、加载环、重试按钮、空态提示。
- 行为：切换来源时取消旧请求；搜索/类型/排序变化重新拉取；分页加载不重复。

### 3.4 已安装（InstalledModsPage）

- 顶栏：标题、摘要（`N 个 mod（M 个已启用 · K 个可更新）· 游戏版本 X`）、按钮「检查全部更新」「刷新」「安装本地 zip」。
- 卡片列表（当前是 `ItemsControl`，要改成虚拟化列表但视觉不变）：图标、名称、Id · 版本、作者 · UMM 版本、启用 `CheckBox`、打开文件夹、卸载、更新源文字（`更新源：GitHub …` / `可更新 → x.y.z（来源）` / `已是最新（…）`）、「检查更新」、「更新」（有更新时）、「绑定 GitHub」。
- 更新流程：同版本多文件时弹 `ModFileChoiceDialog`（记住变体）；安装过程在后台；状态条反馈。
- 空态（没有任何 Mod）、错误态、本地 zip 安装。

### 3.5 收藏（FavoritesPage）

- 顶栏：标题、摘要、刷新按钮。
- 收藏卡片：图标、名称、版本/作者/摘要、按钮「安装」「打开页面」「移除」；空态提示；状态条。

### 3.6 UMM 环境（LoaderPage）

- 标题 + 副标题。
- 内核更新提示条（`已部署/推荐版本`；「立即更新内核」按钮）。
- 状态卡：状态标题（已安装 / 不完整 / 未安装 / 找不到游戏）、详情文本（游戏目录、架构、Mods 目录、注入方式、内置内核、已部署内核、本地内核包、内核说明）。
- 操作按钮：安装 / 修复加载器、检查内核更新、回滚内核、卸载加载器、打开游戏目录、Steam 启动、直接启动。
- 状态条 `InfoBar`；说明文字（Doorstop 注入、卸载不影响 Mods）。
- 行为：安装 / 修复弹 `KernelSourceDialog`（从 ADOFAITools 获取 / 使用内置内核 / 导入本地 zip）；卸载前确认；回滚前确认；游戏运行中部署会报错提示。

### 3.7 设置（SettingsPage）

- 外观：跟随系统 / 浅色 / 深色（`RadioButton`）+ 说明文字。
- 游戏目录：路径 `TextBox`、自动检测、浏览、状态文字（找到主程序 / Mods 目录）。
- 游戏版本：手动填写（留空自动检测）+ 检测结果。
- 来源：站点信息（名称、链接）、启用的来源勾选（ADOFAITools / modrift / TUF / modlist / 自定义站点 / **GitHub（仅检查更新）**；至少保留一个；GitHub 不作为在线来源）、说明文字。
- 站点设置：站点 URL、API key（PasswordBox，留空用内置 key）、显示名称、测试连接、打开站点、状态文字、说明段落。
- 自定义站点：名称 / 地址 / key 等（留空不启用）。
- 其余开关与入口（更新检查、诊断日志、数据目录/缓存、关于等，以 `SettingsPage.xaml` 为准逐项保留）。

### 3.8 对话框

- `FirstRunWizard`：三步（游戏目录 → UMM 加载器 → 来源）。
- `KernelSourceDialog`：三个来源选项 + 取消。
- `ModFileChoiceDialog`：同版本多文件选择（卡片、选中描边+勾选、记住选择）；`AURORA_PREVIEW_FILE_CHOICE=1` 可预览。
- `TextInputDialog`：单行输入（重命名/手动输入）。
- 其余确认框当前是 `MessageBox.Show`（更新内核、回滚、卸载等）；可以替换为统一的新样式确认框，但按钮语义（是/否、默认选否）必须保留。

## 4. 新增页面规格

### 4.1 启动页（默认首页）

必须包含：

- **当前实例**选择（多实例实现前先显示当前游戏目录名 / 游戏版本；实现后是 `ComboBox`）。
- **启动按钮**（视觉主体）：点击启动游戏，**不等待任何更新检查**；
  - 启动方式切换：`Steam 启动` / `直接启动`（两选一的分段控件或小下拉），记住选择；
  - `Steam 启动` 只对 Steam 安装的实例有效（`steam://rungameid` 永远启动 Steam 那份）；非 Steam 实例自动用直接启动并说明；
  - 游戏运行中（`SteamGameLocator.IsGameRunning`）→ 按钮显示「游戏运行中」并禁用（轮询恢复）。
- **状态行**（一行或几枚 chip）：已装 Mod 数、可更新数、UMM 内核状态（已部署版本 / 正常与否）。
  - 加载器未安装 / 不完整：显示醒目警告 + 「去安装」入口；
  - 游戏目录未设置 / 路径无效：显示引导 + 「去设置」。
- **快捷入口**：打开游戏目录、检查更新（后台跑、状态在按钮旁显示）、UMM 环境。
- 状态：加载中 / 无游戏目录 / 加载器缺失 / 游戏运行中 / 正常。

### 4.2 版本页（多实例）

> 数据模型与行为以 `aurora-0.2-launcher-plan.md` 第 7 节为准。实现顺序上，视觉可以先出静态状态，数据接线后补。

- 实例卡片：名称、路径、游戏版本、Mod 数、内核状态、「当前」标记。
- 操作：启动、设为当前、重命名、重新定位（路径失效时）、从列表移除（只删记录）、添加实例（选目录）。
- 空态 / 无效路径态 / 仅一个实例态。
- 首页的实例选择与这里联动。

## 5. 状态清单（每页都要画到）

- 首次加载（骨架/占位/加载动画）
- 空（没有 Mod / 没有收藏 / 没有实例 / 没搜索结果）
- 错误（网络失败、API 错误）与重试
- 离线 / 站点不可用（不弹更新提示）
- 长列表滚动（虚拟化，大量条目）
- 提供反馈的忙碌态（按钮禁用/进度/状态条）
- 弹窗/对话框（可关闭、键盘 Esc / 回车）

## 6. 硬性性能约束（不满足视为不合格）

这些是 Aurora 这次重绘的核心目标之一（切页卡、间歇冻结）。实现时逐条核对：

1. **页面实例缓存**：导航不得每次新建页面实例；切换页只做可见性/轻量状态更新；重活（扫盘、网络、解析、建大量控件）不在导航同步路径上。
2. **先出壳再建内容**：切页时先显示页面标题/骨架/加载态，数据就绪后再填充内容；不要在切页动画进行中构造整页控件（参考 PCL2 的 `PageLoaderInit` 模式，见方案文档附录）。
3. **列表必须虚拟化**：禁止 `ItemsControl` 套 `ScrollViewer` 承载长列表；不要设置 `ScrollViewer.CanContentScroll="False"`；用 `ListBox`/`ListView` + `VirtualizingStackPanel`（建议 `VirtualizationMode=Recycling`）。已安装页、收藏页现在是 `ItemsControl`，要换成虚拟化列表。
4. **动画只碰 `RenderTransform` / `Opacity`**：不要动画 `Width/Height/Margin/Padding`；不要每帧触发重新布局；动画数据量小、可中断。不要为了效果引入持续运行的 `CompositionTarget.Rendering` 循环。
5. **数据获取与解析在后台**：UI 线程不出现同步文件 IO、大 JSON 反序列化、全量集合逐条插入（集合更新要批量/整批替换）。当前 `ApiCache` 是同步读写，若重绘把它包进 UI 线程路径就算不合格。
6. **启动路径**：窗口尽快可见（SSD 下目标 < 0.8s）；启动检查延后到首帧后；不得在 `MainWindow_Loaded` 里同步扫 Mod。
7. **图像**：图标加载用 `DecodePixelWidth` 按显示尺寸解码（约 40–64px）；有数量上限的内存缓存；滚动/回收时取消未开始的加载。
8. **背景/透明**：不要依赖 Mica 才能好看；必须有不透明的纯色降级方案，并留出「窗口透明效果」开关的位置（默认值待定）。
9. **依赖**：不引入新的 UI 框架、WebView2、图表库或在线字体；需要新依赖先提出来。图标用内嵌矢量 / Wpf.Ui `SymbolIcon`。
10. **不要破坏已实现的逻辑**：不重写 `MainWindow` 里更新提示/内核提示的显示条件；不改 `NavigationViewPageProvider` 的接口语义以外的服务行为；不删 `LastPage`、`Theme`、`HasCompletedSetup` 等设置项。

## 7. 不能碰的清单

- `Services/` 业务服务：`ModService`、`SiteInstaller`、`UpdateCenter`、`KernelService`、`LoaderService`、`AppUpdateService`、`AppSelfUpdater`、`AdofaiToolsClient`、各来源等。
- `Models/` 的字段与序列化名（`AppSettings` 的 key 名不能改，旧配置要能读）。
- `AdofaiModManager.csproj` 的 `AssemblyName`/`Version`/资源路径；仓库名、产物名 `Aurora-*`、ATL slug `adofai-mod-manager`、更新检查 URL。
- 既有的安全/产品约束：
  - 不写文件到安装目录（Aurora 自身目录除外）；数据目录仍是 `%AppData%\AdofaiModManager` / `%LocalAppData%\AdofaiModManager`。
  - 不做「全部更新」；不自动禁用/拦截 Mod；应用自身更新不静默安装（下载后打开安装程序）。
  - 来源开关：至少保留一个可用；GitHub 只在开关列表里且仅用于更新检查。
  - 首次向导顺序：游戏目录 → UMM 加载器 → 来源。
  - 中文 UI，不做多语言切换（i18n 分支不要动）。
  - 来源列表第 2 项必须是 modrift（ADOFAITools → modrift → TUF → modlist）。
- `docs/releases/`、`installer/`、版本号。

## 8. 视觉自由度（可以自己发挥）

- 整体风格、色板、字体层级、圆角、阴影、间距、图标风格、动效节奏；
- 深色 / 浅色两套必须都好看，跟随系统要无缝切换；
- 建议把「Aurora」的意象用起来（极光/冷色/流动感），但不要牺牲信息可读性；
- 字体优先系统中文字体（Microsoft YaHei UI / Segoe UI），不打包字体文件；
- 设计系统建议落到资源字典（`Resources/Themes/*.xaml` + tokens），`ThemeService.ApplyCustomBrushes` 改成切换整套资源。

## 9. PR 流程与验收

1. 从 `main` 切分支：`ui/0.2-redesign`（或按功能拆：`ui/shell`、`ui/launch-page`…）。
2. 提交拆小：一个 PR 只做「壳 + 设计系统 + 启动页」作为样板也行，后续页面再分 PR；每个 PR 描述里写清楚保留/删改了哪些交互。
3. 必须通过：`dotnet build AdofaiModManager.slnx -c Release`（0 警告 0 错误）、`dotnet test tests/Aurora.Tests -c Release`（现有 56 项全过）、`dotnet run --project tools/LoaderSmokeTest -c Release`。
4. 截图：每个页面在**深色 + 浅色**下各一张（1280×800 或 1920×1080）；启动页 / 版本页另附空态、错误态、游戏运行中态。
5. 性能自检（Phase 0 的 `[stall]`/`[perf]` 日志落地后）：4 个来源全开，切页 5 次 + 在线页翻 3 页 + 启动检查，不允许出现 > 200ms 的 UI 卡顿；否则先修再提。
6. 发版相关（版本号、日志、构建产物）不归你；由维护者另行处理。

## 10. 分期建议

- **第一批（样板）**：设计系统（tokens + 组件样式）+ 新壳（标题栏 / 导航 / 页面容器 + 缓存）+ 启动页 + 一条已安装卡片示例；证明视觉和性能都成立。
- **第二批**：在线 Mod、已安装、收藏逐页换皮（带虚拟化）。
- **第三批**：UMM 环境、设置、全部对话框；版本页（等数据模型接线）。

## 11. 需要维护者/你拍板的开放问题

1. 壳是继续基于 Wpf.Ui 的 `FluentWindow`/`NavigationView` 改样式，还是自建轻量壳（更接近 PCL2 的 `MyPageLeft`/`MyPageRight`）？——我推荐自建壳，性能可控；但如果你更想快，保留 Wpf.Ui 也行（必须满足 §6）。
2. 主色 / 明暗默认（跟随系统是必须的）与启动页要不要放额外信息块（我倾向不放）。
3. Mica 透明效果默认开还是默认关（等 Phase 1 测量结果定）。
4. 是否允许 `MessageBox` 全部替换成自定义对话框（我推荐替换，但语义保持不变）。

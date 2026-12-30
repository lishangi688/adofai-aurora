# Aurora（暂定名）— 需求与技术方案

> 版本：v0.1（2026-09-28）
> 说明：本文档是我（AI）根据你的决策 + 实际机器环境调研整理的，用来对齐目标。你随时可以改。

---

## 1. 一句话目标

做一个 **Windows 桌面软件**，用来替代 Unity Mod Manager（UMM），为《冰与火之舞》(A Dance of Fire and Ice, ADOFAI) 提供
**在线浏览/下载/安装/卸载/更新 mod** 的能力，并且界面现代化、全中文。

---

## 2. 需求清单（已确认）

### 2.1 核心
| 编号 | 需求 | 说明 |
|---|---|---|
| R1 | 独立软件 | 不是 UMM 的插件，是一个自己的 exe |
| R2 | 完全取代 UMM | 自动接管机器上已有的 UMM 安装；用户以后只开这一个软件 |
| R3 | 在线 mod 站 | 对接 `adofaitools.top`，内置 Aurora 专用公共 API key（用户也可填自己的） |
| R4 | 在线操作 | 浏览、搜索、下载、安装、卸载、更新 |
| R5 | 更新来源 | 汇总已启用的资源站与 GitHub / Repository.json，依据推荐版本和历史判断更新，同版按下载偏好选择；每个 Mod 也可手动绑定 GitHub 仓库 |
| R6 | 本地 zip 安装 | 支持用户手动选一个本地 zip 安装（资源站可能不全） |
| R7 | 收藏 | 收藏 mod，单独查看 |
| R8 | 更新提醒 | **打开软件时**检查一次并提示 |
| R9 | 现代 UI | 替代 UMM 老旧的 WinForms 界面 |
| R10 | 中文界面 | 仅中文 |
| R11 | 游戏版本兼容提示 | 读取 mod 要求的游戏版本，提示可能不兼容 |

### 2.2 明确**不做**
- ❌ 一键更新全部（最新版不一定稳定，且 mod 常绑定游戏版本，交给用户自己判断）
- ❌ 支持其它游戏（只服务 ADOFAI）
- ❌ 后台常驻定时检查更新（只在打开时检查）

---

## 3. 实际环境事实（已在你机器上核实）

| 项 | 值 |
|---|---|
| 游戏安装路径 | `D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice` |
| Steam AppID | `977950` |
| 另一份残缺副本 | `C:\Program Files (x86)\Steam\steamapps\common\A Dance of Fire and Ice`（只有一个 Mods 文件夹，忽略） |
| 已装 UMM | **0.32.5（newman55 官方，MIT）** |
| UMM 注入方式 | DoorstopProxy：游戏根目录 `winhttp.dll` + `doorstop_config.ini` |
| 注入目标 | `A Dance of Fire and Ice_Data\Managed\UnityModManager\UnityModManager.dll` |
| loader 目录内容 | `UnityModManager.dll`、`0Harmony.dll`、`dnlib.dll`、`UnityModManager.xml`、`Config.xml`、`Params.xml`、`Log.txt` |
| mod 存放 | `<游戏目录>\Mods\<ModId>\`，里面有 `Info.json` |
| mod 安装本质 | 把 UMM 格式 zip 解压到 `Mods\<ModId>\`；卸载 = 删文件夹 |
| 现有在线仓库 | `https://ummrepo.ych.yqloss.net/`（YCH），**目前报 TLS 错误，实际是坏的** |

### Info.json 关键字段（决定功能可行性）
```jsonc
{
  "Id": "AdofaiTweaks",
  "DisplayName": "ADOFAI Tweaks",
  "Author": "PizzaLovers007 & CrackThrough",
  "Version": "2.9.3",
  "ManagerVersion": "0.22.14.0",     // 需要的 UMM 最低版本
  "GameVersion": "...",              // 适配的游戏版本  ← 用于兼容提示
  "Requirements": [ ... ],           // 依赖            ← 用于依赖提示
  "LoadAfter": [ ... ],              // 加载顺序
  "AssemblyName": "AdofaiTweaks.dll",
  "EntryMethod": "AdofaiTweaks.Startup.Load",
  "HomePage": "https://github.com/PizzaLovers007/AdofaiTweaks",
  "Repository": "https://raw.githubusercontent.com/PizzaLovers007/AdofaiTweaks/master/Repository.json"
}
```

> 💡 重要发现：`Repository` 字段本身就是"从 GitHub 更新"的标准机制。例如 AdofaiTweaks、CreplayMod 都已自带 GitHub 的 `Repository.json`。我们直接复用这个，比重新发明更可靠。

### GitHub 更新设计（两层）
1. 优先读 mod 自带的 `Repository`（一个 `Repository.json`，格式 `{"Releases":[{"Id","Version","DownloadUrl"}]}`）。按 Mod Id 匹配，忽略大小写。仅当清单只有一条记录且 Id 缺失或空白时，才允许使用该记录作为兼容回退。
2. 没有 `Repository` 时，退回 **GitHub Releases API**：取最新 Release → 自动挑最像 mod 的 zip（识别不准时允许用户手动选，并记住选择）
3. **raw 不通时改走 API**：`raw.githubusercontent.com` 在国内常被 DNS 污染，但 `api.github.com` 通常能通。
   所以当 `Repository.json` 取不到时，只要链接是 GitHub 域名，就自动改用 Releases API 再试一次。

### 更新来源优先级（R5 的核心）
资源站与 GitHub 是**互补**关系，不是二选一：GitHub 上作者首发，资源站国内快、但可能滞后。

```
每个已安装 mod：
  ① 查资源站  → 版本 A（国内稳定，可能滞后）
  ② 查 GitHub → 版本 B（作者首发，国内可能连不上）
  ③ 按版本历史等信息确定目标版本；同版本默认优先资源站，也可设置下载偏好
```

| 网络情况 | 表现 |
|---|---|
| GitHub 不可达 | **先做一次很短的连通性探测**（8 秒），不通就跳过所有 GitHub 检查（避免"N 个 mod × 超时"），只用资源站结果，界面只显示一条轻提示「GitHub 未连通」 |
| GitHub 可达 | 能看到作者刚发布的最新版，来源标注为 `GitHub` |
| 两边版本不同 | 状态行同时给出另一来源的版本，例如「可更新 → 2.6.0（GitHub）　·　资源站 2.5.0」 |

**下载兜底**：下载入口不可用或传输失败时，先尝试同版副本。GitHub 下载失败时还可使用已确认比本地新的资源站版本，并说明实际安装的版本。取消、校验失败或安装失败后停止。

**限流保护**：GitHub 未授权接口只有 60 次/小时，因此检查结果缓存 10 分钟（失败缓存 2 分钟）；
设置里也提供「同时查询 GitHub」开关，关掉后只查资源站，更快更安静。

---

## 4. 技术方案

### 4.1 技术栈
- **语言/框架**：C# / **.NET（WPF 桌面）**，Windows 11 Fluent 风格
- **UI 库**：WPF-UI（Fluent 主题，Mica 材质、现代控件）
- **MVVM**：CommunityToolkit.Mvvm
- **HTTP**：`HttpClient`（天然支持现代 TLS，顺便修复 UMM 的 TLS 报错）
- **JSON**：`System.Text.Json`
- **压缩**：`System.IO.Compression`
- **本地数据**：`%AppData%\AdofaiModManager\`（配置、收藏、API key、GitHub 绑定）

### 4.2 "完全取代 UMM" 怎么实现
不重写 loader，而是**复用 UMM 官方 MIT 的现成组件**：
- 打包官方 0.32.5 的 `UnityModManager.dll`(net35) + `0Harmony.dll` + `dnlib.dll` + `winhttp_x64.dll/x86.dll` + `doorstop_config.ini` 模板
- 部署 = 把 loader 复制到 `_Data\Managed\UnityModManager\`，把 `winhttp.dll` + `doorstop_config.ini` 放到游戏根目录
- 卸载 = 还原以上文件（并处理 UMM 曾经"Assembly 方式"留下的 `.original_` 备份，做干净还原）
- 首次运行：检测已有 UMM 安装并"接管"，不重复注入

### 4.3 主要页面（初稿）
1. **首页/在线 mod**：搜索 + 分类/排序 + mod 卡片（图标、名称、作者、版本、下载量）
2. **mod 详情**：介绍、更新日志、依赖、兼容性、下载/安装/更新按钮、绑定 GitHub、收藏
3. **已安装**：启用/禁用、卸载、更新、打开文件夹、版本回退
4. **收藏**
5. **设置**：游戏路径、API key、GitHub Token（可选，提升限额）、更新检查、关于/开源许可

---

## 5. 许可证与发布

| 组件 | 许可证 | 我们的义务 |
|---|---|---|
| UMM 0.32.5 | MIT（© 2018 newman55） | 保留版权 + 许可文本，注明"基于 UnityModManager" |
| dnlib / Harmony | MIT | 保留声明 |
| Ionic.Zip (DotNetZip) | MS-PL | 保留声明 |
| UnityDoorstop (winhttp) | MIT | 保留声明 |
| 本软件 | 由你决定（建议 MIT 或 GPL） | — |

- 发布前建议**换一个自己的名字**，避免与官方 UMM 混淆
- ⚠️ **必须提前拿到 `adofaitools.top` 站长对"第三方客户端调用接口 + 公开分发"的许可**，否则接口随时可能被封
- ✅ 已创建 **Aurora 专用公共 key**，随开源客户端内置；该 key 公开、可在后台撤销，用户也可填写自己的 key 覆盖（0.1.12 起）

---

## 6. 分阶段计划

| 阶段 | 内容 | 状态 |
|---|---|---|
| P0 | 环境搭建（.NET SDK 10.0.401 + Git 2.55） | ✅ 完成 |
| P1 | 项目骨架 + 现代 UI 外壳 + 游戏路径自动识别 | ✅ 完成 |
| P2 | mod 本地管理（列出已装 mod、本地 zip 安装、卸载、启用/禁用） | ✅ 完成 |
| P3 | loader 接管（检测/部署/卸载 UMM loader）+ 内核独立更新通道 + 回滚 | ✅ 完成 |
| P4 | GitHub 更新通道（Repository.json + Releases API + 手动绑定） | ✅ 完成 |
| P5 | 资源站对接（API key、浏览、搜索、下载安装、更新提醒） | ✅ 完成（更新提醒在 P6） |
| P6 | 收藏、兼容性提示、打磨、打包安装器、许可页 | ✅ 完成 |
| P6.5 | 首次使用向导（游戏目录 / 加载器 / 资源站，每步可跳过） | ✅ 完成 |
| P7 | Aurora 自身更新检查（GitHub Releases + 资源站工具库双通道） | ✅ 完成 |
| P8 | 发布 v0.1（GitHub 仓库 + Release，zip 与安装包两种形式） | ✅ 完成 |

### v0.1.1 计划（接入资源站）

**目标**：站长把 Aurora 上架到资源站后，让「资源站通道」真正可用、可靠。

配套文档：[`docs/SITE-LISTING.md`](SITE-LISTING.md)（给站长的对接说明，含命名与字段约定）。

要做的：

1. **显示名识别放宽**（站点 slug 是自动生成的 `tool-xxxxxxxx`，只能靠名字）
   - 现在：显示名包含 `Aurora`，或去空格后正好等于 `Aurora`
   - 增加：显示名**以 `Aurora` 开头**（如 `Aurora 模组管理器`）
2. **同时搜索 Mod 库**：万一站长把它放在 `Mod 资源库` 而不是工具库，也能识别
   （`/api/mods` 与 `/api/tools` 的字段结构一致，逻辑可复用）
3. **手动指定兜底**：设置里允许用户手动填写「Aurora 在资源站上的名字」，
   自动识别失败时仍可用（应对站长改名、或第三方镜像站）
4. **接入后实测**：确认 `资源站最新版本 > 当前版本` 时能正常提示，
   并在资源站版本更高时优先使用资源站的下载入口
5. 顺带：把「检查更新」的结果文案写清楚来源（`GitHub` / `资源站`）

不在这个版本做：自动下载安装、静默后台常驻检查。

### 修复记录（未发布，将随 0.1.1 一起）

2026-09-30 的真实使用暴露了三个问题，均已修复并真机验证：

| # | 现象 | 根因 | 修复 |
|---|---|---|---|
| 1 | 资源站上的 mod 更新了，客户端却没提示 | 站点侧匹配用**精确显示名**做键；站长把名字从 `AccurateJudgementBar` 改成 `AccurateJudgementBar (3.4.0 and 3.3.1)` 后立即失效 | 增加**规范化匹配**（去掉括号说明、空格、标点后比对）＋ slug ＋ 安装映射多键登记 |
| 2 | 更新后出现两个同名 mod（游戏里其实只生效一个） | 早期用 UMM / 手动解压装的 mod，**文件夹名 ≠ Info.json 的 Id**（实测 `out`、`Creplay v2.15`）；旧逻辑只删"与 Id 同名"的文件夹 | 安装前删除**所有 Id 相同**的文件夹，并保留旧 `Settings.xml` |
| 3 | 升级后卡片显示"v2.4.1 可更新到 2.4.1" | 更新结果**按 Id** 存，重复文件夹的检查结果互相覆盖 | 结果改按**文件夹名**存（`InstalledMod.UpdateKey`） |

另外：已安装页现在会检测"重复安装"并在卡片上给出提示，方便用户清理。

> 教训：凡是拿"站点数据"去匹配"本地数据"的地方，都不要依赖站长/作者不会改名；
> 安装映射（站点 id ↔ UMM Id）是最可靠的锚点，规范化匹配是兜底。

### 待办（不排期）

- **Mod 与游戏版本兼容性** —— 详见 [`docs/COMPATIBILITY.md`](COMPATIBILITY.md)（设计讨论稿）
  - 实测结论：`Info.json.GameVersion` 在 11 个已安装 mod 中声明数为 **0**，现有兼容判断实际上从未生效
  - 推荐主力：**读 UMM 运行日志**（`…_Data\Managed\UnityModManager\Log.txt`）——事实级信号、零维护，
    还能顺带发现重复安装与加载失败；其次是作者在 Release 说明里的声明（Creplay 就写得很规范）
  - 待与朋友、站长商议后再决定范围（含是否推动站点增加结构化「适配游戏版本」字段）
- GitHub 仓库的介绍（About / README 首屏文案）后续要再打磨一次
- 给 Aurora 自身也做一个「一键下载并更新」的自动更新（需要处理管理员权限与自我替换）

### 一键自动更新（v0.1.2 起）

发现新版本后，用户点「立即更新」即可自动下载并替换，完成后自动重启 —— 不再需要手动下载解压。

| 形态 | 做法 |
|---|---|
| **绿色版** | 下载压缩包 → 校验包内 `update.json` 的版本 → 解压到临时目录 → 生成一个 cmd 脚本，**等 Aurora 退出后**用 robocopy 覆盖程序目录并重启 |
| **安装版** | 下载安装包（GitHub 直接给 exe；资源站给合并包，从中取出 Setup.exe）→ **打开安装程序交给用户自己装**（不做静默安装）。带 `/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS`，安装器会在需要时自动关闭 Aurora、装完自动重新打开 |

**发布包策略**

| 渠道 | 文件 | 说明 |
|---|---|---|
| GitHub Releases | 绿色版 zip + 安装包 exe（两个独立文件） | 各取所需，体积最小 |
| 资源站（工具库） | **一个** `Aurora-x.y.z-all.zip` | 站点一个版本只能挂一个文件，所以打成合并包 |

合并包结构（绿色版文件夹 + 安装包 + `update.json` + 说明）：

```
Aurora-0.1.2-all.zip
├── Aurora/               ← 绿色版：整个文件夹拖到想要的位置即可（也可覆盖更新）
├── Aurora-Setup-0.1.2.exe
├── update.json                       ← 版本号 + 绿色版文件夹名（客户端据此确认与定位）
└── 说明.txt
```

> 绿色版文件夹与压缩包都用产品全名，是为了让用户从资源站下载后能**直接拖拽**到目标位置。

**Mod 更新判断（2026-12）**

站点的 `latestVersion` 是**作者手动指定**的"最新版本"（`PATCH /creator/mods/{id}/latest-version`，
说明为"指定资源详情页默认展示和下载的版本"），所以客户端**不必硬比版本号大小**：

1. 按来源确定推荐目标。modrift 保留 `isLatest` 标记（包括缺少安装包的版本），modlist 保留列表的 `latestVersion`。
   LevelLibrary 的 `00` 资源包只供手动选择。目标已下架时要求重新检查，不能改下其他版本。
2. 版本身份只忽略首尾空白、大小写和数字前的 `v`。查找安装包优先匹配原始标识，其次接受唯一的同版记录；有歧义时不自动选择。相同版本无需补查历史。
   不同版本优先使用同一来源的发布或创建时间，缺时间时使用来源的新到旧顺序。
   同一版本重复、时间相同等情况无法确定先后；作者将推荐版本调回旧版时，不提示降级。
3. 缺少历史（包括 GitHub 标签及 Repository.json）时，仅比较可对应的数字段或同格式修订号。
   例如 `2.1.2 → 2.1.2_hotfix1` 需要发布历史佐证；无法判断的手装版本标为「版本不同」。
4. 启用的来源分别匹配。优先使用安装时记录的 UMM Id，再匹配本地 Id、显示名及规范化名称。同一站点有多个同等可信的条目时跳过该站。能从其他来源历史确认目标更旧时，排除该目标和对应的回退下载。
   同一目标默认优先有可靠历史的来源，再按 ADOFAITools、modrift、TUF、modlist 的相对顺序选取，保留原站下载入口。
   跨站不直接比较上传时间。已知没有 UMM 包的来源保留版本历史，跳过其下载入口。推荐版本缺包时在线页显示「暂无安装包」，仍可手动选择其他可用版本。GitHub 附件有歧义或 Repository.json 缺少有效直链时，保留已确认的目标版本，只允许选用同版副本。
   可靠历史已确认更新时，允许选择单独无法判断先后的同版副本。modlist 明确不支持 Windows 的版本仅保留历史；TUF 旧版本须有适用直链，通用端点仅用于最新版。
   获取地址超时、版本信息 JSON 无效、下载返回网页或传输失败时，先尝试同版本的其他来源；GitHub 更新仍可回退到已确认比本地新的站点版本，并说明实际安装版本。每次换源前核对实例、检查结果、来源开关和站点身份。取消、文件校验失败、游戏运行、写入冲突或安装失败均停止。

**下载和检查体验**

- 「设置 → Mod 来源 → Mod 下载偏好」保存为 `PreferredModSource`，默认自动。已启用的来源提供同一目标版本时，才按偏好选下载入口。GitHub / Repository.json 仅参与更新，须提供下载链接。在线页首次打开或修改偏好后默认选中对应资源站；保留用户手动选站及收藏的原站入口。
- 在线、收藏和已安装页按实际阶段显示获取地址、缓存、下载、校验及安装状态。Mod 和 Aurora 自身更新共用下载进度逻辑，有文件长度时按接收字节显示百分比，未知时显示已接收的数据量。系统关闭动画时隐藏不定进度动画。
- 收藏保留原站点、所选版本、手选文件 ID 及已知的 UMM Id 映射。旧收藏无文件 ID 时仍选该版本的首选包。更换站点或旧自定义收藏无法确认来源时，提示核对后重新收藏。修改访问配置会隔离旧目录、详情及安装包缓存，收藏身份不随凭据变化。旧版无来源标识的安装包仅在站点提供的 SHA256 校验通过后复用。
- 在线安装期间，列表刷新等待安装结束。相同来源、缓存范围、资源类型和 slug 恢复手选版本及文件；选项下架时禁用安装并提示重选。
- 安装、更新、卸载和启停共用实例互斥，覆盖选择文件、获取地址、下载、换源和写入。完整扫描按文件夹、UMM Id 和本地版本清除失效结果，阻止在途旧检查写回。已安装页更新会在下载及替换前复核本地版本和检查结果；在线页与本地 ZIP 仍允许主动换版。
- 启动检查、首页和「检查全部更新」共用任务；侧栏先显示扫描、联网、读取列表等阶段，再显示已完成条目数和总数。切换实例、来源或本地 Mod 发生变化时，允许立即重新检查。单项检查单独显示状态。
- 主窗口接收资源管理器拖入的一个或多个本地 ZIP，按内容识别 Mod 和 UMM。只有一个实例时直接安装 Mod，多实例时先确认目标目录；安装 UMM 始终确认。同一 Mod 有多个版本时让用户选择，仅在能确定先后时预选最新版。取消不写入；「安装本地 ZIP」共用同一流程及保护。文件逐个安装，单个失败不影响其他。成功后清除对应的旧更新提示；安装中切页时，留在新页面并刷新本地状态。
- 本地 UMM 压缩包（拖放、「UMM 环境」、首次向导）部署前核对 SHA256，依据为内置哈希、作者的 GitHub Release 和 ADOFAI Tools，冲突时以作者发布的为准。已知版本但哈希不符时拒绝安装；无法核实时默认取消，由用户决定。
- Mod 与 UMM 的安装、更新、卸载、回滚共用一个排他许可，从核对持续到写入结束。UMM 回滚按游戏目录恢复上一次成功切换前的版本，没有记录时选择较低的最高版本。

作者在 `Info.json` 与各资源站使用一致的版本号，能让客户端准确找到同一条版本记录。

**版本号怎么显示（2026-10-04 用户反馈后统一）**

- **不擅自加 `v`**：版本号一律按作者写的原样显示。mod 的版本来自 `Info.json`，
  资源站侧来自 `latestVersion.versionId`，两者都**原样输出**
  （以前客户端统一拼成 `v26.5.1`，但作者普遍不写 `v`，所以显示成什么样由作者决定）。
- 显示口径：「已安装」列表显示 `Info.json` 的版本（就是实际装的那一版）；
  「在线 Mod」列表显示资源站上的版本；更新提示里给的是"远端版本"和来源。
- 在线页和更新中心统一走 `Services/VersionScheme`。在线角标对应当前来源，已安装页显示各来源的合并结果。
  modrift 和 modlist 复用列表历史；其余来源按需补查已安装且版本不同的条目，另保留资源包过滤。
  列表缓存 10 分钟、详情 30 分钟。手动刷新在线页使缓存过期，保留离线快照。
- 顺带修了「在线 Mod」列表"可更新置顶"一直没生效的问题（原来在 `OrderBy` 里顺手算状态，
  排序时用的还是上一轮的值）：现在先算状态、再排序。

**踩过的坑（都已修，写在这里避免以后再犯）**

1. **cmd 的代码页**：cmd 按系统 OEM 代码页读取批处理文件。脚本里带中文路径（如 `D:\umm优化\…`）时，
   必须用同一个代码页写入（`Encoding.GetEncoding(OEMCodePage)`，并先 `RegisterProvider(CodePagesEncodingProvider)`），
   否则 cmd 读到乱码路径、复制到错误位置。
2. **cmd 的换行**：必须是 CRLF。C# 原始字符串是 LF，直接写出去会让 `goto`/label 失效、脚本"跑空"。
3. **zip 的路径分隔符**：PowerShell 5.1 的 `Compress-Archive` 与 `ZipFile.CreateFromDirectory`
   都会用**反斜杠**（不符合 zip 规范）。打包脚本改为手动写条目、强制 `/`；解压侧也统一把 `\` 归一成 `/`。
4. **.NET Core 默认不带旧代码页**（936 等），要用先注册 `CodePagesEncodingProvider`。

**开发测试钩子**：设环境变量 `AMM_UPDATE_TEST_PACKAGE=<本地包路径>` 可让「检查更新」把该包当成新版本，
用于在不发版的情况下验证整条自动更新链路（版本号仍按包内 `update.json` 与当前版本比较，不会死循环）。

### Aurora 自身更新（P7 设计决策）
和 mod 一样走**双通道**，取版本号更高者：

| 通道 | 来源 | 说明 |
|---|---|---|
| ① GitHub Releases | `github.com/lishangi688/adofai-aurora` | 作者首发；国内可能连不上，失败即忽略 |
| ② ADOFAITools「工具库」 | `adofai-mod-manager` | 仅查询官方站点的固定 slug，按安装形态选择对应文件 |

- `设置 → 更新与关于 → Aurora 更新下载源`：同版本默认优先 ADOFAITools，可选优先 GitHub。偏好保存在 `PreferGitHubForAppUpdates`，只影响 Aurora 自身，不改变 Mod 来源顺序或 UMM 推荐版本。两条通道均遵循「Mod 来源」中的开关。
- 启动检查和手动检查均先选较新版本。同版本下，首选站点缺少匹配安装形态的文件或无法取得直链时，使用另一站的可用文件。只有选到 ADOFAITools 文件时才申请它的下载直链。切换偏好后重新检查，已确认的下载不换源。
- 启动时（若开启「打开软件时自动检查更新」）**静默检查**：有新版本才在窗口顶部显示一条提示条，
  带「打开发布页」和**「忽略此版本」**（记在 `SkippedAppVersion`，同一版本不再重复提示）。
- 用户选择「立即更新」后下载并校验。安装版打开安装向导，绿色版退出后替换并重启。校验不一致时中止；缺少可用直链时可打开发布页。
- 两个更新入口共用互斥保护，每次使用独立临时目录。绿色版只接受含 `Aurora.exe` 或旧名 `AdofaiModManager.exe` 的程序目录。关键写入期间拒绝交接；交接成功后禁止再次更新和新写入，直至退出。交接失败可重试。

### 发布形式（决策）

- **安装包（默认）**：单个 `Aurora-Setup-x.y.z.exe`（Inno Setup 制作）。
  - 安装向导第一步可选：**为所有用户安装**（默认，`Program Files`，需要管理员）/ **仅为我安装**（用户目录，免管理员），两种都支持**自定义路径**。
  - 自带开始菜单快捷方式、可选桌面快捷方式、卸载程序、许可协议页。
- **绿色版**：`Aurora-vx.y.z-win-x64.zip`，解压即用（给不想安装的人）。
- 一键打包：`installer/build-installer.ps1`（发布 → 绿色版 zip → 安装包）。
- ⚠️ 因为默认可能装到 `Program Files`（只读），**程序不向安装目录写任何文件**：
  配置/收藏/更新源在 `%AppData%\AdofaiModManager`，**日志在 `%LocalAppData%\AdofaiModManager\logs`**。
- 安装包里的中文界面使用社区翻译 `ChineseSimplified.isl`（随安装器分发）。

> P1/P2 完成后已具备：现代 Fluent 界面、导航、设置页（游戏目录自动/手动、API 地址与 key）、
> 已安装页（扫描 `Mods`、启用/禁用走 `Params.xml`、本地 zip 安装、卸载、打开文件夹）。

### 关于「内核」与「外壳」（P3 设计决策）

| | 说明 | 更新方式 |
|---|---|---|
| 外壳 | 本软件（界面 / 在线站 / GitHub 更新 / mod 管理） | 自身版本更新：打开时检查 GitHub 新版本，提示并打开发布页 |
| 内核 | UMM loader（`UnityModManager.dll` + doorstop），负责游戏内注入与加载 mod | **独立更新**：内置稳定内核兜底 + 自建清单更新通道 + 支持回滚 |

- 内核更新清单（`manifest.json`）曾计划由我们自建托管；**现已移除**（设置项与「检查内核更新」按钮一并删除），
  内核更新改为两条路：① 从资源站「工具库」获取最新 UMM；② 用户导入本地下载的 UMM 压缩包。
- 升级内核前**自动备份当前内核**，支持一键回滚（应对游戏更新后内核出问题的场景）。
- 软件内置一个已验证的稳定内核，保证离线可用、随时可"安装/修复"。

#### 注入方式（决策）
- **只实现 DoorstopProxy**（放 `winhttp.dll` + `doorstop_config.ini`，由 UnityDoorstop 调用加载器），这是 UMM 官方推荐方式。
- **不实现 Assembly 方式**（用 dnlib 直接修改游戏本体托管 DLL）。原因：需要移植官方 `Console/Main.cs` 中数百行补丁逻辑，会改动游戏本体、有破坏风险，且 UMM 官方也说明该方式在游戏更新后会失效。
- 界面上「UMM 环境」页展示当前注入方式，不提供方式选择。

> P5 之前的所有工作都**不依赖**资源站，可以现在就开工。

---

## 7. 未决事项

1. ✅ 资源站 API 已实测通过，详见 [`docs/API.md`](API.md)（base URL：`https://www.adofaitools.top`，鉴权：`Authorization: Bearer`）
2. ⬜ 站长对第三方调用/公开分发的授权
3. ⬜ 软件正式名字（暂定 Aurora）
4. ⬜ 本软件自己的开源许可证与是否公开源码
5. ⬜ 分发方式（NSIS 安装包 / 绿色版 zip）
6. ⬜ 是否处理 BepInEx 遗留（游戏目录里有个空的 `BepInEx\plugins\CheryTools`）

---

## 8. 风险

| 风险 | 影响 | 应对 |
|---|---|---|
| 资源站接口没有文档 | 无法对接 | 用 key 实测接口 + 参考 ADOFAI-Tools 源码反推 |
| GitHub Release 命名不统一 | 自动识别挑错文件 | 允许手动指定并记住 |
| UMM 曾用 Assembly 方式**改过**游戏托管 DLL | 卸载不干净可能崩游戏 | 严格备份/还原，先只做 Doorstop 接管 |
| 游戏更新导致 mod 失效 | 用户困惑 | 兼容性提示 + 保留旧版本回退 |
| 公开发布未授权调用接口 | 被站长封禁 | 发布前取得授权 |

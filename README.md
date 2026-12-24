# GitHub Release 监控工具（WinUI 3 版）

对标原 WPF 版「GitHub Release 监控工具 v2.0」的 WinUI 3 重写方案：左侧监控项目列表 + 右侧 Release 详情 + 工具栏/菜单栏/状态栏 + 自动检查。
原生 WinUI 3 控件实现，不依赖 WebView2，单工程、无第三方 UI 库（仅使用 CommunityToolkit.Mvvm 源生成器）。

## 功能对照

| 原 WPF 版功能 | WinUI 3 实现 |
| --- | --- |
| 左侧列表（图标 / 项目名 / 当前版本 / 选中高亮） | `ListView` + `FontIcon` 状态图标 + 版本号，选中项驱动右侧详情 |
| 右侧标题「项目 - 最新版本 ⚠ 发现新版本!」 | `HeaderTitle` + 状态图标/文字，颜色随状态变化（红=有新版本/失败，绿=最新，蓝=其他） |
| 发布者 / 发布时间 / 上次检查时间 | `MetaLine`、`LastCheckedDisplay` |
| 「打开 Release 发布页面」链接 | `HyperlinkButton` → 系统默认浏览器 |
| 发现新版本后一键提升当前版本 | 详情页按钮「更新当前版本为 <tag>」（仅 `UpdateAvailable` 时显示），确认后写入 `CurrentVersion` 并持久化，状态转为绿「已是最新版本」（只改版本号，不下载文件；也可用「编辑项目」手动改版本） |
| 下载文件卡片（名称、大小、下载次数、更新时间、复制按钮） | `ItemsControl` + 卡片 `Border`；「复制」复制该附件 `browser_download_url` |
| 检查更新后一键下载 / 打开 Release（新增） | 附件卡片提供「下载 / 取消 / 打开位置」按钮（进度条 + 状态文字），`AssetDownloader` 后台下载到 `%UserProfile%\Downloads\GitHubReleaseMonitor\<owner>_<repo>\<tag>\`；同时保留「打开Release发布页面」链接 |
| 区别对待 Pre-release（新增） | Release 标记为 pre-release 时：列表项显示「Pre」徽章（同时保留预发布版本号，便于与正式版区分）、详情页显示黄色提示条、状态文字为「发现预发布版本!」；每项目 `IncludePrerelease` 开关控制是否纳入预发布版，扫描选项与扫描结果对话框均提供该开关（默认关闭，仅监控正式版） |
| 复制全部下载链接 | 工具栏按钮，复制所有附件链接（每行一个） |
| 更新说明（Markdown 渲染） | 自研 `MarkdownTextBlock`（标题/段落/粗斜体/行内代码/链接/代码块/引用/列表/分割线/表格） |
| 立即检查更新 / 检查选中项目 / 添加 / 编辑 / 删除 / 设置 | 工具栏按钮 + 「文件」菜单 + 快捷键（F5 / Ctrl+N / F2 / Delete） |
| 设置：GitHub Token、自动检查间隔、启动检查、本地版本同步、关闭按钮行为、下载与通知 | `SettingsDialog`（Token、间隔分钟、启动开关、「检查时同步本机已安装版本」开关、「关闭主窗口（X）时」下拉框：每次询问 / 最小化到系统托盘 / 直接退出程序、「发现新版本后自动下载推荐附件 / 安装包下载完成后自动打开 / 最大同时下载数（1–5）」以及通知中心四类开关：新版本、下载完成、下载失败、检查失败；另有「托盘气泡提醒」开关）；默认间隔 60 分钟（约每小时），旧版默认 30 分钟配置自动迁移为 60 分钟；设置结构版本为 `SettingsVersion = 5` |
| 应用图标、最小化到托盘、更新提醒（新增） | 生成 `Assets/app.ico` 作为窗口/任务栏/可执行文件/托盘图标；最小化按钮隐藏主窗口到右下角托盘（`TrayIconService`，原生 `Shell_NotifyIconW`，无第三方库），托盘左键/双击恢复、右键菜单「显示主窗口 / 立即检查更新 / 退出」；自动检查发现未确认的新版本时弹出托盘气泡提醒，点击气泡打开确认对话框（「确认 / 稍后提醒」），点击「确认」后按「项目 + 版本」记录到 `AcknowledgedUpdates` 不再提示，点「稍后提醒」或未确认则下次自动检查继续提醒 |
| 状态栏「发现新版本: FilmCraft v0.21.1, 检查时间: 16:29」 | 底部状态栏 `StatusText` + 检查中 `ProgressRing` |
| 版本比较判断是否有新版本 | `VersionComparer`：SemVer（v 前缀、预发布标识 `-beta.1`、构建元数据 `+build`、缺省段补齐） |
| 检查结果本地缓存 | `projects.json`：配置 + ETag + 最近一次 Release 快照（离线也能看上次详情） |
| 扫描本地软件并导入监控（新增） | 工具栏「扫描本地软件」/ 文件菜单：扫描已安装程序、常见程序目录与自定义目录，识别 GitHub 仓库与本地版本，核对后批量导入并立即检查更新 |
| AI 翻译更新说明（新增） | 工具栏「AI 模型」/ 菜单「AI」配置任意 OpenAI 兼容 Chat Completions 接口的 Base URL、API Key、模型与目标语言（含预设与连接测试）；模型名称旁「获取模型列表」调用 `GET {Base URL}/models` 检测可用模型并下拉选择；可配置并行并发数（1–6）、附加翻译要求与「清空翻译缓存」；详情页更新说明区域可一键「AI 翻译」，支持原文/译文切换、长文分段并行翻译、SSE 流式实时预览与分段进度、单段瞬态错误自动重试；译文按「项目 + 版本 + 目标语言」缓存到本地 `translation-cache.json` |
| 忽略指定版本（新增） | 详情页「忽略此版本」：不再把该 Release 作为更新/提醒（列表状态灰色「已忽略此版本」），项目发布新 Tag 后自动恢复提示；可随时「恢复此版本提醒」，忽略记录保存在 `ProjectConfig.IgnoredVersion` |
| GitHub 访问与稳定性（新增） | 设置中可自定义 GitHub API 地址（默认 `https://api.github.com`，支持反向代理/镜像）；检查与搜索遇到 408/429/5xx、超时或网络异常自动重试最多 3 次并遵守 `Retry-After`；附件下载支持 GitHub `digest` SHA-256 校验，不一致时删除临时文件并报错 |
| 系统集成与发布（新增） | 单实例运行（再次启动时恢复已有窗口）；「登录 Windows 后自动启动」（HKCU Run）与「启动后最小化到系统托盘」；`scripts/release.ps1` 一键发布自包含压缩包及 `.sha256` |
| 安装包一键处理与下载队列（新增） | 附件卡片显示「排队中 / 下载中（进度条）/ 已下载」；同时下载数由 `MaxConcurrentDownloads` 控制（默认 2，超出排队等待），支持取消（含排队中取消）与停止后重新下载；`ReleaseAsset` 状态机 `MarkQueued/BeginDownload/ReportDownloadProgress/CompleteDownload/CancelDownload` 驱动界面。下载完成的 `.exe/.msi/.msix` 显示「打开安装包」按钮可一键启动；设置可开启「发现新版本后自动下载推荐附件」与「安装包下载完成后自动打开」（自动打开仅对安装包后缀生效，失败时写通知提示） |
| 通知中心与提醒体验（新增） | 工具栏「通知」按钮显示未读数（如 `通知 (5)`），菜单「帮助 → 通知中心」打开 `NotificationsDialog`：查看历史、单条未读圆点、按项目「查看项目」跳转并自动标记已读、全部标为已读、清空记录；通知类型含「发现新版本 / 下载完成 / 下载失败 / 检查失败 / 提示」，各类型可在设置中分别开关或彻底关闭；历史持久化于 `notifications.json`（最多 100 条，最新在前），更新提醒按 `update:仓库@Tag` 去重，检查失败按天+仓库+错误去重；确认新版本时对应通知自动标为已读 |

## 技术栈

- **UI**：WinUI 3（Windows App SDK 1.8，`Microsoft.WindowsAppSDK 1.8.260921001`），`WindowsPackageType=None` 非打包（unpackaged）运行，自包含 Windows App SDK（无需单独安装 Runtime）。
- **运行时**：.NET 8（`net8.0-windows10.0.19041.0`，最低系统 Windows 10 1809 / build 17763）。
- **MVVM**：`CommunityToolkit.Mvvm 8.4.2`（`[ObservableProperty]` 源生成）。
- **网络**：`HttpClient` + `SocketsHttpHandler`（自动解压、连接池复用），GitHub REST API `2022-11-28`。
- **持久化**：`System.Text.Json`，写入 `%LocalAppData%\GitHubReleaseMonitor\`（`projects.json`、`settings.json`、`notifications.json`、`translation-cache.json`、`local-scan-cache.json`）。
- **托盘与通知**：纯 Win32 P/Invoke（`Shell_NotifyIconW` / 隐藏消息窗口 / `SetWindowSubclass` 拦截最小化），不引入第三方托盘库；应用图标 `Assets/app.ico` 同时配置为 `ApplicationIcon` 并复制到输出目录。

## 项目结构

```
src/GitHubReleaseMonitor/
├─ GitHubReleaseMonitor.csproj   # 单工程 WinExe；x64；自包含 WinAppSDK
├─ app.manifest                  # PerMonitorV2 DPI + longPathAware
├─ App.xaml / App.xaml.cs        # 应用入口（XamlControlsResources）
├─ MainWindow.xaml(.cs)          # 主窗口：菜单栏/工具栏/列表/详情/状态栏 + 交互与定时器
├─ Models/
│  ├─ ReleaseModels.cs           # ReleaseAsset（含下载状态）、ReleaseSnapshot、Pre-release 标记
│  ├─ ProjectConfig.cs           # 监控项目配置（仓库、当前版本、IncludePrerelease、ETag、缓存 Release）
│  ├─ ScanModels.cs              # 扫描选项、扫描结果与候选项目（ScanCandidate）
│  ├─ NotificationModels.cs      # 本机通知记录 AppNotification 与 NotificationKinds（UpdateAvailable/DownloadCompleted/DownloadFailed/CheckFailed/Info）
│  └─ AppSettings.cs             # Token / 自动检查间隔 / 启动检查 / AI 翻译配置 / 已确认提醒 / 下载与通知开关（SettingsVersion=5）
├─ Services/
│  ├─ GitHubService.cs           # GitHub Releases API + 仓库搜索 API、错误映射、owner/repo 解析
│  ├─ AiTranslationService.cs    # OpenAI 兼容 Chat Completions 翻译：SSE 流式、长文分段并行（最多 3 并发）、连接测试、错误映射
│  ├─ TranslationCacheStore.cs   # AI 译文本地缓存（项目 + 版本 + 目标语言 + 原文哈希 + 配置指纹）
│  ├─ NotificationStore.cs       # notifications.json 读写（倒序、上限 100、损坏备份）
│  ├─ AssetRecommender.cs        # 从 Release 附件中挑选最匹配 Windows 的安装包
│  ├─ StartupManager.cs          # 开机自启 HKCU Run 写入/删除
│  ├─ TrayIconService.cs         # Win32 托盘图标与气泡通知（Shell_NotifyIconW、隐藏消息窗口、右键菜单、TaskbarCreated）
│  ├─ AppLog.cs                  # 本地调试日志（logs\app-yyyyMMdd.log，滚动清理 30 天）
│  ├─ LocalSoftwareScanner.cs    # 本地软件扫描：注册表/目录/Git/Electron/包信息/README + GitHub 搜索匹配
│  ├─ AssetDownloader.cs         # Release 附件下载：进度、取消、.part 临时文件原子替换、重定向/错误映射
│  ├─ VersionComparer.cs         # SemVer 解析与比较
│  ├─ Stores.cs                  # ProjectStore / SettingsStore（JSON 读写、临时文件原子替换）
│  └─ AppPaths.cs                # LocalAppData 路径
├─ ViewModels/
│  ├─ MainViewModel.cs           # 项目集合、选中项、检查调度（并发 4）、状态栏汇总、保存
│  └─ ProjectItemViewModel.cs    # 单项目状态机 UpdateStatus 与所有派生展示属性
├─ Controls/MarkdownTextBlock.cs # 轻量 Markdown → WinUI Inline 渲染控件
└─ Dialogs/
   ├─ ProjectEditDialog.cs       # 添加/编辑项目（仓库格式解析、重复校验、版本校验）
   ├─ SettingsDialog.cs          # 设置
   ├─ AiSettingsDialog.cs        # AI 模型配置（预设/BaseUrl/Key/模型/语言/连接测试）
   ├─ NotificationsDialog.cs     # 通知中心（历史、未读、查看项目、全部已读、清空）
   ├─ ScanOptionsDialog.cs       # 扫描来源/自定义目录/递归深度/GitHub 搜索选项
   └─ ScanResultsDialog.cs       # 扫描候选列表（名称对应仓库可编辑、置信度、本地版本），勾选导入
```

## 架构与关键设计

### 1. 数据流

```
MainWindow（事件/快捷键/定时器/对话框/剪贴板）
   └─ MainViewModel（集合、选中项、IsCheckingAll、StatusText、SaveProjects）
        ├─ ProjectItemViewModel（INotifyPropertyChanged → 列表项与详情面板绑定）
        │      └─ ProjectConfig（可序列化模型，属性变更即写回）
        └─ GitHubService ──> Models（ReleaseSnapshot / ReleaseAsset）
```

- 详情面板直接绑定 `ViewModel.SelectedProject.*`，无需手写选择变更逻辑；`x:Bind` 的 OneWay 路径带空值保护。
- 所有 `await` 都不使用 `ConfigureAwait(false)`（仅 `GitHubService`/Stores 内部使用），因此续体回到 UI 线程，属性更新不需要 `DispatcherQueue.TryEnqueue`。
- `ProjectItemViewModel` 的每个 `OnXxxChanged` 钩子把变更同步回 `Config`，`SaveProjectsAsync` 只做 `Projects.Select(p => p.Config)` 快照落盘。

### 2. 检查调度（`MainViewModel.RunCheckAsync`）

- `IsCheckingAll` 同步置位（在首个 `await` 之前），天然防止重复点击/并发批次。
- `SemaphoreSlim(4)` 控制并发，逐项 `await CheckItemAsync`；每项独立设置 `IsChecking`（列表项显示 `ProgressRing`）。
- 单项流程：请求 → 出错则 `ErrorMessage` + `Status=Error`；成功且非 304 则写入 `LatestRelease`（自动回写 `Config.CachedRelease` 并重算状态）与 `ETag`；304 则仅 `RecalculateStatus()`。最后更新 `LastCheckedAt`。
- 整批结束后统一 `SaveProjectsAsync()`（`SemaphoreSlim` 串行化写入），并按「发现新版本 → 失败 → 全部最新 → 含未设置版本」的优先级汇总状态栏。
- 单项目检查（`CheckSingleAsync`）：新增/编辑后立即刷新，状态栏给出单项目结果（`已是最新版本: ...` / `发现新版本: ...`）。

### 3. 状态机（`ProjectItemViewModel`）

`UpdateStatus`：`Unknown` / `UpToDate` / `UpdateAvailable` / `AheadOfLatest` / `Error`

- 无 Release 或无当前版本 → `Unknown`（文案区分「尚未检查」/「未设置当前版本」）。
- `VersionComparer.Compare(latest.TagName, CurrentVersion)`：`>0` 更新可用，`=0` 已是最新，`<0` 高于最新（蓝色提示）。不可解析版本按最小处理；完全不可解析时按忽略大小写字符串比较。
- 图标字形与颜色为静态共享画刷：红 `#D13438`（有新版本/失败）、绿 `#107C10`、蓝 `#0078D4`、灰 `#8A8886`。

### 4. 缓存与限流

- 每个项目保存 `ETag`，检查时带 `If-None-Match`；命中 `304 Not Modified` 不消耗 GitHub API 配额（仍计入匿名 60 次/小时的请求计数，只是响应体小）。
- 支持可选 GitHub Token（`Authorization: Bearer`），配置后 5000 次/小时；401/403 速率限制（解析 `X-RateLimit-Remaining/Reset`）/404 都有中文错误提示（详情页 `InfoBar` + 状态栏）。
- `includePrerelease=true` 时调用 `/releases?per_page=10` 取第一个非 Draft；否则调用 `/releases/latest`。

### 5. 自动检查与更新提醒

- `DispatcherTimer` 每 1 分钟 tick，比较 `Now - _lastAutoCheck >= AutoCheckIntervalMinutes`，间隔为 0 则停表；默认 60 分钟（约每小时）。设置保存或启动初始化后重置计时。
- 启动时若 `CheckOnStartup=true` 则执行一次全量检查（期间状态栏显示「正在检查全部项目...」），完成后同样调用 `NotifyPendingUpdatesAsync()`。
- **提醒流程**：`GetUnacknowledgedUpdates()` 收集状态为「发现新版本」且 Tag 不在 `AcknowledgedUpdates` 中的项目（`IsUpdateAcknowledged` 按仓库全名忽略大小写 + Tag 忽略大小写判断）；`NotifyPendingUpdatesAsync()` 通过托盘气泡提醒「发现新版本」，并在状态栏显示待确认摘要，日志记录 `更新提醒: 待确认=N, 气泡=...`。
- **确认后不再提示**：点击托盘气泡（`NIN_BALLOONUSERCLICK`）恢复主窗口并弹出 `ContentDialog`（列出待确认项目，按钮「确认」/「稍后提醒」）。点「确认」对每项调用 `Settings.AcknowledgeUpdate(repo, tag)` 并保存 `settings.json`（将仓库键小写化、只保留最近确认的 Tag），随后检查不再提示这些版本；点「稍后提醒」不写入，下次自动检查继续提醒。检查到比已确认版本更新的 Tag 时因 Tag 不同会重新提醒。
- 托盘右键菜单「立即检查更新」执行 `CheckAllAndNotifyAsync()`（先检查再提醒）；若对话框被其它对话框占用，确认请求会排队到当前对话框关闭后再弹出。

### 6. 输入校验

- 仓库输入支持 `owner/repo`、`https://github.com/owner/repo`、带 `.git` 或 `/releases` 后缀、`git@github.com:owner/repo.git`；解析失败或重复添加会在对话框内联提示。
- 当前版本若非空必须是可解析 SemVer（如 `v1.2.3`、`1.2.3-beta.1`），否则内联报错。

### 7. Markdown 渲染

`MarkdownTextBlock` 是 `ContentControl`，`Markdown` 依赖属性变更时把字符串解析成 `StackPanel` + `TextBlock`/`Run`/`Hyperlink`：
- 围栏代码块 → 灰色圆角 `Border` + `Consolas`；
- 标题 / 段落 / 粗体 `**`/`__` / 斜体 `*`/`_` / 行内代码 / `[文字](https://...)` 链接（`Hyperlink.NavigateUri` 打开系统浏览器）；
- 引用、无序/有序列表（含缩进续行归并）、水平分割线、管道表格（`| a | b |` + 分隔行）；
- 解析失败/未知语法按普通文本降级，不抛异常。

### 8. 持久化

- 路径：`%LocalAppData%\GitHubReleaseMonitor\projects.json`、`settings.json`（`JsonSerializerOptions`：缩进、大小写不敏感读取、UnsafeRelaxedJsonEscaping）。
- 写文件先写 `.tmp` 再 `File.Move(overwrite: true)`；`ProjectStore.SaveAsync` 用 `SemaphoreSlim` 串行化。
- 读取损坏的 `projects.json` 会备份为 `projects.json.broken-{时间戳}` 并视作空列表，不阻塞启动。
- 设置读取后对间隔做 `0..1440` 分钟钳制，并规范化 `AcknowledgedUpdates`；旧版设置（`SettingsVersion < 2`）加载时迁移默认间隔 30→60 并写入版本 2。`CloseWindowAction`（默认 `Ask`，可选 `MinimizeToTray` / `Exit`）保存关闭主窗口行为，非法值按 `Ask` 处理。

### 9. 窗口、图标与系统托盘

- 启动时按 DPI 缩放把窗口设为 1200×800 逻辑像素，并钳制在当前显示器工作区的 94% 内、居中（防止小屏/高缩放时超出屏幕）。
- 图标：`Assets/app.ico`（蓝青圆角底 + 白色下载箭头/托盘 + 琥珀色通知点，含 16/20/24/32/40/48/64/128/256 多帧）同时作为 `.csproj` 的 `ApplicationIcon`、`Assets` 输出内容、`AppWindow.SetIcon` 窗口图标与托盘 `LoadImageW` 图标。
- **最小化到托盘**：通过 `SetWindowSubclass` 拦截 `WM_SYSCOMMAND / SC_MINIMIZE` 与 `WM_SIZE / SIZE_MINIMIZED`，`ShowWindow(SW_HIDE)` 隐藏主窗口；任务栏不保留窗口按钮。首次最小化时提示托盘气泡。
- **托盘交互**：左键单击/双击托盘图标恢复窗口（`ShowWindow(SW_SHOW)` + `AppWindow.Show()` + `SetForegroundWindow`）；右键弹出原生菜单「显示主窗口 / 立即检查更新 / 退出」；退出时释放托盘图标并 `Close()`。
- **关闭主窗口（标题栏 X / Alt+F4）**：通过 `AppWindow.Closing` 拦截。默认 `CloseWindowAction = Ask` 时首次点击弹出选择对话框「最小化到系统托盘 / 退出程序 / 取消」；选择「最小化到系统托盘」会保存设置并隐藏到托盘，选择「退出程序」会保存设置并退出，点「取消」保持窗口。选择结果写入 `settings.json`，之后不再询问；可在「设置 → 关闭主窗口（X）时」改为「每次关闭时询问 / 最小化到系统托盘 / 直接退出程序」。托盘菜单「退出」始终直接退出，不受该设置影响。
- 更新通知：托盘气泡标题/正文在 `NotifyPendingUpdatesAsync()` 生成；点击气泡进入确认对话框。若 Windows 通知设置关闭了气泡或处于专注助手，系统可能不显示气泡，但状态栏摘要与下次检查提醒逻辑不受影响。
- `RootGrid.KeyboardAccelerators` 提供 F5（全部检查）、Ctrl+N（添加）、F2（编辑）、Delete（删除，带确认）。
- 所有 `ContentDialog` 通过 `ShowDialogAsync` 统一设置 `XamlRoot` 并防重入。

### 10. 扫描本地软件（`LocalSoftwareScanner`）

- 三个来源：注册表 Uninstall 列表（HKLM/HKCU × 64/32 位视图，过滤系统组件、补丁、运行库、Microsoft 等发布者）；常见程序目录（`Program Files`、`Program Files (x86)`、`LocalAppData\Programs` 一级子目录）；用户自定义目录（按设置深度递归，跳过 `node_modules/.git/bin/obj/dist/build` 等噪声目录）。
- 直接证据（置信度高）：Git 仓库 `.git/config` 的 `origin` 远程地址（版本取 `git describe --tags --abbrev=0`）；Electron `resources/app-update.yml`（`provider: github` + `owner/repo`，版本取 `package.json` 或 exe 版本信息）；`package.json` 的 `repository/homepage`；注册表 `URLInfoAbout/URLUpdateInfo`；Tauri 等应用在 `%APPDATA%`/`%LOCALAPPDATA%` 下形如 `io.github.<owner>.<repo>` 的应用数据目录标识（与软件名归一化匹配且唯一时采用）；README 中的 GitHub 链接（名称不匹配时降为中置信度且默认不勾选）。
- 无法直连的软件进入待匹配列表（最多 80 个，按名称+版本去重），保留 exe 的 `CompanyName`（如 `Clash Verge Rev`）；按名称调用 GitHub 仓库搜索（`/search/repositories?q=<名称> in:name&sort=stars`，每次取 10 条、最多 15 次；连续 2 次失败停止）。候选评分：仓库名与软件名或 `CompanyName` 归一化完全相同（120/125 分）> 包含关系（40 分）；已归档仓库 -200、Fork -60、近 18 个月有推送 +10，Star 作为次级排序。名称匹配有歧义、仅部分匹配或最佳仓库已归档/Fork 且本地有版本时，最多核对 3 个候选的最新 Release（每轮上限 12 次）：Tag 与本地版本完全一致 +140、本地落后且主版本相同 +70、本地高于候选最新且主版本不同 -140；可信且无歧义时中置信度并默认勾选（名称+厂商匹配 / 版本核对一致），否则低置信度不勾选并提示核对。
- 扫描结果以 `ScanCandidate` 展示（名称、可编辑的 `owner/repo` 文本框、本地版本、置信度、识别依据与路径），已在监控列表的项目标记「已在监控列表」且不可勾选；确认导入时校验 `owner/repo` 格式与选中项之间的重复，导入时再跳过已存在项目，用本地版本作为 `CurrentVersion`、`IncludePrerelease` 取扫描选项（默认 `false`），批量落盘后调用 `CheckItemsAsync` 立即检查更新。
- 扫描在后台线程执行（`Task.Run` + `IProgress<string>` 回报状态栏），取消令牌已贯通；单个注册表项/目录解析失败会被忽略，不影响整体扫描。
- **检查时同步本地已安装版本**：每次检查（手动 / 自动 / 扫描导入后）在请求 GitHub 前调用 `LocalSoftwareScanner.DetectTrackedVersionsAsync`：先快速探测项目保存的 `LocalSourcePath`（`resources/app/package.json`、`package.json`、`app-update.yml`、exe 版本），再对未命中项目回退到已安装程序与常见目录扫描（按仓库全名或归一化名称唯一匹配）；仅当本机版本可解析且比记录版本新（或当前版本为空/非法）时把 `CurrentVersion` 同步为本机版本并写回 `LocalSourcePath`，本机版本较旧则保持记录不变并写日志说明。日志示例：`本地版本同步: DBeaver 21.0.5 (dbeaver/dbeaver) 21.0.5 -> 26.3.1, 依据=README 中的 GitHub 链接, 路径=C:\Program Files\DBeaver`；修改项目仓库或预发布开关时会清空 `LocalSourcePath`，其余编辑保留。
- **设置与可见性**（本轮完善）：`Settings → 检查时同步本机已安装版本`（`AppSettings.SyncLocalVersionsOnCheck`，默认开启）可关闭自动同步；关闭后检查仍会请求 GitHub，但会跳过本地版本检测并写日志「设置已关闭…」。详情元信息区显示「本机版本 / 本地位置 / 识别依据」；`LocalDetectedVersion`、`LocalVersionEvidence`、`LocalSourcePath`、`LocalVersionCheckedAt` 持久化到 `projects.json`，本地版本较新时详情页显示「本地版本同步」提示条（`LocalVersionNotice`）。详情页支持「重新扫描本地版本」按钮：忽略扫描缓存强制重新识别当前项目并立即刷新提示。
- **扫描缓存**：`%LocalAppData%\GitHubReleaseMonitor\local-scan-cache.json`（10 分钟 TTL）缓存未保存路径或未找到的项目（含负缓存），第二次检查时缺少 `LocalSourcePath` 的项目直接命中缓存不再全盘扫描；缓存键为小写 `owner/repo`。缓存过期或手动重扫时强制重新扫描。
- **版本格式兼容**：`VersionComparer` 支持 `Major.Minor.Patch.Revision` 四段版本（如 `1.2.3.0 == 1.2.3`、`1.2.3.4 > 1.2.3`），并继续忽略 `v` 前缀与预发布后缀参与比较。

### 11. Pre-release 与附件下载

- **预发布版本**：项目级 `ProjectConfig.IncludePrerelease`（「编辑项目」中的 ToggleSwitch）控制检查范围。关闭时取 `/releases/latest`（GitHub 本身只返回正式版）；开启时取 `/releases?per_page=10` 并选择第一个非 draft 的发布（含预发布）。`ReleaseSnapshot.IsPrerelease` 来自 API 的 `prerelease` 字段，`ProjectItemViewModel.IsPrerelease` 驱动「Pre」徽章与详情页警告提示条，状态文字为「发现预发布版本!」，避免预发布被当成稳定版而误报/误解。
- **扫描时的开关**：`ScanOptions.IncludePrerelease` 默认为 `false`，在「扫描本地软件」对话框与「扫描结果」对话框中均可勾选；导入项目时写入每个 `ProjectConfig.IncludePrerelease`，随后可在每个项目中单独调整。
- **附件下载（`AssetDownloader`）**：`MainWindow.OnDownloadAssetClick` 为每个 `ReleaseAsset` 维护 `CancellationTokenSource`（窗口关闭时 `CancelAllDownloads` 统一取消）；`DownloadAsync` 校验 URL、创建目标目录、GET 流式写入 `目标.part`（80KB 缓冲，约每 150ms 通过 `Progress<DownloadProgress>` 回报已下载字节与百分比，未知总大小显示不确定进度条），完成后 `File.Move(overwrite: true)` 原子替换为最终文件；取消/超时/HTTP 错误会清理 `.part` 并返回中文错误文案。目标路径 `%UserProfile%\Downloads\GitHubReleaseMonitor\<owner>_<repo>\<tag>\<文件名>`（路径片段经 `SanitizeSegment` 过滤非法字符，避免路径穿越）。
- **附件卡片状态**：`ReleaseAsset` 的运行期字段（`IsDownloading`、`DownloadProgress`、`DownloadedPath`、`DownloadButtonText`、`DownloadStateText`）均为 `[JsonIgnore]`，不会写入 `projects.json`；按钮在「下载 / 下载中… / 重新下载」间切换，下载中显示进度条与取消按钮，完成后显示「打开位置」（`explorer /select,<文件>`）。
- **鉴权与限制**：仅对 `github.com` / `api.github.com` 的请求附带 `Authorization: Bearer <Token>`；私有仓库的 `browser_download_url` 可能需要额外鉴权，若下载失败请先确认 Token 与访问权限（或在浏览器中打开 Release 页面手动下载）。

### 12. AI 翻译更新说明

- **配置入口**：工具栏「AI 模型」或菜单「AI → AI 模型配置...」。`AppSettings` 新增 `AiEnabled`、`AiBaseUrl`、`AiApiKey`、`AiModel`、`AiTargetLanguage`（默认 `https://api.openai.com/v1`、空 Key、简体中文）。`AiSettingsDialog` 提供预设（OpenAI / DeepSeek / 通义千问 / 智谱 GLM / Moonshot Kimi / 硅基流动 / Ollama / 自定义）自动填充 Base URL 与示例模型，支持「测试连接」（发送一条极短请求验证地址/Key/模型）。「设置」对话框保存时会克隆最新 `AppSettings`，不会覆盖 AI 配置。
- **接口**：`AiTranslationService` 直接 POST `{BaseUrl}/chat/completions`（Base URL 已以 `/chat/completions` 结尾则不重复拼接），请求体 `{model, messages, temperature: 0.2, stream: true}`，可带 `Authorization: Bearer <Key>`（Ollama 等本地服务可留空）；优先按 SSE 逐块解析 `choices[0].delta.content` 并实时回调（忽略 `reasoning_content` 仅计字符），若服务端忽略 `stream` 返回普通 JSON 则自动回退解析 `choices[0].message.content`，最终去掉外层代码围栏。
- **检测可用模型**：`AiSettingsDialog` 中模型名称旁「获取模型列表」调用 `AiTranslationService.FetchModelsAsync` → `GET {BaseUrl}/models`（支持 `data[].id`、`models[].id` 与纯字符串数组），去重后以下拉列表展示，选中即填入模型名称；接口未实现 `/models`、返回空列表或鉴权失败时给出中文错误；选择预设后清空旧列表，模型名称仍可手动输入。
- **翻译流程**：`ProjectItemViewModel` 缓存 `TranslatedBody` / `ShowTranslation`（运行期状态）以及流式预览 `PartialTranslation`、分段进度；详情页「AI 翻译」按钮调用 `MainViewModel.TranslateAsync`：未配置时先弹出配置对话框；`BodyMarkdown` 优先级为「流式预览（翻译中）」>「译文（切换开关打开且已有译文）」>「原文」；重新检查到新的 Release 时自动清空旧译文、流式预览与进度。翻译期间按钮禁用并显示进度圈与 `TranslationProgressText`（如“已完成 1/4 段，已接收 1234 字符”），失败时保留旧译文并在更新说明上方显示错误 `InfoBar`。
- **流式与并行**：更新说明超过 7000 字符按行切分（每段最长 7000 字符、总长度上限 42000 字符，超限直接拒绝并提示），并发数由 `AppSettings.AiMaxConcurrency` 控制（1–6，默认 3，受分段数限制）；每段独立 120 秒请求超时与 300 秒流式总超时；`delta` 内容按分段顺序实时拼成预览，约每 250ms 推送一次到 UI；任一分段失败会取消其它未完成分段，抛出首个中文错误。每段遇到超时/网络/5xx/空响应等瞬态错误最多重试 2 次（重试前清空该段半截流式内容，API Key 无效等非瞬态错误不重试）。
- **自定义提示词与清缓存**：`AiSettingsDialog` 支持填写附加翻译要求（`AiCustomPrompt`，≤2000 字符，附加到系统提示词）和「清空翻译缓存」按钮（清空磁盘缓存并重置各项目运行期译文）。
- **后台翻译与切换项目**：翻译是每个项目独立的后台任务，翻译进行中可自由切换查看其它项目；左侧列表对该项目同时显示进度圈和「翻译中」标记。切回正在翻译的项目会立即看到流式预览与进度；后台项目不会覆盖当前查看项目的状态栏进度，切换离开时状态栏提示「已切换到…」，后台完成/失败仅在当前查看项目未翻译时提示。
- **本地缓存**：`TranslationCacheStore` 以「仓库全名(小写) + Release Tag + 目标语言 + 配置指纹」为键，同时保存原文 SHA-256 校验；配置指纹由 BaseUrl、Model、目标语言、自定义提示词、术语表计算（不含 API Key），修改翻译配置会自动失效。缓存文件为 `%LocalAppData%\GitHubReleaseMonitor\translation-cache.json`（最多 500 条，超限淘汰最旧，原子替换写入，损坏时改名 `.broken.<时间>` 忽略）。切换到已缓存项目、检查到新 Release 或点击「AI 翻译」时先查缓存，命中直接显示且不发起网络请求（已有内存译文时点击「重新翻译」跳过缓存）；原文内容、目标语言或翻译配置变化时缓存自动失效。
- **调试日志**：`AppLog` 写入 `%LocalAppData%\GitHubReleaseMonitor\logs\app-yyyyMMdd.log`，记录应用启动、AI 配置保存（不含 Key）、翻译开始/结束、每分段开始、首字 TTFT、分段完成（tokens、耗时、finish、是否 SSE）、失败与缓存命中/写入等；菜单「帮助 → 打开日志目录」可直接打开；日志严禁写入 API Key。
- **缓存与显示提示**：`AiTranslationService.ResolveTargetLanguage` 在目标语言为空时默认「简体中文」；译文仅在成功完成后写入缓存，失败不污染缓存。
- **安全提示**：API Key 以明文保存在 `%LocalAppData%\GitHubReleaseMonitor\settings.json`，请勿在共享机器上保存高权限密钥；请求通过系统代理发出，翻译内容会发送给所配置的 AI 服务商。

### 13. 更新闭环、GitHub 稳定性、系统集成与发布（本轮新增）

- **忽略版本**：`UpdateStatus.Ignored`；`ProjectItemViewModel.ToggleIgnoredVersion` 写入/清除 `Config.IgnoredVersion` 并重算状态；`ApplyLatestVersion` 与新 Release 到达时自动清除忽略记录；右键/详情页按钮文案随状态在「忽略此版本 / 恢复此版本提醒」间切换。忽略的版本在 `UpdateStatus` 汇总中单独计数，不再进入待提醒列表。
- **GitHub 重试与自定义 API 地址**：`GitHubService.SendWithRetryAsync` 对 408/429/5xx、超时与网络错误最多尝试 3 次，优先使用 `Retry-After`，否则 600ms×尝试次数退避；`AppSettings.GitHubApiBaseUrl` 规范化后用于检查、搜索与本地软件扫描，请求失败/重试写入日志。
- **下载摘要校验**：`ReleaseAsset.Digest` 来自 API `digest` 字段；`AssetDownloader.DownloadAsync(..., expectedSha256)` 在流式写入 `.part` 时同步计算 SHA-256，完成后不匹配则删除临时文件并返回中文错误；无摘要或非 SHA-256 格式时按原流程下载。
- **AI 增强**：`AiMaxConcurrency` 可配置（1–6）；`AiCustomPrompt` 追加到系统提示词；单段瞬态错误自动重试 2 次；「清空翻译缓存」会调用 `TranslationCacheStore.ClearAsync` 并重置各项目 `ResetTranslation()`；配置保存日志记录并发数与提示词长度（不记录 Key/提示词正文）。
- **单实例**：`App.OnLaunched` 使用 `Local\GitHubReleaseMonitor_SingleInstance_Mutex`；检测到已有实例时通过命名事件 `Local\GitHubReleaseMonitor_SingleInstance_Activate` 通知已有窗口调用 `MainWindow.ActivateFromSecondInstance()` → `RestoreFromTray()`，新实例退出。
- **开机自启与启动最小化**：`StartupManager.TryApply(bool enable, out string? error)` 写入/删除 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `GitHubReleaseMonitor` 值（命令为 `"<exe>" --startup`）；保存设置时同步写入并记录/提示失败；`AppSettings.StartMinimizedToTray` 为 true 时 `OnRootLoaded` 完成启动检查后隐藏主窗口到托盘。
- **发布脚本**：`scripts/release.ps1 -Version 1.0.0` 执行 `dotnet publish`（Release / win-x64 / 自包含 / 非打包 / WindowsAppSDK 自包含），把发布目录压缩为 `artifacts\GitHubReleaseMonitor-v1.0.0-win-x64.zip` 并生成同名 `.sha256` 文件。

### 14. 更新筛选、推荐附件、限流与 AI 配置指纹（本轮新增）

- **搜索与筛选**：`MainViewModel.SearchText`（匹配项目名、仓库名、当前版本、最新版本、状态）和 `FilterIndex`（全部项目 / 有新版本 / 已忽略版本 / 检查失败 / 已是最新版本）共同生成 `VisibleProjects`；`HasFilter`、`HasVisibleProjects`、`EmptyStateTitle`、`EmptyStateDescription` 驱动空状态提示，主界面提供「清除」按钮。筛选只影响显示，不改变后台检查与提醒（已忽略版本通过 `UpdateStatus.Ignored` 过滤）。
- **推荐附件**：`AssetRecommender.PickRecommended` 从最新 Release 的附件中选择最适合当前 Windows 平台的安装包（.msi/.exe/.zip 优先，x64/amd64 权重最高，macOS/Linux/APK 永不推荐）；详情页在附件列表上方显示「推荐附件（自动匹配 Windows x64）」并提供「下载推荐附件」按钮，复用下载进度/取消逻辑。
- **GitHub 条件请求**：`ProjectConfig.LastModified` 与 `ETag` 持久化，检查时发送 `If-None-Match` / `If-Modified-Since`，命中 `304 Not Modified` 直接复用 `CachedRelease` 且不视为失败；可显著降低限额消耗。
- **GitHub 限流显示**：`GitHubService` 记录响应头 `X-RateLimit-Limit/Remaining/Reset`（`GitHubRateLimit`），状态栏显示「GitHub API 配额: remaining/limit，HH:mm 重置」，并按 `Retry-After`/重置时间退避。
- **通知目标**：托盘气泡里的待确认列表记忆首个待确认项目 ID，点击气泡后自动选中该项目，便于直接处理。
- **AI 术语表与配置指纹**：`AppSettings.AiGlossary`（术语/专名对照，附在系统提示词）；翻译缓存条目额外保存 `ConfigFingerprint`（BaseUrl、Model、目标语言、自定义提示、术语表的 SHA-256，**不含 API Key**）；修改任意翻译配置后旧缓存自动失效。目标语言改为可编辑下拉框（内置常用语言，也可手动输入 BCP-47/自定义名称）。
- **设置迁移**：`AppSettings.SettingsVersion = 5`，`Stores` 在加载旧配置时规范化（补默认值/限制并发数/清理无效 API 地址/迁移下载与通知默认值）；保存为原子替换并做运行期字段校验。

### 15. 安装包一键处理与通知中心（本轮新增）

- **下载队列与并发上限**：`MainWindow.StartAssetDownloadAsync` 统一处理手动下载与自动下载；用 `_downloadCancellations` 字典 + 可重建的 `SemaphoreSlim _downloadSlots` 控制并发（默认 2，设置 1–5）。入队先调用 `ReleaseAsset.MarkQueued()`（界面显示“排队中…”），拿到槽位后 `BeginDownload()`；完成 `CompleteDownload(path)`、失败/取消 `CancelDownload()` 并清理 `.part`；排队中取消同样生效。设置保存后若当前无下载任务会立即重建并发槽。
- **安装包按钮**：`ReleaseAsset.IsInstallerFile` 按 `.exe/.msi/.msix` 识别；下载完成后 `CanOpenInstaller`/`OpenInstallerVisibility` 控制附件行「打开安装包」按钮。`MainWindow.LaunchInstallerAsync` 用 `UseShellExecute=true` 打开文件，失败时弹窗（自动路径改为写通知）。
- **自动下载与自动打开**：检查后的统一后处理 `MaybeAutoDownloadRecommendedAssetsAsync` 在设置开启时遍历有更新的项目，使用 `AssetRecommender` 的推荐附件并调用 `StartAssetDownloadAsync`；下载完成若开启 `AutoOpenInstallerAfterDownload` 且是安装包则直接启动（失败写一条 `Info` 通知）。自动下载不阻塞检查结果与通知写入。
- **通知存储**：`NotificationStore` 读写 `%LocalAppData%\GitHubReleaseMonitor\notifications.json`，保存时按 `CreatedAt` 倒序截断到 100 条，原子写入，损坏文件改名 `.broken.<时间>`；`AppNotification` 仅序列化数据字段（显示辅助属性 `[JsonIgnore]`）。
- **通知写入与去重**：`MainViewModel.AddNotificationAsync` 根据 `NotificationKinds` 检查设置开关、按 `DedupKey` 去重后插到最前、更新 `UnreadNotificationCount` 与 `HasNotifications` 并落盘；新版本通知 `DedupKey=update:仓库小写@Tag`，检查失败通知按「日期 + 各失败仓库与错误」生成；`MarkNotificationReadAsync`/`MarkAllNotificationsReadAsync`/`ClearNotificationsAsync` 同步持久化并写日志。
- **通知中心**：`NotificationsDialog` 列出当前内存中的通知（最新在上），未读项显示圆点；每条带 `ProjectId` 的通知提供「查看项目」按钮，点击后关闭对话框并回调主窗口：标记该通知已读、恢复主窗口、选中对应项目（`SelectProjectById`）；没有 `ProjectId` 的全局通知不显示该按钮。底部/顶部按钮支持「全部标为已读」与「清空记录」。
- **确认新版本联动**：`TryShowPendingUpdateConfirmationAsync` 在用户点「确认」并保存 `AcknowledgedUpdates` 后调用 `MarkUpdateNotificationsReadAsync`，将该批 `update:仓库@Tag` 对应的通知全部标为已读。
- **托盘气泡开关**：`EnableTrayBalloonAlerts` 关闭时不再调用托盘气泡，只在日志和通知中心记录；托盘气泡点击仍恢复窗口并打开更新确认对话框。
- **设置界面**：`SettingsDialog` 新增「下载与安装包」区（自动下载推荐附件、下载后自动打开、最大并发）与「通知」区（托盘气泡提醒、四类通知中心开关）；保存时写回 `AppSettings` 并立即应用下载并发槽。`SettingsVersion` 保持 5。

## 构建与运行

要求：Windows 10 1809+ / Windows 11，.NET SDK 8.0+（含 Windows Desktop 运行时），首次还原需访问 NuGet。

```powershell
# 还原 + 构建（x64 Debug）
dotnet build src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj -c Debug
# 运行
src\GitHubReleaseMonitor\bin\Debug\net8.0-windows10.0.19041.0\win-x64\GitHubReleaseMonitor.exe
# 发布（自包含 .NET + WinAppSDK，可直接拷走）
dotnet publish src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj -c Release -r win-x64 --self-contained true
# 或一键发布压缩包 + SHA256
powershell -ExecutionPolicy Bypass -File scripts\release.ps1 -Version 1.0.0
```

### GitHub Actions 自动发布

仓库内置 `.github/workflows/release.yml`：在 Windows runner 上使用 .NET 8 还原、执行 `scripts\release.ps1`，上传 `GitHubReleaseMonitor-v<版本>-win-x64.zip` 与 `.sha256` 到工作流产物，并创建 GitHub Release。**发布说明（Release Notes）从仓库根目录 `CHANGELOG.md` 提取当前版本对应章节**（若找不到该版本章节则给出提示并回退为最小说明），再附加下载/校验/安装使用说明（`body_path: release-notes.md`）。发版前请在 `CHANGELOG.md` 顶部补充 `## [x.y.z] - YYYY-MM-DD` 一节。

```powershell
# 方式一：推送版本标签自动触发（推荐）
git tag v1.0.0
git push origin v1.0.0

# 方式二：在 GitHub 仓库 Actions → Release → Run workflow 手动输入版本号
```

- 标签格式：`v<主版本>.<次版本>.<修订版本>`，例如 `v1.0.0`；带 `-beta.1` 等后缀会自动标记为 Pre-release。
- 脚本会自动去除 `v` 前缀，并把 `-Version` 传给 `dotnet publish` 写入程序集版本；发布目录为 `artifacts\publish\win-x64`（已加入 `.gitignore`）。
- Workflow 需要 `contents: write` 权限（已配置），使用仓库自带的 `GITHUB_TOKEN` 创建 Release；无需额外 Secret。
- 建议发布前在本地执行一次 `scripts\release.ps1` 验证，并确保 `src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj` 的 `<Version>` 与标签保持一致（可选，仅影响默认版本号）。

也可用 Visual Studio 2022（17.8+，安装「Windows 应用开发」工作负载）直接打开 `GitHubReleaseMonitor.sln`。

> 说明：项目以 `WindowsPackageType=None` 非打包方式运行，首次启动不需要 MSIX 注册；若目标机器缺少 Windows App Runtime，因为已设置 `WindowsAppSDKSelfContained=true`，也可直接运行。

## 使用说明

1. 启动后点击「添加项目」（Ctrl+N），输入仓库（如 `storytold/filmcraft` 或粘贴 GitHub 地址）和当前版本（如 `v0.21.0`），确定后自动检查一次。
2. 工具栏「立即检查更新」（F5）检查全部；「检查选中项目」只检查左侧选中项。
3. 选中项目后右侧显示 Release 标题、发布者/发布时间、当前版本、上次检查、下载文件卡片（逐项「复制」）与更新说明；工具栏「复制全部下载链接」复制选中项目全部附件链接。
4. 检查到新版本时，右侧状态为红色「发现新版本!」（若最新发布为预发布版则显示「发现预发布版本!」并带黄色提示条），并出现按钮「更新当前版本为 vX.Y.Z」：点击并确认后，把监控列表中的当前版本提升为该 Release 的 Tag、自动保存，状态变为绿色「已是最新版本」。此操作只更新版本号记录，不会下载或安装文件（等价于确认你已升级到该版本）；也可用「编辑项目」（F2）手动修改当前版本。
5. 附件卡片中点击「下载」可一键下载该文件到 `下载\GitHubReleaseMonitor\<owner>_<repo>\<tag>\`，下载中可查看进度或取消，完成后点击「打开位置」在资源管理器中定位；「复制」仍复制附件链接；详情页「打开Release发布页面」在浏览器打开 Release 页面。
6. 预发布版本：项目默认只监控正式版；在「编辑项目」中打开「包含预发布版本 (Pre-release)」后，检查更新会把预发布版作为最新版提示（列表显示「Pre」徽章）。“扫描本地软件”与“扫描结果”对话框中的同名开关会作为导入项目的默认值。
7. 「设置」中可填 Token（可选）、自动检查间隔（分钟，0 关闭，默认 60 即每小时）、启动时检查开关。
8. 托盘与提醒：点击窗口最小化按钮将隐藏到右下角托盘，托盘图标左键/双击恢复、右键可「立即检查更新」或「退出」；首次点击窗口关闭按钮（X）会询问「最小化到系统托盘」还是「退出程序」并记住选择，可在「设置 → 关闭主窗口（X）时」中修改。自动检查（含启动检查）发现未确认的新版本时：若开启「托盘气泡提醒」会弹出右下角气泡，点击气泡自动选中首个待确认项目并打开确认列表；无论气泡是否开启，新版本都会写入「通知中心」（工具栏通知按钮显示未读数），点「确认」后这些版本不再提示（记录到 `settings.json` 的 `AcknowledgedUpdates`）且对应通知自动标为已读，点「稍后提醒」则下次检查继续提示。
9. AI 翻译：点击工具栏「AI 模型」（或菜单「AI → AI 模型配置...」），选择服务预设或自定义 Base URL，填入 API Key，点击模型名称旁「获取模型列表」检测接口支持的模型并选择（也可手动填写），再点「测试连接」确认可用后保存。可填写自定义提示词与术语表（如 `API=接口`，每行一条）并编辑目标语言。在详情页更新说明标题右侧点击「AI 翻译」，翻译完成后可点「查看原文 / 查看译文」切换；配置未完成时点击翻译会先引导打开配置对话框。
10. 搜索筛选：左侧顶部搜索框可按项目名、仓库名、当前版本、最新版本、状态实时过滤；右侧下拉可按「全部项目 / 有新版本 / 已忽略版本 / 检查失败 / 已是最新版本」筛选，无结果时点击「清除」恢复全部。状态栏右侧实时显示 GitHub API 配额与重置时间（需仓库检查返回限流响应头）。
11. 推荐附件与安装包：「下载文件」上方自动展示「推荐附件（自动匹配 Windows x64）」及「下载推荐附件」按钮（.msi/.exe/.zip 优先，x64/amd64 权重最高，不推荐 macOS/Linux/APK 附件）；点击附件行「下载」或「下载推荐附件」都会进入下载队列（显示排队中/进度百分比，可取消），同时下载数超过「设置 → 最大同时下载数（1–5）」时其余排队等待。下载完成的 `.exe/.msi/.msix` 会显示「打开安装包」按钮可一键启动；其他文件可点击「打开位置」定位。
12. 翻译缓存：译文按「仓库 + Release + 目标语言 + 翻译配置指纹」缓存到本地，修改 Base URL、模型、目标语言、提示词或术语表后旧译文自动失效；点击「AI 工具 → 清空翻译缓存」可手动重置。
13. 通知中心：工具栏右侧「通知」按钮（未读时显示数量）或菜单「帮助 → 通知中心」打开通知历史；每条带项目按钮的通知可点「查看项目」立即选中该项目并标为已读；支持「全部标为已读」与「清空记录」。通知历史保存在本机 `notifications.json` 中（最多 100 条）。
14. 自动下载推荐附件：在「设置 → 下载与安装包」中开启「发现新版本后自动下载推荐附件」后，每次检查（含自动检查）发现未处理的新版本时，会按推荐附件规则下载 Windows 安装包；若同时开启「安装包下载完成后自动打开」，下载完成并通过 SHA-256 校验后会直接启动安装包（不会自动安装）。设置区还可分别关闭「托盘气泡提醒」及四类通知中心消息（新版本 / 下载完成 / 下载失败 / 检查失败）。

## 已知限制与可扩展方向

- **主题**：自定义静态画刷（状态色、代码块灰底）按浅色主题调校；若需要完整深色模式，可把 `MarkdownTextBlock` 的静态画刷与状态色改为 `ThemeResource`/`ThemeDictionaries` 资源。
- **托盘/通知**：托盘气泡仍由原生 `TrayIconService` 实现，是否显示及展示时长受 Windows 通知设置/专注助手影响；本应用的通知中心为应用内历史面板（最多 100 条），并未接入 Windows 系统通知中心（Action Center）。
- **系统代理**：`SocketsHttpHandler` 默认使用系统代理；如需 PAC/自定义代理，可在 `GitHubService.CreateDefaultClient` 配置 `Proxy`。
- **列表拖拽排序 / 分栏宽度拖拽**：可加 `GridSplitter`（CommunityToolkit Labs）与拖拽排序。
- **私有仓库**：已支持 Token 与自定义 GitHub API 地址（可指向 GitHub Enterprise/代理）；私有仓库附件的 `browser_download_url` 下载可能因鉴权失败，此时请使用「打开Release发布页面」在浏览器中下载。
- **下载续传 / 校验和**：已支持 GitHub API 提供的 `digest`（SHA-256）校验；仍不支持断点续传和独立签名校验，大文件下载中断后需重新开始；下载队列为内存态，应用退出时未完成任务不会自动恢复。
- **AI 配置存储**：API Key 为明文保存在本机 `settings.json`；译文缓存保存在 `translation-cache.json`（含 500 条上限、原文哈希与配置指纹校验，配置指纹不含 API Key），清理该文件或点击「清空翻译缓存」即可重置；运行日志位于 `logs\` 目录。

## 验证记录

- `dotnet build`：0 错误 0 警告（已通过 `NoWarn` 关闭 MVVMTK0045 的 NativeAOT 提示）。
- 运行验证：空列表启动、真实拉取 `storytold/filmcraft` 最新 Release（`v0.21.1`，50 个附件，更新说明 1089 字符）并回写 `projects.json`（`ETag`、`CachedRelease`、`LastCheckedAt` 均已持久化）；`PrintWindow` 截图确认菜单栏/工具栏/列表/详情/状态栏布局正常。
- 本轮新增（Pre-release 开关 + 附件下载）构建通过（0 错误 0 警告），启动后进程响应正常；下载/取消/打开位置与预发布显示需在真机上手动冒烟（下载真实附件、勾选 IncludePrerelease 检查一个含预发布的项目）。
- 本轮新增（AI 模型配置与更新说明翻译）：构建通过（0 错误 0 警告）；使用本地 mock 的 OpenAI 兼容端点对 `AiTranslationService` 做了成功翻译、HTTP 错误、连接失败与长文分段验证；对 `FetchModelsAsync` 验证了 `GET /v1/models` 解析（`data[].id` 去重、纯数组 + `id/name`、已带 `/chat/completions` 的 Base URL 归并、401、空列表、连接失败）；启动应用确认进程存活。真实服务商（OpenAI / DeepSeek 等）的翻译效果与「AI 模型」对话框交互需填入实际 Key 后手动冒烟。
- 说明：界面随后因宿主桌面锁定未能继续截图验证「发现新版本」详情页；其绑定均已由 XAML 编译器（x:Bind 强类型生成 + 空值保护）与数据落盘验证。
- 本轮新增（AI 翻译流式输出 + 分段并行 + 本地缓存 + 调试日志）：构建通过（0 错误 0 警告）；本地 mock OpenAI 兼容端点验证通过——3 分段并行请求（服务端观测 `max_active=3`，总耗时约 0.9s 明显低于串行下限）、SSE 增量预览与进度回调、分段结果按原顺序拼接、`stream:false`/普通 JSON 回退、单分段 HTTP 500 使整体失败并给出中文错误；翻译缓存验证项目大小写不敏感命中、语言/版本/项目/原文变化均失效、重新加载落盘缓存命中、缓存 JSON 不含 Key；日志验证包含开始/TTFT/分段完成/整体完成且不含 Key。用本机实际配置（magpie 网关 `http://127.0.0.1:3425/v1`）对短更新说明实测：首字 TTFT 约 1.84s、总耗时 2.1s、流式 partial 与最终译文正常；应用启动后写入日志并生成 `logs/app-20261223.log`。教程/UI 的「打开日志目录」菜单与进度文案已由 XAML 编译与启动冒烟验证，交互点击仍需手动确认。固定「翻译时查看其它项目」：UI Automation 实测 Clash Verge 翻译中切换到 Cherry Studio 详情正常显示、状态栏显示「已切换到「Cherry Studio」」、列表项目保留「翻译中」标记与进度圈；切回 Clash Verge 可见「已接收 3139 字符…」实时预览与进度状态；后台完成后状态栏提示「AI 翻译完成: Clash Verge（…耗时 8.6s）」。

- 本轮新增（应用图标 + 最小化到系统托盘 + 每小时检查 + 更新提醒与确认）：构建通过（0 错误 0 警告）。实测：输出目录 `Assets/app.ico` 存在、`ExtractAssociatedIcon` 可读取 exe 图标；启动日志记录托盘图标创建（`hwnd=...`）与最小化钩子安装成功；发送 `WM_SYSCOMMAND/SC_MINIMIZE` 后主窗口隐藏且进程存活、日志「窗口已最小化到系统托盘」；发送托盘回调左键消息后主窗口恢复、日志「从托盘恢复主窗口」；通过托盘菜单「立即检查更新」触发检查后日志「更新提醒: 待确认=7, 气泡=True」；发送气泡点击消息后弹出确认对话框（UI Automation 读取到 7 个待确认项目与「确认 / 稍后提醒」按钮），点击「确认」后日志记录确认项目、`settings.json` 写入 `AcknowledgedUpdates`（SettingsVersion=2）；再次立即检查日志「更新提醒: 没有需要提醒的新版本（无更新或均已确认）」；通过托盘菜单「退出」后进程退出；清空 `AcknowledgedUpdates` 后重启应用，启动检查完成后立即记录待确认=7 的提醒。托盘图标/气泡的实际视觉与真实鼠标点击托盘图标需在桌面目视确认（Windows 通知设置可能影响气泡显示）。

- 本轮新增（关闭按钮 X 首次询问 + 设置可改）：构建通过（0 错误 0 警告）。实测：默认 `Ask` 下发送 `WM_CLOSE` 弹出「关闭主窗口」对话框（UI Automation 确认按钮「最小化到系统托盘 / 退出程序 / 取消」），点击「退出程序」后 `settings.json` 写入 `CloseWindowAction=Exit` 且进程退出；以 `Exit` 重启后发送 `WM_CLOSE` 直接退出并记录日志「关闭主窗口: 按设置退出程序」；以 `MinimizeToTray` 重启后发送 `WM_CLOSE` 隐藏窗口到托盘、进程存活并记录日志；通过 UI Automation 打开「设置」确认下拉框当前选中「最小化到系统托盘」，选择「直接退出程序」并保存后 `settings.json` 变为 `Exit`，再次发送 `WM_CLOSE` 直接退出；测试后已将 `CloseWindowAction` 重置为 `Ask`。

- 本轮新增（检查时同步本地软件版本）：构建通过（0 错误 0 警告）。`DetectTrackedVersionsAsync` 实测 9 个监控项目全部命中（约 4 秒）：DBeaver 记录 21.0.5、本机 26.3.1，其余项目版本一致。启动应用自动检查时日志记录 `本地版本同步: DBeaver 21.0.5 (dbeaver/dbeaver) 21.0.5 -> 26.3.1 ...`，`projects.json` 中 DBeaver 的 `CurrentVersion` 已更新为 `26.3.1`、`LocalSourcePath` 为 `C:\Program Files\DBeaver`，并持久化了其他命中项目的本地路径；本机版本等于或低于记录版本时不会降级版本号。

- 本轮新增（更新闭环、GitHub 稳定性、AI 增强、系统集成与发布）：构建通过（0 错误 0 警告）；临时 mock 测试程序验证：3 分段并发（并发上限 2 时观测 `maxActive=2`、共 3 次分段请求）、SSE 流式拼接与进度到 3/3、单段 HTTP 500 自动重试后成功（总请求 4 次）、自定义提示词随请求发送、附件 SHA-256 匹配成功且不匹配时报错并清理临时文件、`StartupManager` 写入与删除 HKCU Run 值；真实应用启动并再次启动时，第二个实例退出、原进程保持单实例并记录「检测到已有实例运行，已通知其恢复主窗口并退出新实例」与「从第二次启动恢复主窗口」。
- 本轮新增（本地版本同步完善）：构建通过（0 错误 0 警告）。启动应用后日志显示 `本地版本检测: 扫描 5 个项目，缓存命中 0 项，匹配 9 项` 并生成 `local-scan-cache.json`；`projects.json` 已持久化 `LocalDetectedVersion`、`LocalVersionEvidence`、`LocalVersionCheckedAt` 与 `LocalSourcePath`；UI Automation 读取详情区显示「本机版本: 1.9.12（检测于 …）」「本地位置: 未识别」「识别依据: 注册表 URLInfoAbout 指向 GitHub」。随后触发「立即检查更新」日志显示 `本地版本检测: 全部来自本地路径或缓存（缓存命中 5 项）`，无新增全盘扫描；点击「重新扫描本地版本」日志显示 `本地版本检测: 扫描 1 个项目，缓存命中 0 项，匹配 1 项`，验证手动强制重扫生效。

- 本轮新增（更新筛选与通知目标、推荐附件、GitHub 条件请求与限流、AI 术语表/配置指纹与目标语言编辑）：构建通过（0 错误 0 警告）。UI Automation 实测：状态栏显示 `GitHub API 配额: 4945/5000，15:22 重置`；9 个项目均已写入 `ETag` 与 `LastModified` 到 `projects.json`；搜索 `DBeaver` 实时过滤为 1 项，搜索无匹配显示空状态与「清除」按钮，点击「清除」恢复 9 项；筛选「已忽略版本」为空后清除恢复；选中 Cherry Studio 显示推荐附件文本 `推荐附件（自动匹配 Windows x64）: Cherry-Studio-2.2.11-win-x64-setup.exe` 与「下载推荐附件」按钮。临时测试程序（已删除）验证：API Key 不影响配置指纹，术语表/自定义提示词/目标语言变更会改变指纹；缓存同配置命中、不同指纹/语言/原文失效、落盘重载命中且 JSON 不含 Key；`AssetRecommender` 在混合附件中选中 Windows x64 `.msi`，且不推荐 Linux/macOS/APK；TCP mock SSE 服务验证请求 `stream:true`、模型/自定义提示/术语表实际进入请求体、不含 API Key、流式 delta 合并为完整译文并触发 partial 进度。真实 GitHub 限流响应头与 304 条件请求需在有配额环境长时间观察日志确认。
- 本轮新增（安装包一键处理、下载队列、通知中心）：构建通过（0 错误 0 警告）。
  - 纯逻辑测试（临时 Harness，已删除）：验证安装包后缀识别、`MarkQueued/BeginDownload/ReportDownloadProgress/CompleteDownload/CancelDownload` 状态切换、推荐附件优先安装包与 x64、设置 v3→v5 迁移（30→60、最大并发默认 2、新开关默认值）、`AppSettings.Clone` 独立性、通知最多 100 条/按时间倒序/损坏文件备份、`[JsonIgnore]` 显示属性不序列化；全部 PASS。
  - UI Automation 实测：工具栏通知按钮名称随未读数变为 `通知 (5)` / `通知 (4)` / `通知`；通知中心标题「通知中心」、说明「共 5 条通知，其中未读 5 条…」、5 行通知与 5 个「查看项目」、按钮「全部标为已读 / 清空记录 / 关闭」；点击「查看项目」后日志记录 `通知已标为已读: 发现新版本：CC Switch v4.0.60, 未读=4` 与 `从通知中心查看项目: projectId=...`；点击「全部标为已读」后日志 `全部通知标为已读: 数量=4`，`notifications.json` 未读 0；`通知` 按钮在无未读时不再显示数字。
  - mock GitHub API 集成测试（3 个本地测试项目，约 2MB 填充的安装包文件 + 慢速流 + sha256 digest，已清理）：`GitHubApiBaseUrl` 指向本地服务，开启自动下载推荐附件与下载后自动打开、最大并发 2；日志显示 3 条 `UpdateAvailable` 通知写入，`自动下载推荐附件: 项目数=3, 并发上限=2`；服务端实测 `test_app1` 与 `test_app2` 同时开始下载、`test_app3` 在二者完成后才开始（排队确认），3 个 `.exe` 均通过 SHA-256 校验并写入 `DownloadCompleted` 通知、自动启动标记程序（`marker.txt` 3 条记录），`notifications.json` 含 3 条 UpdateAvailable + 3 条 DownloadCompleted + 1 条先前的 CheckFailed；mock 返回错误格式时也正确生成检查失败通知。
  - 说明：托盘气泡与通知中心的视觉布局经 UIA/日志验证，真实鼠标点击与系统提示音需桌面目视确认；测试后临时 mock 服务、测试下载文件与测试数据均已清理，真实用户配置已恢复。
- 本轮新增（GitHub Actions 发布流程）：本地执行 `scripts\release.ps1 -Version v1.0.0` 验证通过（自动去除 `v` 前缀、生成约 82MB 自包含 zip 与 SHA-256 校验文件，zip 根目录包含 `GitHubReleaseMonitor.exe`，哈希匹配）；`.github/workflows/release.yml` 已通过 YAML 解析检查。标签 `v1.0.0` 触发的云端构建、Release 创建与资产上传需在推送到 GitHub 后首次验证。
- 本轮修复（GitHub Release 更新说明缺失）：v1.0.0 发布页原先使用 `generate_release_notes: true`，无 PR 信息时正文只生成 `Full Changelog` 链接；新增 `CHANGELOG.md`（含 `[1.0.0] - 2026-12-24` 章节），`.github/workflows/release.yml` 改为「Prepare release notes」从 `CHANGELOG.md` 提取当前版本章节并追加下载/校验/使用说明，再以 `body_path: release-notes.md` 发布（缺少章节时输出警告并回退为最小说明）。已用工作流中的同一 PowerShell 脚本在本地验证 1.0.0 提取结果，并通过 GitHub API 更新已发布的 `v1.0.0` Release 正文（当前约 2729 字符，含完整更新说明与下载使用说明）。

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
| 复制全部下载链接 | 工具栏按钮，复制所有附件链接（每行一个） |
| 更新说明（Markdown 渲染） | 自研 `MarkdownTextBlock`（标题/段落/粗斜体/行内代码/链接/代码块/引用/列表/分割线/表格） |
| 立即检查更新 / 检查选中项目 / 添加 / 编辑 / 删除 / 设置 | 工具栏按钮 + 「文件」菜单 + 快捷键（F5 / Ctrl+N / F2 / Delete） |
| 设置：GitHub Token、自动检查间隔、启动检查 | `SettingsDialog`（Token、间隔分钟、启动开关） |
| 状态栏「发现新版本: FilmCraft v0.21.1, 检查时间: 16:29」 | 底部状态栏 `StatusText` + 检查中 `ProgressRing` |
| 版本比较判断是否有新版本 | `VersionComparer`：SemVer（v 前缀、预发布标识 `-beta.1`、构建元数据 `+build`、缺省段补齐） |
| 检查结果本地缓存 | `projects.json`：配置 + ETag + 最近一次 Release 快照（离线也能看上次详情） |
| 扫描本地软件并导入监控（新增） | 工具栏「扫描本地软件」/ 文件菜单：扫描已安装程序、常见程序目录与自定义目录，识别 GitHub 仓库与本地版本，核对后批量导入并立即检查更新 |

## 技术栈

- **UI**：WinUI 3（Windows App SDK 1.8，`Microsoft.WindowsAppSDK 1.8.260921001`），`WindowsPackageType=None` 非打包（unpackaged）运行，自包含 Windows App SDK（无需单独安装 Runtime）。
- **运行时**：.NET 8（`net8.0-windows10.0.19041.0`，最低系统 Windows 10 1809 / build 17763）。
- **MVVM**：`CommunityToolkit.Mvvm 8.4.2`（`[ObservableProperty]` 源生成）。
- **网络**：`HttpClient` + `SocketsHttpHandler`（自动解压、连接池复用），GitHub REST API `2022-11-28`。
- **持久化**：`System.Text.Json`，写入 `%LocalAppData%\GitHubReleaseMonitor\`（`projects.json`、`settings.json`）。

## 项目结构

```
src/GitHubReleaseMonitor/
├─ GitHubReleaseMonitor.csproj   # 单工程 WinExe；x64；自包含 WinAppSDK
├─ app.manifest                  # PerMonitorV2 DPI + longPathAware
├─ App.xaml / App.xaml.cs        # 应用入口（XamlControlsResources）
├─ MainWindow.xaml(.cs)          # 主窗口：菜单栏/工具栏/列表/详情/状态栏 + 交互与定时器
├─ Models/
│  ├─ ReleaseModels.cs           # ReleaseAsset、ReleaseSnapshot（含展示格式化属性）
│  ├─ ProjectConfig.cs           # 监控项目配置（仓库、当前版本、ETag、缓存 Release）
│  ├─ ScanModels.cs              # 扫描选项、扫描结果与候选项目（ScanCandidate）
│  └─ AppSettings.cs             # Token / 自动检查间隔 / 启动检查
├─ Services/
│  ├─ GitHubService.cs           # GitHub Releases API + 仓库搜索 API、错误映射、owner/repo 解析
│  ├─ LocalSoftwareScanner.cs    # 本地软件扫描：注册表/目录/Git/Electron/包信息/README + GitHub 搜索匹配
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
   ├─ ScanOptionsDialog.cs       # 扫描来源/自定义目录/递归深度/GitHub 搜索选项
   └─ ScanResultsDialog.cs       # 扫描候选列表（名称对应仓库、置信度、本地版本），勾选导入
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

### 5. 自动检查

- `DispatcherTimer` 每 1 分钟 tick，比较 `Now - _lastAutoCheck >= AutoCheckIntervalMinutes`，间隔为 0 则停表。
- 设置保存后重启定时器；启动时若 `CheckOnStartup=true` 则执行一次全量检查（期间状态栏显示「正在检查全部项目...」）。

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
- 设置读取后对间隔做 `0..1440` 分钟钳制。

### 9. 窗口

- 启动时按 DPI 缩放把窗口设为 1200×800 逻辑像素，并钳制在当前显示器工作区的 94% 内、居中（防止小屏/高缩放时超出屏幕）。
- `RootGrid.KeyboardAccelerators` 提供 F5（全部检查）、Ctrl+N（添加）、F2（编辑）、Delete（删除，带确认）。
- 所有 `ContentDialog` 通过 `ShowDialogAsync` 统一设置 `XamlRoot` 并防重入。

### 10. 扫描本地软件（`LocalSoftwareScanner`）

- 三个来源：注册表 Uninstall 列表（HKLM/HKCU × 64/32 位视图，过滤系统组件、补丁、运行库、Microsoft 等发布者）；常见程序目录（`Program Files`、`Program Files (x86)`、`LocalAppData\Programs` 一级子目录）；用户自定义目录（按设置深度递归，跳过 `node_modules/.git/bin/obj/dist/build` 等噪声目录）。
- 直接证据（置信度高）：Git 仓库 `.git/config` 的 `origin` 远程地址（版本取 `git describe --tags --abbrev=0`）；Electron `resources/app-update.yml`（`provider: github` + `owner/repo`，版本取 `package.json` 或 exe 版本信息）；`package.json` 的 `repository/homepage`；注册表 `URLInfoAbout/URLUpdateInfo`；README 中的 GitHub 链接（名称不匹配时降为中置信度且默认不勾选）。
- 无法直连的软件进入待匹配列表（最多 80 个，按名称+版本去重），按名称调用 GitHub 仓库搜索（`/search/repositories?q=<名称> in:name&sort=stars`，最多 15 次；连续 2 次失败停止）：归一化名称（小写、去版本号/portable/setup/x64 等停用词）完全相同 → 中置信度并默认勾选；包含关系 → 低置信度不勾选。
- 扫描结果以 `ScanCandidate` 展示（名称、`owner/repo`、本地版本、置信度、识别依据与路径），已在监控列表的项目标记「已在监控列表」且不可勾选；导入时用本地版本作为 `CurrentVersion`，批量落盘后调用 `CheckItemsAsync` 立即检查更新。
- 扫描在后台线程执行（`Task.Run` + `IProgress<string>` 回报状态栏），取消令牌已贯通；单个注册表项/目录解析失败会被忽略，不影响整体扫描。

## 构建与运行

要求：Windows 10 1809+ / Windows 11，.NET SDK 8.0+（含 Windows Desktop 运行时），首次还原需访问 NuGet。

```powershell
# 还原 + 构建（x64 Debug）
dotnet build src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj -c Debug
# 运行
src\GitHubReleaseMonitor\bin\Debug\net8.0-windows10.0.19041.0\win-x64\GitHubReleaseMonitor.exe
# 发布（自包含 .NET + WinAppSDK，可直接拷走）
dotnet publish src\GitHubReleaseMonitor\GitHubReleaseMonitor.csproj -c Release -r win-x64 --self-contained true
```

也可用 Visual Studio 2022（17.8+，安装「Windows 应用开发」工作负载）直接打开 `GitHubReleaseMonitor.sln`。

> 说明：项目以 `WindowsPackageType=None` 非打包方式运行，首次启动不需要 MSIX 注册；若目标机器缺少 Windows App Runtime，因为已设置 `WindowsAppSDKSelfContained=true`，也可直接运行。

## 使用说明

1. 启动后点击「添加项目」（Ctrl+N），输入仓库（如 `storytold/filmcraft` 或粘贴 GitHub 地址）和当前版本（如 `v0.21.0`），确定后自动检查一次。
2. 工具栏「立即检查更新」（F5）检查全部；「检查选中项目」只检查左侧选中项。
3. 选中项目后右侧显示 Release 标题、发布者/发布时间、当前版本、上次检查、下载文件卡片（逐项「复制」）与更新说明；工具栏「复制全部下载链接」复制选中项目全部附件链接。
4. 检查到新版本时，右侧状态为红色「发现新版本!」，并出现按钮「更新当前版本为 vX.Y.Z」：点击并确认后，把监控列表中的当前版本提升为该 Release 的 Tag、自动保存，状态变为绿色「已是最新版本」。此操作只更新版本号记录，不会下载或安装文件（等价于确认你已升级到该版本）；也可用「编辑项目」（F2）手动修改当前版本。
5. 「设置」中可填 Token（可选）、自动检查间隔（分钟，0 关闭）、启动时检查开关。

## 已知限制与可扩展方向

- **主题**：自定义静态画刷（状态色、代码块灰底）按浅色主题调校；若需要完整深色模式，可把 `MarkdownTextBlock` 的静态画刷与状态色改为 `ThemeResource`/`ThemeDictionaries` 资源。
- **托盘/通知**：可接 `Microsoft.Windows.AppNotifications` 在发现新版本时弹系统通知；托盘可用 `H.NotifyIcon.WinUI`。
- **系统代理**：`SocketsHttpHandler` 默认使用系统代理；如需 PAC/自定义代理，可在 `GitHubService.CreateDefaultClient` 配置 `Proxy`。
- **列表拖拽排序 / 分栏宽度拖拽**：可加 `GridSplitter`（CommunityToolkit Labs）与拖拽排序。
- **私有仓库**：已支持 Token；如需 GitHub Enterprise，可把 API 基地址做成设置项。

## 验证记录

- `dotnet build`：0 错误 0 警告（已通过 `NoWarn` 关闭 MVVMTK0045 的 NativeAOT 提示）。
- 运行验证：空列表启动、真实拉取 `storytold/filmcraft` 最新 Release（`v0.21.1`，50 个附件，更新说明 1089 字符）并回写 `projects.json`（`ETag`、`CachedRelease`、`LastCheckedAt` 均已持久化）；`PrintWindow` 截图确认菜单栏/工具栏/列表/详情/状态栏布局正常。
- 说明：界面随后因宿主桌面锁定未能继续截图验证「发现新版本」详情页；其绑定均已由 XAML 编译器（x:Bind 强类型生成 + 空值保护）与数据落盘验证。

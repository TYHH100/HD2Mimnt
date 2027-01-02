# 项目基础与常用命令

首次定位项目结构、增加服务/工作流或查找入口时读取本文件。业务易错点按根目录 [AGENTS.md](../../AGENTS.md) 的索引读取；版本号以根目录 `Directory.Build.props` 的 `<Version>` 为唯一来源，不把旧阶段总结当成实时状态。

文档统一从 [文档导航](../README.md) 查找。模块说明、契约、计划、实测报告与历史归档按用途存放；移动文档时更新相对链接并检查目标存在，不能只移动文件留下旧入口。维护分类见导航中的“文档维护”。来源：[GitHub 相对链接](https://docs.github.com/en/get-started/writing-on-github/getting-started-with-writing-and-formatting-on-github/basic-writing-and-formatting-syntax#relative-links)。

## 架构与入口

HD2Mimnt 是基于 .NET 10、Avalonia 和 SQLite 的 Helldivers 2 模组管理器，采用 MVVM 和分层架构。

| 项目 | 职责 |
| --- | --- |
| `HD2Mimnt.Core` | 领域实体、接口、枚举，以及只依赖 Core 的纯逻辑（补丁索引解析、加载器规则、IAS 序列化） |
| `HD2Mimnt.Infrastructure` | SQLite Repository、部署实现、工作流、平台适配器、Core 端口的适配器实现（`Ports/`） |
| `HD2Mimnt.Application` | 业务服务与流程编排 |
| `HD2Mimnt.UI` | Avalonia View、ViewModel、DI 注册 |
| `HD2Mimnt.Cli` | 命令行入口：转发到运行中的 UI，或在 UI 未运行时无头执行 |
| `HD2Mimnt.PluginSDK` / `PluginHost` / `PluginLua` | 插件接口、独立进程宿主与 IPC、Lua 脚本运行时（MoonSharp，只在宿主进程引用） |
| `HD2Mimnt.Agent` | CLI 托管服务端（`serve`/`run-once`）与 stdio MCP 协议前端（`mcp`，实际命令仍转发给 CLI） |
| `HD2Mimnt.Worker` | 后台工作进程 |

- UI 入口：`src/HD2Mimnt.UI/Program.cs`；DI 组合根在 `App.Composition.cs` 的 `ConfigureServices`，各模块注册分散在 `Startup/Composition/*Registration.cs`（按模块拆分，新增依赖加到对应模块，不要堆回组合根）。手动构造工厂是重点检查对象；组合根命名空间由架构测试豁免，其余 UI 类型不得引用 Infrastructure。
- 桌面启动流程（数据库自检、迁移、主题/字体、主窗口创建）在 `App.DesktopStartup.cs`；`App.axaml.cs` 只保留 Avalonia 生命周期与图标。
- 主窗口：`src/HD2Mimnt.UI/MainWindow.axaml` 及 `.cs`；页面模型在 `ViewModels/`。
- 当前导入入口是 Application 的 `ModImportService`，部署为 `DeploymentService`，配置激活为 `ProfileService.SetActiveProfileAsync`。未接入的 Core 旧导入器、`UnifiedDeploymentService` 和 `ProfileSwitchService` 已移除；归档阶段报告不代表当前调用链。
- 新增 Application 服务按业务域放入 `Services/` 子目录，沿用 `HD2Mimnt.Application.Services` 或现有 AI 子命名空间。
- 图片相关：Infrastructure 的 `ImageCacheService`（LRU 缓存）、Application 的 `ThumbnailService`（缩略图生成，SkiaSharp 缩放/PNG 编码）、UI 的 `ImagePreviewService`/`ModImageCache`（预览加载与按模组缓存）。图像编解码与字体枚举一律走跨平台的 SkiaSharp/Avalonia，不再使用仅 Windows 可用的 GDI+。

## 分层收敛约定（Application → Infrastructure）

架构测试位于 `tests/HD2Mimnt.Tests/Architecture/`，`ArchitectureRules` 的依赖基线只允许缩减。跨进程共享的请求、结果和进度类型放在 Core。Application 服务通过构造函数显式接收端口，新增端口时同步检查 UI、Worker 和 Agent 的注册。通用适配器由 `PortRegistration.AddInfrastructurePorts()` 注册，依赖宿主路径或设置的端口由宿主注册。

| 依赖性质 | 处理方式 | 例子 |
| --- | --- | --- |
| 纯解析/规则/二进制读写 | 下沉 `Core/<域>/` | `Analysis/*`、`Archive/Hd2IrDetector`、`Hd2IAS/ArsenalPackageWriter`、`Storage/ModVersionStore` |
| 需要进程、注册表、证书、路径上下文 | Core 端口 + 薄适配器 | `IIasCompanionToolchain`、`IHd2IASDeploymentStore`、`IStorageMigrator` |
| 数据库维护动作 | 端口由 `HD2MimntDbContext` 直接实现 | `IAppDatabase`（快照、完整性校验、在线导入、初始化） |
| 整段都是数据层逻辑 | 实现搬到 Infrastructure + Core 接口 | `IDeploymentStateMigration` → `Infrastructure/Migration/DeploymentStateMigrationService` |

## 命令与测试项目

在仓库根目录执行；构建和测试顺序运行，输出锁定与 Headless 限制见 [测试指南](testing-and-lifecycle.md)。

```powershell
dotnet build HD2Mimnt.slnx --no-restore
dotnet build src/HD2Mimnt.UI/HD2Mimnt.UI.csproj --no-restore
dotnet run --project src/HD2Mimnt.UI/HD2Mimnt.UI.csproj
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~ProfileServiceTests"
dotnet test tests/HD2Mimnt.UITests/HD2Mimnt.UITests.csproj --no-build --no-restore --filter "FullyQualifiedName~目标用例"
dotnet publish src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -c Release -r win-x64 --self-contained false   # 本地默认；CI 发布流水线用 --self-contained true 产出免装 .NET 的包
```

- 子进程入口名（UI/Agent/Cli/PluginHost/Worker）一律走 `Core/Platforms/ExecutablePathResolver`（`ExecutableName` / `Resolve`），不要在调用点写死 `.exe`；开发布局的 RID 目录取 `RuntimeInformation.RuntimeIdentifier`。
- 目标平台由 `Directory.Build.props` 的 `HD2TargetOs`（`windows` / `linux`）控制，优先显式值，其次由 `HD2RuntimeIdentifier` 或全局 `RuntimeIdentifier` 的 `linux` 前缀推导，缺省 `windows`；程序集级 `SupportedOSPlatform` 声明随它变化。五个可执行工程（UI/Agent/Cli/PluginHost/Worker）的 RID 默认 `win-x64`，Linux 目标构建用 `dotnet build src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -p:HD2RuntimeIdentifier=linux-x64`（优先，不改变库项目输出路径）；产物入口无 `.exe` 后缀。
- 随包 7-Zip 工具路径统一走 `Core/Platforms/SevenZipToolLocator`（Windows `7za.exe`、Linux `7zz` 26.04 x64，来源与校验和见 `docs/references/licenses/7zip.NOTICE.md`）；`SevenZipToolLocator.Find` 先找随包二进制，Linux 缺失时回退 `PATH` 的 `7zz`/`7z`（Windows 维持随包约定不查 PATH），`EnsureExecutable` 在 Linux 补执行位（跨平台解压可能丢权限）；缺省提示 `Creator.SevenZipMissing` 三语均带安装指引。启动期能力探测由 `UI/Services/RuntimeCapabilityProbe` 写入日志（`运行环境能力探测` 一行含 OS、插件沙箱、bwrap、字体数、7z 状态），探测失败只告警不阻断启动。
- Linux 文件身份与同卷判断统一走 `Core/IO/FileIdentity`：`IsSameFile` 用 `statx` 显式布局 256 字节结构（`LinkCount` 偏移 16、`Inode` 32、`DeviceMajor/Minor` 136/140，UAPI 固定布局）；`IsSameVolume` Windows 按盘符根、Linux 按设备号（目标不存在时沿祖先取最近存在节点），`HardLinkDeploymentMethod` 两处同卷判断都调用它，不要恢复 `Path.GetPathRoot` 比较（Linux 恒为 `/`）。CLI 分离进程 `Cli/DetachedProcess` 在 Windows 用 `CreateProcessW(bInheritHandles=false)`，Linux 经 `/bin/sh` 重定向 0/1/2 到 `/dev/null` 并 `setsid -f -- "$@"` 脱离会话。
- 音频预览输出跨平台：解码链（WEM → `Ww2Ogg.Core` → NVorbis）全托管；输出端使用 NAudio 3 的拆分包，`HD2Mimnt.Infrastructure.csproj` 按 `HD2TargetOs` 条件引用 Windows（`NAudio.Wasapi` + `NAudio.WinMM`，WASAPI 共享模式，失败回退 `WaveOutEvent`）或 Linux（`NAudio.Alsa`，`AlsaOut` 走 ALSA 默认 PCM），并在 Linux 目标定义 `HD2_AUDIO_ALSA` 编译 Linux 分支；`AudioPlaybackEngine.IsSupported` 对 Windows/Linux 为真（可传 `isSupported` 测试），Linux 缺少 `libasound.so.2` 或无可用设备时 `PlayAsync` 返回明确原因（`DescribeFailure` 翻译 `DllNotFoundException` / `AlsaException`）；`RemoteAudioPlaybackEngine` 同样按 Windows/Linux 判断；`AudioPreviewViewModel` 在 `IsSupported == false` 时显示 `AudioPreview.PlatformUnsupported` 且不请求播放。新增 `IAudioPlaybackEngine` 实现（含测试替身）必须实现 `IsSupported`；Linux 打包依赖 NAudio.Alsa 对系统 `libasound.so.2` 的 P/Invoke，不要把 Wasapi/WinMM 引入 Linux 目标（反之亦然）。
- Linux 游戏检测与 CPU 调度降级：`GameDetectionService` 的 Steam 候选按平台生成，Linux 走 `Core/Platforms/LinuxSteamLocator`（候选根含 `~/.local/share/Steam`、`~/.steam/steam`、Snap 版 `~/snap/steam/common/.local/share/Steam`、Flatpak 版 `~/.var/app/com.valvesoftware.Steam/.local/share/Steam` 与 `$XDG_DATA_HOME/Steam`；再解析 `libraryfolders.vdf` 并扫描 `/mnt`、`/media`、`/run/media` 下的 `SteamLibrary`/`Steam`），命中后 `GameInfo.SteamLibraryRoot` 与 `ProtonPrefixPath`（`compatdata/553850/pfx`，不存在为 null 并记录提示）可用；Windows 检测逻辑与顺序保持不变。CPU 调度仅 Windows 提供：非 Windows 在 UI/Agent 两处 DI 注册 `UnsupportedCpuTopologyProvider`（`CpuTopology.CreateUnsupported("platform unsupported")`），`GameCpuSchedulingService` 返回 `Unsupported` 且不调用 Win32，设置页 `CpuSchedulingItem` 由 `IsCpuSchedulingSupported` 隐藏；`Win32CpuTopologyProvider` 自身也带平台守卫。
- WebView2 只在 Windows 目标存在：`HD2Mimnt.UI.csproj` 仅在 `HD2TargetOs == windows` 定义 `HD2_WEBVIEW2` 并引入 `Microsoft.Web.WebView2`/`Core` 引用；`PluginWebView2Control.cs`、`PluginWebView2Environment.cs` 用 `#if HD2_WEBVIEW2` 包裹，非 Windows 是占位实现（普通 `Control`，`Configure`/`Reload` 报 `PluginWebView.PlatformUnsupported`，不引用 `CoreWebView2`）。网页型插件页在非 Windows 由 `PluginUiSurfaceViewModel` 初始 `WebErrorMessage` 显示占位说明并隐藏重载按钮，声明式插件页不受影响。不要在 `#if HD2_WEBVIEW2` 外新增 `CoreWebView2`/WebView2 类型引用，否则 Linux 构建失败。
- **易错点**：切换 RID 会重写 `obj/project.assets.json`，此前 `--no-restore` 的构建会因缺少另一 RID 目标报 `NETSDK1047`；切回目标平台时去掉 `--no-restore` 重新还原即可。
- 平台适配的整体约定（`PathComparer` 路径比较、Proton 前缀与 `/proc` 进程识别、Windows 原生 API 白名单、Linux 打包与平台测试 trait）见 [平台与 Linux 指南](platform-and-linux.md)。

- 单元测试在 `tests/HD2Mimnt.Tests/`，使用 xUnit v2 与 Moq；UI 测试在 `tests/HD2Mimnt.UITests/`，使用 Avalonia Headless 与 xUnit v3，分项目运行。项目间的分层约束由主套件 `Architecture/` 下的架构测试守护，规则与基线维护见 [测试指南](testing-and-lifecycle.md)。
- 多个测试项目共用的夹具与工作负载（`CompatibilityFixture`、`HellForgeCliFixture`、`SoundFixFixture`、`GpuUsageFixture`、`LargeLibraryWorkload`）放在 `tests/HD2Mimnt.TestSupport/`，以项目引用方式使用，不要再通过 `<Compile Include>` 跨项目借用源文件。该程序集只依赖产品程序集，不引用测试框架与测试替身程序（`HellForgeCliFixture` 从各测试项目自己的输出目录取替身文件）。唯一例外是 `PlatformFactAttribute.cs`：Tests 使用 xunit v2、UITests 使用 xunit v3，`FactAttribute` 程序集不同，该文件在 TestSupport 工程中 `Compile Remove`，由两个测试工程各自 `<Compile Include>` 链接编译。为避免牵动大量测试文件，这些类型保留原有命名空间（如 `HD2Mimnt.Tests.Services`），与程序集名不一致是有意为之。
- 测试沿用 arrange-act-assert；名称使用 `MethodName_Scenario_ExpectedResult`；外部依赖使用 Mock，Repository 测试使用隔离数据库并沿用现有测试模式。
- 全量、稳定性和 BenchmarkDotNet 测试按任务需要运行，先确认对应项目实际存在，不照搬历史文档中已失效的路径。

## 业务结构速查

- 部署支持 Copy、SymbolicLink、HardLink；符号链接需满足 Windows 权限要求，硬链接要求同卷。每批部署有 `SessionId`，`DeploymentRecord` / `DeploymentFile` 保存文件与方法追踪，清理按文件记录执行。详细规则见 [部署指南](deployment-and-loaders.md)。
- 工作流定义检测、清单解析、校验与部署文件映射；包括 Legacy、V1、IntegratedArmor，由 `WorkflowRegistry` 管理，JSON 由 `ManifestParser` 解析。
- 新工作流在 `Infrastructure/Workflows/` 实现 `IWorkflow` 的 `CanHandleAsync`、`ParseManifestAsync`、`ValidateAsync`、`GetDeploymentFilesAsync`，再注册到 `WorkflowRegistry`。
- 插件用 `IPlugin` 提供生命周期，用 `IPluginCommand` 向管理器贡献可执行命令：manifest 的 `Commands` 声明元数据（`Placement` 决定入口：`pluginPage` 出现在插件管理页，`modContextMenu` 出现在模组卡片右键菜单并在调用时附带模组名称/作者/说明，`mainMenu` 进入导航栏“插件功能”菜单，`libraryToolbar` 进入模组库工具栏），宿主扫描程序集内的实现并按 `Descriptor.Name` 分发；`IPluginService.ExecutePluginCommandAsync` 校验声明与命令权限、按需拉起宿主并写执行历史。1.6.0 起只读数据能力（`IPluginModAccess` / `IPluginDeploymentAccess` / `IPluginArchiveAccess`）经 `PluginDataRequest/PluginDataResponse` 由 `PluginDataBroker` 代理取数；事件（`mod.imported` / `mod.deleted` / `mod.analyze` / `deployment.pre` / `deployment.post`）由 `PluginEventDispatcher` 后台队列投递，插件需在 manifest `events` 声明，事件为通知型不阻断主流程。权限自 1.6.0 起按能力细化（`mods.read` / `mods.files.read` / `mods.resources.read` / `deployment.read` / `events.receive` 等，目录见 `PluginPermissions`），manifest 只提供初始模式与声明，安装时 `mods.read` 展开为四项，用户可在插件管理页切换 `Sandbox` / `FullAccess`（`IPluginService.SetPermissionModeAsync`，切换会停宿主刷新快照）并逐项开关。插件界面扩展必须保持声明式（主程序渲染），不得把插件程序集加载进 UI 进程。插件全部操作（命令/事件/界面/主题/宿主/数据/AI/存储/配置/安全）由主程序写入 `PluginAuditLog` 审计日志，按 `TraceId`/`ParentId` 组成调用链；`PluginAuditService` 是唯一写入入口，落库前经 `PluginAuditRedactor` 自动脱敏并标记 `IsSensitive`/`IsRedacted`；审计仓库只追加与查询，`PrevHash`/`Hash` 哈希链与 `PluginAuditChainHeads` 链头计数用于检测删改，插件进程只可通过单向 `PluginAuditMessage` 上报本地存储/配置操作。插件管理页卡片上的「审计」按钮打开调用链窗口（`PluginAuditViewModel` / `PluginAuditDialog`）。
- 插件宿主 OS 级沙箱：`Sandbox` 模式启动宿主时按平台隔离——Windows 使用 AppContainer（LowBox，按插件 id 派生确定性 SID、只读/可写目录 ACL、管道 ACL、按 `network` 权限附加 `internetClient`）+ Job Object（`ActiveProcessLimit = 1 + MaxChildProcesses`，`subprocesses` 权限与权限页 1~32 可调配额控制额外子进程、`KILL_ON_JOB_CLOSE`）；Linux 使用 `bubblewrap`（命名空间隔离、只读挂载、私有 `/tmp`、默认断网）并改用 Unix domain socket IPC。策略与状态在 `Core/Interfaces/IPluginSandbox.cs`，实现在 `Application/Services/Plugins/Sandbox/`；隔离准备失败、启动抛错或隔离宿主连接前退出时清理资源并自动降级为普通进程，原因写入 `PluginSandboxStatus.Reason`（`IPluginHostManager.GetSandboxStatus` / `IPluginService.GetSandboxStatus`，插件管理页卡片展示，宿主启动审计记录 `sandbox*` 字段）。**易错点**：未隔离（FullAccess）与降级启动的宿主没有 AppContainer 的 Job 约束，必须同样绑定仅带 `KILL_ON_JOB_CLOSE` 的 Job Object（`PluginSandbox.AttachKillOnCloseJob`，不额外限制子进程数/内存），停止宿主统一走整树强杀（`PluginSandbox.KillProcessTree`，不要只调 `Process.Kill()`），否则插件派生的伴随进程会在停用/卸载后残留并锁住安装目录。卸载须先删安装目录再删数据库记录，删除失败时清理目录内残留进程并退避重试，仍失败则保留记录返回错误（不能出现记录已删、目录还在导致无法重装）；安装遇到数据库无记录的残留目录时先清理再安装。详见 [插件开发指南](../features/PLUGIN_DEVELOPMENT.md) 6.2。
- 新增插件权限/配额时的联动清单：`PluginPermissions.All` 与常量 → `Plugin` 实体 + `HD2MimntDbContext` 的 `CREATE TABLE` 与轻量列迁移（同步 `DatabaseSchemaTests.HistoricalColumns` 和 `schema-snapshot.txt`）→ `PluginRepository` 的 SELECT/INSERT/UPDATE/Map → `PluginHostManager` 的策略组装与三处宿主 DI（UI `PersistenceRegistration`、Agent `AgentHost`）→ `IPluginService` → 权限对话框与三语 resx。Windows Job Object 的 `ActiveProcessLimit` **统计整个 Job 内的进程总数**，放 Extra 子进程配额时必须 `1 + N`，否则授权的 1 个子进程仍报「配额不足」。`steam.access` 权限用于让沙箱内伴随进程加载 `steam_api64.dll`：只授予 Steam 必需文件（不递归放开 Steam 根目录）、游戏用户配置目录与 Valve 注册表只读权限，另有 `PluginReadPaths` 表保存用户在权限页手动追加/移除的自定义只读位置；系统目录与应用数据目录禁止加入白名单。
- 声明式界面在 manifest 的 `ui` 节点：`pages` 生成导航项（`PluginPageView`），`dialogs` 生成浮窗（`PluginUiDialog`），`menus` 按 placement 进入功能菜单 / 模组库工具栏 / 模组右键菜单，`themes` 提供设计令牌覆盖（`PluginThemeService`，白名单见 `Tokens`）。默认页面走 `PluginUiPresenter`，区块类型见 `PluginUiBlockTypes`；交互由 `PluginUiSurfaceViewModel.ExecuteAsync` 发命令，参数形如 `{ "ui": { surfaceId, actionId, values } }`，插件用 `PluginResult.Ok(null, PluginUiUpdate...)` 回传增量区块。`PluginHostManager` 对 `UiJson` 同样做密钥扫描，命中真实密钥立即终止宿主。
- `ui.pages[].kind: "webView2"` + `entry` 可贡献本地 HTML 页面，由 `PluginWebView2Control` 通过 `NativeControlHost` 内嵌；`dotnet` / `lua` / 混合插件可用 `window.hd2.invoke` 调用已声明命令，结构化结果走 `PluginResult.Data` → `DataJson`。入口必须位于插件包内，页面按独立虚拟源隔离并限制资源、导航、弹窗、下载和权限；`keepAlive` 控制切页是否保留实例，`fillWindow` 默认填满内容区。WebView2 包只引用 UI，`WebView2Loader.dll` 必须留在发布根目录。
- 插件结果文本经常是 Markdown（尤其 AI 输出），展示必须用 `MarkdownView` / `MarkdownRenderer`，不要退化为原始文本。安装校验会拒绝 id 重复、菜单无 command/dialog、引用不存在浮窗的界面声明。
- 插件有四种形态，都由 manifest 的 `kind` 区分：`web`（无 DLL/脚本，只贡献 WebView2 页面，不启动宿主）、`dotnet`（默认，`assembly` + `entryType`）、`lua`（`script`，宿主用 `PluginLua` 里的 MoonSharp 沙箱执行）、混合（`kind=lua` 且填 `assembly`，脚本用 `hd2.dll.call` 调用程序集里的 `IPluginCommand`，DLL 按“命令库”加载，不实例化 `IPlugin`）。有运行时的插件入口统一由 `PluginManifest.EntryFile` 解析，安装时把**入口文件**的 SHA-256 记为完整性锚点；`web` 插件只锚定 manifest，命令执行会明确拒绝并提示改用 `lua` / `dotnet`。
- 编译型插件 SDK 同时目标 `net10.0` 与 `net48`，但两种 DLL 都由 .NET 10 PluginHost 加载，不代表支持 Framework 独有 API。包内入口按根目录 → `net10.0/` → `net48/` 解析，`runtime` 仅为元数据；安装哈希必须锚定实际选中文件，托管依赖从入口所在目录和插件根目录解析。官方插件模板与示例维护在独立仓库，不在本仓库内嵌；本仓库只发布 `HD2Mimnt.PluginSDK` NuGet 包与 API 契约。
- `PluginHost` 用 `IPluginRuntime` 抽象两种运行时（`DotNetPluginRuntime` / `LuaPluginHostRuntime`），新增插件形态时实现该接口并在 `PluginRuntimeFactory` 分派，不要在 `Program` 里写 if 分支。Lua 侧 `hd2` 表是脚本触达宿主的唯一入口：没有 io/os/debug/loadfile/package，模块加载限定在插件目录内（`hd2.require` 拒绝 `..` 与绝对路径），`hd2.ai` 仍走 IPC 由主进程代发。
- Lua 命令默认 30 秒超时。MoonSharp 无法安全中断脚本，超时后 `LuaPluginRuntime.HasRunawayExecution` 置位，宿主把超时错误回执发出后 `Environment` 退出回收进程；不要试图在宿主里"取消"一个死循环脚本。
- 插件宿主是**懒启动**（用户确认保留该设计）：启动应用、安装、启用都不拉起插件进程，UI 贡献来自 manifest 静态解析所以立即可见；`InitializeAsync` 只在首次执行命令（权限已授予）时运行。示例插件的初始化日志必须写明"首次调用命令，宿主按需启动"，不要写成让人误以为随应用启动执行的"已初始化"；语义详见 [插件开发指南](../features/PLUGIN_DEVELOPMENT.md) 第 2 节。
- **文本行不能用横向 `StackPanel` 排版**：横向容器以无限宽度测量子元素，`TextWrapping.Wrap` 不生效，长文本会被撑成超宽单行、溢出右边并被裁切（列表「符号 + 文字」曾因此实测出 1143px 的行宽）。一律用 `Grid` + `ColumnDefinitions="Auto,*"`，符号放 Auto、文本放 `*`。行内元素（`InlineUIContainer`）的高度必须小于 `LineHeight`，否则会把该行基线顶下去，看起来像行距不匀。
- 视图 code-behind **不要手写 `private void InitializeComponent()`**。Avalonia 的名称生成器会生成带默认参数的同名方法并负责给 `x:Name` 字段赋值；手写一个无参版本会因精确匹配胜出而被调用，导致所有 `x:Name` 字段保持 `null`（表现为构造期 `NullReferenceException` 或控件永远不响应）。只保留 `InitializeComponent();` 调用即可，`x:Name` 也避免与基类成员重名（如 `Presenter`）。
- 插件贡献的界面入口必须随启用/停用/安装/卸载/授权变更立即刷新：`PluginManagementViewModel.NotifyContributionsChanged()` 是唯一通知点，漏调就会残留导航项与菜单项。所有「清空集合再逐条追加」的刷新逻辑都要先把结果拼进局部集合、最后一次替换，或合并并发调用，否则右键菜单反复弹出时会在 `await` 处交错产生重复条目。
- 插件 AI 只能经 `PluginAiBroker` 代理：密钥留在主进程，提示词/日志/结果统一过 `PluginSecretGuard`，命中真实密钥时 `PluginHostManager` 立即强杀宿主、`PluginSecurityReporter` 停用插件并写入 `Blocked` 历史。`ai.use` 不随安装自动授予。新增任何插件出口文本都必须走 `Sanitize`，不能直传。
- 插件 manifest 的 `Id` 是任意稳定字符串（反向域名或 GUID），IPC 全程按字符串传递；读取 manifest 必须用 `PluginManifestJson.Options`（大小写不敏感、字符串枚举）。安装对话框按逐项勾选授权，`PluginInstallConsent.PersistGrants=false`（仅本次允许）写入 `IPluginGrantSession` 内存授权，`CheckPermissionAsync` 与 `PluginAiBroker` 都必须先查它。IPC 消息类型与按 `Type` 分发的双向解析统一在 `Core/IPC/PluginHostMessages.cs`（`PluginHostMessage.ParseFromHost` / `ParseFromManager`），Application 与 PluginHost 共用这一份定义，不得再各自声明副本；新增消息类型时在类构造函数里设置 `Type` 默认值并接入对应方向的解析，`PluginHostMessageTests` 会校验每个消息恰好被一个方向处理。
- 长任务通过 `TaskService` 创建、报告阶段/进度并结束。批量校验、导入、部署与清理都在 `HD2Mimnt.Worker` 独立进程执行（`TaskService.RegisterProcessWorker` + `WorkerHostManager`，注册在 DI 工厂里），Worker 崩溃/被强杀不会拖死 UI。导入的密码与 HD2IR 确认经 IPC 交互请求回到主进程弹窗；部署/清理靠 `DeploymentResult.Status` 判定终态。进程隔离、取消、交互请求与终态约束见 [测试与生命周期指南](testing-and-lifecycle.md)。
- 模型/音频预览的解析、贴图解码、音频巡检与播放走 `HD2Mimnt.Worker` 的 Preview 长连接会话（`PreviewWorkerSession`，不是一次性任务）：预览打开时懒启动，关闭预览即终止进程，解析缓冲/解码像素/音频缓存随进程归还；大块结果由 Worker 写临时文件、管道只传路径，UI 只保留渲染所需场景。贴图上传 GPU 后 `ModelPreviewViewport` 会通知 ViewModel 释放 CPU 像素，Worker 每传完一批大载荷也会压实 LOH 并收缩工作集，因此反复切换预览分辨率不会让主进程和 Worker 同时叠高；关闭后 `PreviewMemoryReclaimer` 再在后台压实 LOH 并收缩工作集（[LOH 压实](https://learn.microsoft.com/dotnet/api/system.runtime.gcsettings.largeobjectheapcompactionmode)、[SetProcessWorkingSetSize](https://learn.microsoft.com/windows/win32/api/memoryapi/nf-memoryapi-setprocessworkingsetsize)）。GPU 上下文丢失时 CPU 像素已释放，视口会请求 ViewModel 重新加载；远程读取器/播放代理在 `App.axaml.cs` 注册，UI 测试必须注入本地 reader/播放器，否则每次预览都会冷启动真实子进程。
- 外部平台实现 `IModPlatform`，通过 `PlatformRegistry` 使用；平台模型、认证、下载流程隔离在独立模块，见 [平台指南](platforms-and-downloads.md)。
- 核心表包括 `Mods`、`Profiles`、`ProfileMods`、`Tasks`、`DeploymentRecords`、`DeploymentFiles`，以及统一内容索引 `ModContentEntries`、`ModContentIndexStates`、`ModContentPatchFiles`；字段变动须检查实体、补列、SQL 写入/读取和参数绑定，不能只增加实体属性。

## 存储位置

- “设置 → 存储位置”分别编辑应用数据（数据库、配置、日志、备份和插件数据）、模组库（含缩略图）、临时与缓存（图片缓存、下载断点、导入解压和在线更新临时文件）。保存计划后重启迁移；恢复默认位置只回填编辑内容，需要再次保存。
- 只有设置页确认保存了与当前目录不同的位置，才生成待迁移计划并在启动时显示迁移窗口。首次启动、普通启动、保存相同路径（含规范化后相同）之后的启动均跳过搬迁，不自动收拢旧缓存或重写定位文件；未完成的已确认计划仍按提交状态恢复，已提交后的残留文件清理独立执行、不显示迁移窗口。
- 启动定位文件 `storage-locations.json` 留在默认 `%LOCALAPPDATA%/HD2Mimnt`；测试通过 `HD2MIMNT_DATA_PATH` 改变该固定定位目录，不能把隔离测试写到真实用户目录。定位文件必须保持独立于可搬迁数据库，否则下次启动无法找到数据。
- 路径由 `StorageSettingsService` 统一提供并在业务服务创建前迁移。新增临时文件或内部子服务时必须传入当前 `TempPath`，不能继续硬编码系统临时目录；插件子进程通过 `HD2MIMNT_RUNTIME_DATA_PATH` 接收已生效的应用数据目录。已安装插件整包复制到 `<AppData>/InstalledPlugins/<插件 Id>`，与 `<AppData>/Plugins/<插件 Id>` 的私有数据/配置分离；卸载只删除受管安装目录，旧版外部路径记录保留源文件。
- 搬迁使用 SQLite 快照，并映射库路径、缩略图、部署来源和 SQLite 设置中的受管理路径。模组库/缓存不随仅应用数据根目录的移动而隐式更改；最长根目录匹配要包含未移动根，防止重写仍然有效的路径。游戏部署目标和外部目录保持原引用。符号链接部署先清理，避免搬库后出现断链。
- 存储根允许放在应用安装目录的子目录内（便携布局），但不能直接选安装根目录或非空已有目录（`StorageMigration.Validate`/`CheckDestination` 会拒绝）。自动更新采用覆盖复制（Windows `Copy-Item`、Linux `cp -a`），不删除安装目录中发布包之外的 `mods`、数据等文件，因此更新不会清理这些数据；即使缓存目录也位于安装目录内、暂存目录落在安装目录下（`Cache/Temp/AppUpdates`），复制仍只覆盖发布包文件。更新还会用 `app-manifest.json` 检测包内路径是否落入安装目录内的存储根并直接拒绝，旧版本废弃文件清理也跳过存储根且要求旧清单版本与当前运行版本一致。注意：不要将存储根指向发布包已有目录（`Config`、`Assets`、`Tools`、`lib` 等，通常因非空被保存校验拦截），否则可能被同名文件覆盖；手动删除安装目录或重装到新目录会连同其中的数据/模组一起丢失（`uninstall.sh` 只移除桌面入口与图标，不删发布目录），卸载或迁移前需备份；缓存放在安装目录内会让在线更新暂存与日志落在安装目录内，建议数据/模组库使用安装目录下的独立子目录、缓存放在安装目录外。
- 复制期间失败/取消保留源文件，目标只清理带本次搬迁标记的副本；复制完成先持久化提交状态，发布定位后才删除旧文件及 WAL/SHM。中断后的启动按提交状态恢复，不能在提交失败后让业务服务使用半迁移数据库。迁移在后台运行，关闭窗口须等清理完成。

参考：[Microsoft.Data.Sqlite 备份](https://learn.microsoft.com/dotnet/standard/data/sqlite/backup)、[SQLite WAL](https://www.sqlite.org/wal.html)、[Avalonia 文件夹选择器](https://docs.avaloniaui.net/docs/concepts/services/storage-provider)。

### 数据盘繁忙与数据库 I/O

- **连接级参数集中在一处**：`HD2MimntDbContext.OpenConnectionAsync` 一次往返设置 `busy_timeout=15000`、`foreign_keys=ON`、`temp_store=MEMORY`、`cache_size=-16000`、`mmap_size=67108864`，连接串 `DefaultTimeout=15`。不要在单个仓储里另设同名 PRAGMA，也不要退回 5 秒——磁盘排队时 5 秒会把瞬时抖动直接抛成 `SQLITE_BUSY`。
- **不要每次写入都跑 DDL**：`SettingsRepository` 用 `PRAGMA user_version=1` 标记 schema 已就绪，之后每次保存只读标记。若退回成「每次 Open 执行 `journal_mode=WAL` + `CREATE TABLE IF NOT EXISTS`」，每次保存都会多开一次写事务、多抢一次写锁。标记缺失（新库、被整体替换的库）仍走完整初始化，所以恢复/重建后不会缺表。
- **重试的边界**：`SqliteResilience.RunAsync` 只重试 5(BUSY)/6(LOCKED)/10(IOERR)/15(PROTOCOL)，最多 4 次、100~400ms 递增加抖动，其余错误立即抛出。它只包裹**自带事务、失败整体回滚**的写方法；跨多步且中途已产生外部副作用的流程不能整体重试。
- **读路径下沉线程池有前提**：`Microsoft.Data.Sqlite` 的 async API 实际是同步执行，`ModRepository.GetAllAsync` 等已用 `Task.Run` 下沉，避免数据盘繁忙时卡住 UI 线程。这只对「同数据的写入都由调用方 await」的路径成立；带 fire-and-forget 写入的数据（配置文件选项 `ProfileModOptionsDialogViewModel.SaveState` → `PersistModOptionsAsync`）**不能下沉**，否则读会抢在写前面，`ProfileViewModelTests.OpenModOptions_WithSubOptions_*` 会失败。
- **进度落库自适应**：`TaskService` 的正常间隔 200ms，单次提交超过 200ms 即退到 1s，磁盘饱和时减少自身 I/O 排队；不要改成更密的固定间隔。
- **耐久性取向未变**：WAL 仍用默认 `synchronous=FULL`（每次提交 fsync）。改成 `NORMAL` 可显著降低写入延迟，但掉电/蓝屏会丢最近若干次提交，属于产品决策，未经用户确认不要改。
- **用户侧最有效的手段仍是分盘**：数据库、日志、备份默认在 `%LOCALAPPDATA%\HD2Mimnt`，模组库与下载/解压缓存可经「设置 → 存储位置」分到别的物理盘。同盘时任何落盘都排在同一条队列后面，软件只能减少提交次数与让读走内存，无法绕过。

## 代码约定

- 启用 nullable reference types 与 ImplicitUsings，目标框架 `net10.0`。
- 异步方法以 `Async` 结尾，`CancellationToken` 默认值为 `default`。
- 可选日志使用 `ILogger<T>?` 及空条件调用。
- 实体 ID 使用 `Guid`；日期时间保存 UTC，展示时按需求转本地时间。

参考：[.NET CLI](https://learn.microsoft.com/dotnet/core/tools/)、[MVVM Toolkit](https://learn.microsoft.com/dotnet/communitytoolkit/mvvm/)、[Avalonia 文档](https://docs.avaloniaui.net/)。

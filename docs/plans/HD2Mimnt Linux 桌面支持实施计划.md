# HD2Mimnt — Linux 桌面支持实施计划（可执行版）

| 项目 | 内容 |
| --- | --- |
| 模块 | 平台适配（全仓） |
| 目标平台 | Linux x64 桌面（X11 + Wayland，Ubuntu 24.04 为基线；Steam Deck / Bazzite 作为可选验证环境） |
| 技术栈 | C# / .NET 10 / Avalonia 12 / Linux 系统 API（libc、bwrap、XDG） |
| 文档版本 | v1.0（2026-12-31，计划，待评审） |
| 当前状态 | 未开始实施；已核对仓库现状，硬阻塞与语义偏差已定位 |
| 适用分支 | `dev` |
| 关联规则 | [AGENTS.md](../../AGENTS.md)、[project-basics](../agent-guides/project-basics.md)、[testing-and-lifecycle](../agent-guides/testing-and-lifecycle.md) |

## 0. 待决策事项（实施前需确认）

| 编号 | 问题 | 选项 | 建议默认 |
| --- | --- | --- | --- |
| D1 | 首版分发形态 | tar.gz 自包含包 / AppImage / .deb / Flatpak | tar.gz 自包含包（与 Windows 发布布局同构，单一产物可直接运行） |
| D2 | 凭据与归档密码的 Linux 加密方案 | libsecret（Secret Service）/ 本地 AES-GCM 密钥文件（chmod 600）/ 明文降级 | 本地 AES-GCM 密钥文件；不引入 D-Bus 与 libsecret 运行时依赖 |
| D3 | 插件 Web UI（WebView2）在 Linux 上 | 接入 WebKitGTK / 明确降级为不支持 | 先降级占位，Phase 1 末再评估 WebKitGTK |
| D4 | 音效预览后端 | OpenAL 等托管绑定 / 外部播放器进程 / 禁用 | **已改为** NAudio 3 拆分包 + `NAudio.Alsa`（Linux 用 ALSA，P/Invoke 系统 libasound，不引入新的原生依赖与绑定；2026-12-31 落地，见 L-43） |
| D5 | HellForge 集成在 Linux 上 | 隐藏并返回不支持 / 经 Proton 调起 `HellForge.exe` | 首版隐藏并返回不支持；经 Proton 调起作为后续独立评估 |
| D6 | Linux 上 CPU 核心调度、Steam 只读采集（插件 `steam` 权限） | 隐藏并返回不支持 / 实现 Linux 等价物 | 首版隐藏并返回不支持：Steam 采集是 Linux 原生宿主无法加载 Windows `steam_api64.dll` 的硬限制；CPU 调度在 Proton 下针对 Wine 进程树另需验证 |
| D7 | 是否同时支持 Linux 上运行测试的 CI 门禁 | 强制门禁 / 观察期只告警 | 观察期只跑 Linux 构建 + 平台无关测试，稳定后转强制 |

未确认的决策项在对应任务里以“默认建议”形式写入，评审时逐项勾掉。

---

## 1. 目标与范围

### 1.1 目标

让 `HD2Mimnt.UI`（及同仓库的 Cli / Worker / PluginHost / Agent）能在 Linux x64 桌面上：

1. 正常构建、启动、显示主窗口，退出后不残留子进程。
2. 核心流程可用：Steam 游戏目录检测、模组库导入与浏览器下载移交、模组部署（复制 / 符号链接 / 硬链接及增量判定）、配置切换、模组库搜索与缩略图、插件安装与启动（bubblewrap 可用时隔离，不可用时按既有规则降级并提示）、插件管理、CLI 与 MCP Agent。
3. 平台缺失的能力（Web UI、CPU 调度、HellForge、Steam 采集）在 Linux 上以明确的“当前平台不支持”呈现，不静默失败或崩溃（音频预览经 L-43 已支持 Linux 输出；自动更新后续已对齐 Windows，见 L-25 实施记录）。
4. **默认按 Steam Play（Proton）运行 Windows 版游戏**：所有与游戏相关的路径、进程、配置都按 Proton 场景设计和验收（详见 2.6），不假设存在原生 Linux 版《绝地潜兵 2》。

### 1.2 非目标

- macOS 支持（只保留 `IsWindows` 之外不新增 `IsMacOS` 分支）。
- 不修改游戏本体、不绕过反作弊、不评估任何具体 Proton 版本的兼容性（用户环境默认 Steam Play 已开启）。
- 不改变 Windows 既有行为；“Windows 回归为零”是每个 Phase 的退出条件。
- 首版不追求 Wayland 全部特性（透明背景、分数缩放尽量降级友好即可）。

### 1.3 完成定义

- `dotnet build HD2Mimnt.slnx -r linux-x64`（或等价参数）在 Linux 与 Windows 上都不产生平台警告。
- Linux x64 自包含包在干净用户目录下可启动并跑通第 6 节手动验收清单。
- Windows 既有测试与发布流程不变。

---

## 2. 现状核对（2026-12-31）

### 2.1 已有的跨平台基础（可直接沿用）

| 模块 | 位置 | 现状 |
| --- | --- | --- |
| 插件沙箱 | `HD2Mimnt.Application/Services/Plugins/Sandbox/PluginSandbox.cs`、`LinuxBubblewrapSandbox.cs` | 已按平台分派：Windows AppContainer + Job，Linux bubblewrap；`bwrap` 缺失时返回未隔离状态与原因并降级 |
| 插件宿主 IPC | `PluginHostPipeServer.cs`、`HD2Mimnt.PluginHost/IPC/PluginHostPipeClient.cs` | 已有 Unix domain socket 分支（`ipcDirectory` 下 `*.sock`） |
| 宿主环境变量 | `PluginHostManager.cs`（约 183 行） | Linux 已设置 `HOME`/`TMPDIR` 指向插件私有目录 |
| 外观降级 | `GlassMaterialService.cs`、`LiveBackdropService.cs` | `IsLiveBackdropSupported => OperatingSystem.IsWindows()`，非 Windows 走静态降级 |
| 系统语言 | `Infrastructure/Localization/SystemLanguageProvider.cs` | 已有非 Windows 分支 |
| 浏览器下载目录 | `Infrastructure/BrowserDownloadsDirectory.cs` | 已有非 Windows 分支（`~/Downloads`） |
| 符号链接部署 | `SymbolicLinkDeploymentMethod.cs` | 仅 Windows 检查管理员权限；Linux 无需提示 |
| 数据目录 | `Core/RuntimeDataPaths.cs` | 使用 `SpecialFolder.LocalApplicationData`，Linux 落到 `~/.local/share/HD2Mimnt` |
| 路径比较 | `PluginService.cs`（约 1060 行） | 已有按平台选择 `StringComparer` 的先例，可抽公共比较器 |

### 2.2 运行时硬阻塞（Linux 上直接抛 `PlatformNotSupportedException` 或功能不可用）

| 编号 | 位置 | 现状 | Linux 后果 |
| --- | --- | --- | --- |
| B1 | `Infrastructure/Repositories/PlatformCredentialStore.cs`、`Infrastructure/Archive/ArchivePasswordProtection.cs` | 仅 DPAPI；非 Windows 显式抛异常 | 账号登录、API Key、AI 提供方密钥、归档密码均不可用 |
| B2 | `Application/Services/Mods/ThumbnailService.cs`、`Application/Services/Tools/TextureThumbnailService.cs` | `System.Drawing`（Bitmap/Graphics/PNG 编码）；`System.Drawing.Common` 仅支持 Windows | 模组缩略图、贴图缩略图生成抛异常 |
| B3 | `UI/Services/AppFontService.cs`（`InstalledFontCollection`） | GDI+ 枚举系统字体 | 字体列表为空（已有 try/catch 回退），用户无法从列表选择系统字体 |
| B4 | `Infrastructure/AudioPreview/AudioPlaybackEngine.cs` | 仅 `WasapiOut` / `WaveOutEvent` | 音效预览不可用（需确认失败路径是否优雅） |
| B5 | `UI/Controls/PluginWebView2Control.cs`、`UI/Views/PluginPageView.axaml`、`UI.csproj` | WebView2 为 Windows 专有；`WebView2Loader.dll` 被复制进发布目录 | 插件 Web UI 页无法显示（非 Windows 走 `base.CreateNativeControlCore`，行为未定义） |
| B6 | `Infrastructure/Archive/SevenZipArchiveWriter.cs` | 硬编码 `Tools/7zip/7za.exe` | 模组创建导出 7z 失败（“SevenZipMissing”） |
| B7 | `Infrastructure/Interop/ProcessNativeApi.cs`、`CpuSetNativeApi.cs`、`Win32ProcessSchedulingNativeApi.cs`、`Infrastructure/Scheduling/Win32CpuTopologyProvider.cs`、`UI/Services/PreviewMemoryReclaimer.cs`、`Cli/DetachedProcess.cs` | `kernel32` P/Invoke 与注册表读 CPU 名 | 进程定位、CPU 调度、工作集回收、CLI 分离启动均在 Linux 失效或抛异常 |
| B8 | `Core/IO/FileIdentity.cs`（`IsSameFile` 非 Windows 返回 `false`）；`HardLinkDeploymentMethod.cs` 用 `Path.GetPathRoot` 判同卷 | 增量判定失效；Linux 根路径恒为 `/`，跨挂载点硬链接无法识别 | 硬链接部署每次判为不同文件，重复写入/删除；跨分区时行为不确定 |

### 2.3 构建与发布阻塞（不改则无法产出 Linux 包）

| 编号 | 位置 | 现状 |
| --- | --- | --- |
| P0-1 | `Directory.Build.props` | 全局注入 `SupportedOSPlatformAttribute("windows")`，同时所有项目按 Windows 平台分析 |
| P0-2 | `HD2Mimnt.UI/Agent/Cli/PluginHost/Worker` 五个 csproj | `<RuntimeIdentifier>win-x64</RuntimeIdentifier>` 写死；UI 另有 `ApplicationIcon`、`ApplicationManifest`；UI 引用 `Microsoft.Web.WebView2` 与 `WebView2Loader.dll` |
| P0-3 | `HD2Mimnt.Infrastructure/HD2Mimnt.Infrastructure.csproj` | `Content Include="Tools\7zip\**"` 打包 `7za.exe`；引用 `System.Drawing.Common`、`System.Security.Cryptography.ProtectedData` |
| P0-4 | 入口文件名硬编码 | `PluginHostManager.cs:94`（`HD2Mimnt.PluginHost.exe`）、`PreviewWorkerSession.cs:53` 与 `WorkerHostManager.cs:37`（`HD2Mimnt.Worker.exe`）、`McpServerHost.cs:19`（`HD2Mimnt.Cli.exe`）、`AgentLauncher.cs` 多处（`HD2Mimnt.UI.exe`/`Agent.exe`） |
| P0-5 | `Application/Services/Tools/AppUpdateService.cs` | `AssetNameTemplate` / `SelfContainedAssetNameTemplate` 写死 `win-x64`；`MainExecutableName = "HD2Mimnt.UI.exe"`；`LaunchPendingInstaller` 依赖 `powershell.exe` 与 `apply-update.ps1` |
| P0-6 | `.github/workflows/release.yml`、`dev-release.yml`、`scripts/organize-selfcontained-publish.ps1` | `runs-on: windows-latest`；发布目录与校验硬编码 `win-x64`、`.exe`、五个入口 |
| P0-7 | `UI/Program.cs`（`X_OK` 无关）与 `UI/Services/BrowserProtocolHost.cs`、`UI/Services/WebsiteDownloadLauncher.cs` | 启动时注册 `nxm://` 协议（只写 `HKCU\Software\Classes`）；互斥体名带 `Local\` 前缀；启动失败提示文案提及“注册表写入权限” |

### 2.4 功能语义偏差（能启动但行为不对）

| 编号 | 位置 | 现状与 Linux 差异 |
| --- | --- | --- |
| S1 | `Application/Services/Game/GameDetectionService.cs` | Steam 定位仅注册表 + `C:\Program Files` + `Environment.GetLogicalDrives()` 盘符扫描；Linux 需 `~/.steam/steam`、`~/.local/share/Steam`、Snap 版 `~/snap/steam/common/.local/share/Steam`（Ubuntu 26.04.1 LTS 实测）、Flatpak 路径与挂载点扫描 |
| S2 | `Application/Services/Plugins/Sandbox/SteamAccessResolver.cs` | `Replace('/', '\\')` 归一化、客户端白名单全是 `.exe/.dll`、`FindSteamDirectory` 只认 `steam.exe`、`FallbackRoots` 写死 `C:/D:/G:`、Arrowhead 配置只读 Windows `AppData` |
| S3 | `UI/Program.cs`、`UI/Services/BrowserProtocolHost.cs`、`UI/Services/WebsiteDownloadLauncher.cs` | 见 P0-7；Linux 需 `.desktop` + `xdg-mime` 注册 `nxm` 协议，互斥改用无前缀名称或文件锁，错误文案需按平台 |
| S4 | `UI/Services/AppFontService.cs` | 默认字体链 `Segoe UI Variable, Segoe UI, Microsoft YaHei UI` 在 Linux 不存在，需补 `Noto Sans CJK SC` / 系统字体回退 |
| S5 | 路径与文件名比较 | 多处 `StringComparer.OrdinalIgnoreCase` 用于文件名集合/路径；Linux 区分大小写，需逐项判定 |
| S6 | `Application/Services/HellForge/*` | 依赖 `HellForge.Cli.exe` / `HellForge.exe` / `HellForge.Launcher.exe`；`HellForgeSessionService.cs:326` 已对非 Windows 报 `UnsupportedPlatform` |
| S7 | `Infrastructure/Scheduling/GameProcessLocator.cs`、`ICpuTopologyProvider` | 只按 Windows 映像路径匹配 `helldivers2.exe`；Proton 下进程是 Wine 进程树（见 2.6），`/proc/<pid>/exe` 指向 wine 预加载器，不能照搬 Windows 路径校验 |
| S8 | `UI/Views/DirectDownloadView.axaml.cs:29`、`UI/Views/HellForgeView.axaml.cs:106` | 用 `explorer.exe` 打开目录，Linux 无此程序，需改为 `xdg-open` |

### 2.5 测试与守卫

- `tests/` 中 13 个文件含 `OperatingSystem.IsWindows` / `Registry` / `SupportedOSPlatform` 判断；`Win32CpuTopologyProvider`、`WindowsAppContainerSandbox`、`HardLinkDeploymentMethod` 等测试依赖 Windows。
- `tests/HD2Mimnt.Tests/Architecture/` 已有分层守卫，可扩展用于禁止新增裸平台调用。
- 现有 CI 只在 `windows-latest` 运行，Linux 构建与测试无覆盖。

### 2.6 Proton 运行模型前提（Linux 默认场景）

Linux 下游戏由 Steam 通过 Steam Play（Proton）运行 Windows 版《绝地潜兵 2》，因此：

| 事项 | 约定 | 影响 |
| --- | --- | --- |
| 游戏安装目录 | Linux 文件系统中的 `steamapps/common/Helldivers 2`（与 Windows 布局一致，含 `bin/helldivers2.exe`、`data/`、`tools/`） | 部署目标、加载器识别、游戏有效性校验（`GameInstallationPaths` 检查 `bin/helldivers2.exe`）**不需要改路径语义** |
| Steam 安装与库路径 | 发行方式不同路径不同，**Ubuntu 26.04.1 LTS 桌面实测两种布局**：Snap 版 Steam 根为 `/home/<USERNAME>/snap/steam/common/.local/share/Steam`，游戏位于 `/home/<USERNAME>/snap/steam/common/.local/share/Steam/steamapps/common/Helldivers 2/`；非 Snap 版（官方 deb/tarball）根为 `/home/<USERNAME>/.local/share/Steam`，游戏位于 `/home/<USERNAME>/.local/share/Steam/steamapps/common/Helldivers 2`；`~/.steam/steam`（兼容链接）与 Flatpak `~/.var/app/com.valvesoftware.Steam/.local/share/Steam` 仍列入候选 | L-21 候选 Steam 根必须同时包含 `~/snap/steam/common/.local/share/Steam` 与 `~/.local/share/Steam`；`libraryfolders.vdf`、`compatdata/553850/pfx` 按各自 Steam 根拼接（Snap 版前缀位置待 L-21 实机核对）；不要假设 `~/.steam/steam` 一定存在 |
| Proton 前缀 | `steamapps/compatdata/553850/pfx/`（553850 为 HD2 的 Steam AppID）；Windows 盘符映射为 `pfx/drive_c`、`pfx/drive_d`…，游戏目录以 `Z:` 盘符映射（如 `Z:\home\<user>\.steam\steam\steamapps\common\Helldivers 2`） | 需要按前缀定位 Windows 风格路径的场景：`%APPDATA%`（`drive_c/users/steamuser/AppData/Roaming`）、注册表（`user.reg`/`system.reg` 文本文件，不是 Windows 注册表 API）、Wine 的 `WINEDLLOVERRIDES` 等 |
| 游戏用户配置 | `drive_c/users/steamuser/AppData/Roaming/Arrowhead/Helldivers2`（Windows 上是 `%APPDATA%\Arrowhead\Helldivers2`） | `SteamAccessResolver` 的 `configDirectory` 默认值仅 Windows 计算，Linux 需按前缀或明确不支持；当前仓库**没有**其他直接读写 Arrowhead 配置的代码 |
| 游戏进程 | Wine 进程树：`pressure-vessel`/`steam` 启动 `proton` → `wine-preloader`/`wine` → `helldivers2.exe`（`/proc/<pid>/comm` 为 `helldivers2.exe` 或截断名，`/proc/<pid>/exe` 指向 wine 预加载器，`/proc/<pid>/cmdline` 含 `Z:\...\bin\helldivers2.exe` 风格的 Windows 路径），另有 `wineserver`、`services.exe`、`winedevice.exe` 等辅助进程 | `GameProcessLocator`（`Process.GetProcessesByName` + `/proc/<pid>/exe` 映射）在 Linux 不成立，需按 `/proc/*/comm` + `cmdline` 校验；CPU 调度、进程结束/重启检测都依赖此识别 |
| Steam 启动 | `Process.Start("steam://rungameid/553850", UseShellExecute=true)` 在 Linux 经 `xdg-open` 交由 Steam 处理；需 Steam 已运行且 Steam Play 已开启 | 启动链路可用，无需改代码；错误提示需按平台措辞 |
| 加载器与补丁 | 加载器（Lua 加载器、MDL3 等）是游戏内 Windows DLL，由游戏在 Wine 下加载 | 本仓库只负责放置文件与清理，部署逻辑不变；Proton 下加载器是否真正生效须实机验证（可列入手动验收，但不能作为代码验收断言） |
| Steam 采集权限（插件） | 插件宿主是 Linux 原生 .NET 进程，无法加载 Windows PE 的 `steam_api64.dll` | 明确不支持（见 L-23），不是待实现功能 |
| 外置盘/文件系统 | Steam 库可位于 NTFS/exFAT 外置盘或 Steam Deck 存储；NTFS/exFAT 不支持符号链接/硬链接或权限语义不同 | 硬链接/符号链接兼容性检查按文件系统实际能力探测，失败时回退复制；大小写敏感差异按 S5 处理 |
| 反作弊与游戏可启动性 | 由用户环境与游戏本身决定，不在本仓库范围内 | 不承诺任何 Proton 版本；文档注明“依赖 Steam Play 与游戏自身在 Proton 下的可运行性” |

---

## 3. 方案设计

### 3.1 原则

1. **平台判定集中化**：新代码不散落 `OperatingSystem.IsWindows()`；按端口划分（见 3.2），平台相关实现放 `Infrastructure/Ports` 或 `Infrastructure/Platforms`，纯逻辑留 `Core/Platforms`（与现有架构约定一致）。
2. **降级显式**：不可用能力返回结构化原因并写入界面/日志，不 `catch { return; }`。
3. **Windows 行为零变化**：所有平台分支默认走原 Windows 路径；每个 Phase 结束跑 Windows 全量构建与既有稳定测试。
4. **小步可回退**：每项任务独立提交（Conventional Commits，如 `feat(platform): ...` / `refactor(platform): ...`），不做大爆炸式重写。

### 3.2 需要新增或补齐的端口

| 端口 | 位置建议 | 职责 | 实现 |
| --- | --- | --- | --- |
| `IPlatformCredentialStore`（已存在） | `Core/Interfaces` | 凭据读写 | 新增 `LinuxProtectedCredentialStore`（AES-GCM + 本地密钥文件）或由 `PlatformCredentialStore` 内部分派 |
| `IArchivePasswordProtector`（已存在，`PortAdapters.cs`） | `Core/Interfaces/IInfrastructurePorts.cs` | 归档密码保护 | 移除 DPAPI 强绑定，改为按平台实现 |
| `IExecutablePathResolver`（新增） | `Core/Platforms` | 把入口名映射为 `name` / `name.exe`；提供发布目录下子进程路径 | 一处实现，替换 5 处硬编码 |
| `IFileIdentity`（扩展现有 `FileIdentity`） | `Core/IO` | `IsSameFile` 的 Linux 实现（`statx`）与同卷判断 | Linux 分支 |
| `ICpuTopologyProvider`（已存在） | `Core/Interfaces` | 拓扑读取 | 新增 `LinuxCpuTopologyProvider`（`/proc/cpuinfo`、`/sys/devices/system/cpu`） |
| `IProcessSchedulingService` / `IGameProcessLocator`（已存在） | `Core/Interfaces` | 调度：Linux 返回“不支持”；进程定位：Linux 走 `/proc`（Wine 进程模型）或返回不存在 | `UnsupportedProcessSchedulingService`；`LinuxProtonProcessLocator`（Phase 2，按实测进程模型实现） |
| IAudioOutput（未新增；由 NAudio 的 `IWavePlayer` 承担） | `Infrastructure/AudioPreview` | 播放后端 | 按 `HD2TargetOs` 条件引用 NAudio 3 平台包：Windows Wasapi+WinMM、Linux Alsa（L-43） |
| `IUrlProtocolRegistrar`（新增） | `Core/Platforms` | `nxm://` 协议注册与错误文案 | Windows 注册表 / Linux `.desktop` + `xdg-mime` |

### 3.3 构建条件化方案

- 在 `Directory.Build.props` 增加统一属性：`HD2TargetOs`（默认由 `$(RuntimeIdentifier)` 前缀推导，缺省 `windows`），并据此生成 `SupportedOSPlatformAttribute`（`windows` 或 `linux`）；各项目不再各自声明。
- 五个可执行工程的 `RuntimeIdentifier` 改为 `Condition="'$(RuntimeIdentifier)' == ''"`，取值 `HD2RuntimeIdentifier`（缺省 `win-x64`，由 `HD2TargetOs` 推导）；Linux 构建传 `-p:HD2RuntimeIdentifier=linux-x64`（不流入库项目），`-p:RuntimeIdentifier=linux-x64` 或 `-r` 亦可用，但全局属性会流入所有项目导致 `bin/obj` 路径错位（文件内有既有注释说明）。
- `UI.csproj` 的 `WebView2Loader.dll` 内容项、`ApplicationIcon`、`ApplicationManifest` 已按 `Windows` 条件化（L-03）；WebView2 托管 `PackageReference`/`Reference` 与 `PluginWebView2Control` 等源码隔离一起并入 L-15，避免在实现 Web UI 占位前破坏非 Windows 编译。
- `Infrastructure.csproj` 当前仅打包 `7za.exe`（Windows 条件），`License.txt`/`NOTICE.md` 始终包含；Linux 的 `7zz` 与 `Tools/7zip/{win,linux}` 目录拆分在 L-16 接入。`System.Drawing.Common`、`ProtectedData` 在对应替换完成后移除。
- 发布布局脚本：`scripts/organize-selfcontained-publish.ps1` 增加 `-RuntimeIdentifier` / `-Runtime` 参数，入口校验按平台切换 `.exe` 后缀与原生库名称；另提供 Linux shell 版本或确认 `pwsh` 可用（GitHub `ubuntu-latest` 预装）。

### 3.4 平台能力矩阵（写入界面/CLI 的统一口径）

| 能力 | Windows | Linux（首版） |
| --- | --- | --- |
| 模组库、导入、部署（复制/符号链接/硬链接） | 支持 | 支持（硬链接依赖 `statx` 与 mount 判定） |
| 模组缩略图 / 贴图缩略图 | 支持 | 支持（SkiaSharp） |
| 插件安装、启动、管理 | 支持 | 支持；沙箱依赖 `bwrap`，缺失时降级并提示 |
| 插件 Web UI | 支持 | 不支持（占位 + 原因，D3） |
| 音效预览 | 支持 | 支持（L-43：NAudio.Alsa `AlsaOut`；依赖系统 `libasound2t64`/`libasound2`，缺库或无设备时播放失败并给出原因） |
| 游戏检测（Steam 库 / Proton 前缀） | 支持 | 支持（Steam 库与 `compatdata/553850` 探测） |
| 游戏进程识别（启动状态/运行中） | 支持 | 支持（按 Wine/Proton 进程树识别；否则显示不可用） |
| CPU 核心调度 | 支持 | 不支持（隐藏，D6；Proton 下进程模型与原子性需另行研究） |
| HellForge 集成 | 支持 | 不支持（隐藏，D5；可选后续经 Proton 调起 `HellForge.exe`） |
| Steam 采集权限（插件 `steam`） | 支持 | 不支持（Linux 原生宿主无法加载 Windows `steam_api64.dll`，见 2.6） |
| 自动更新 | 支持（PowerShell 脚本 + zip） | 支持（POSIX sh 脚本 + tar.gz，2027-01-02 对齐） |
| `nxm://` 协议注册 | 注册表 | `.desktop` + `xdg-mime` |

---

## 4. 分阶段实施

### Phase 0 — 基线、构建条件化与探针

**目标**：在 Linux 上能构建出 `HD2Mimnt.UI` 并启动到“平台缺失能力占位”状态；Windows 行为不变。

| ID | 任务 | 涉及文件 | 验收 |
| --- | --- | --- | --- |
| ✅ L-01 | 统一目标平台属性 `HD2TargetOs`，替换全局 `SupportedOSPlatform("windows")` 注入 | `Directory.Build.props` | `dotnet build -r linux-x64` 与默认 Windows 构建均无新增警告；`SupportedOSPlatform` 随目标平台变化 |
| ✅ L-02 | 五个可执行工程 RID 条件化，保留本地默认 `win-x64` | `UI/Agent/Cli/PluginHost/Worker` csproj | 不传参数时产物与现状完全一致；传 `linux-x64` 时产出无 `.exe` 后缀的入口 |
| ✅ L-03 | WebView2、图标、清单、7zip 内容项条件化（托管包引用与源码隔离并入 L-15） | `UI.csproj`、`Infrastructure.csproj` | Linux 产物不含 `WebView2Loader.dll`、`app.ico` 不参与编译；Windows 产物与现状一致 |
| ✅ L-04 | 新增 `ExecutablePathResolver`（`Core/Platforms`），替换 5 类入口的 `.exe` 硬编码（含 UI 的 Agent 定位、CLI 的 UI 定位与 Usage 文案） | `PluginHostManager.cs`、`PreviewWorkerSession.cs`、`WorkerHostManager.cs`、`McpServerHost.cs`、`AgentLauncher.cs`、`ModManagementRegistration.cs`、`MainWindowViewModel.cs`、`Program.cs`×3、`McpCommandRunner.cs` | Linux 上插件宿主/Worker/Cli/Agent 能被拉起；新增单元测试覆盖两平台映射 |
| ✅ L-05 | `Program.cs` 启动路径平台化：协议注册错误文案按平台区分、不再假定注册表；`WebsiteDownloadLauncher` 注明非 Windows 暂不注册 | `UI/Program.cs`、`WebsiteDownloadLauncher.cs` | Linux 启动不因注册协议失败而报“注册表权限”；`.desktop` 注册由 L-20 实现 |
| ✅ L-06 | Linux 构建流水线（仅构建，不发布）：新增 `.github/workflows/linux-build.yml`，`ubuntu-latest` 上以 `HD2RuntimeIdentifier=linux-x64` 构建 UI 工程 | `.github/workflows/linux-build.yml` | PR 上 Linux 构建为绿；不阻塞现有 Windows 发布 |
| ✅ L-07 | 运行期探针：启动日志记录 OS、插件沙箱状态、`bwrap`、系统字体数、7z 工具是否就绪（`RuntimeCapabilityProbe`） | `UI/Services/RuntimeCapabilityProbe.cs`、`App.DesktopStartup.cs`、`Core/Platforms/SevenZipToolLocator.cs`、`PluginSandbox.cs` | 日志可见各能力状态，便于后续验收 |
| ✅ L-08 | `PreviewMemoryReclaimer` 去掉非 Windows 的 `kernel32` 调用；`GameProcessLocator` 非 Windows 返回 null；`Win32ProcessSchedulingNativeApi` 非 Windows 入口安全返回失败/空操作 | `PreviewMemoryReclaimer.cs`、`GameProcessLocator.cs`、`Win32ProcessSchedulingNativeApi.cs` | Linux 关闭模型预览/轮询进程不再抛 `DllNotFoundException` |

**退出标准**：Linux 上 `HD2Mimnt.UI` 能启动到主窗口（即使部分功能占位/提示），退出无残留进程；Windows 全量构建通过。

### Phase 1 — 消除运行时硬阻塞

**目标**：B1–B8 全部有 Linux 归宿（可用或显式不支持）。

| ID | 任务 | 涉及文件 | 验收 |
| --- | --- | --- | --- |
| ✅ L-10 | 凭据存储（B1）：`PlatformCredentialStore` 改注入 `ISecretProtector`；新增 `Security/` 平台保护（Windows DPAPI / Linux AES-256-GCM + 0600 主密钥文件，尊重 `XDG_DATA_HOME`） | `Security/ISecretProtector.cs`、`AesGcmSecretProtector.cs`、`WindowsDpapiSecretProtector.cs`、`SecretProtector.cs`、`PlatformCredentialStore.cs` | Linux 上保存/读取/删除成功；密文损坏或为 Windows DPAPI 旧值时抛含重新登录指引的 `CryptographicException`（不崩溃）；新增 `SecretProtectorTests` |
| ✅ L-11 | 归档密码（B1）：`ArchivePasswordProtection` 走同一 `ISecretProtector`；`DpapiArchivePasswordProtector` 更名 `ArchivePasswordProtector` | `ArchivePasswordProtection.cs`、`PortAdapters.cs`、`PortRegistration.cs` | 创建/解压带密码归档在 Linux 可用；Windows 历史 DPAPI 密文保持可读；无密码路径不受影响 |
| ✅ L-12 | 缩略图（B2）：用 SkiaSharp 重写 `ThumbnailService` 缩放合成与 PNG 编码、`TextureThumbnailService.EncodePng`；`Application` 引用 SkiaSharp（Linux 原生资产条件引入），移除运行时 GDI+ 引用 | `ThumbnailService.cs`、`TextureThumbnailService.cs`、`Application.csproj`、`Infrastructure.csproj`、`Directory.Packages.props` | 宽高比/像素/透明通道经 `ThumbnailServiceTests` 校验；Windows 与 Linux 同一实现；测试工程显式保留 `System.Drawing.Common` 生成样本 |
| ✅ L-13 | 字体（B3）：`GetInstalledFontFamilies` 改用 Avalonia `FontManager.Current.SystemFonts`，失败/为空回退 SkiaSharp `SKFontManager`；默认字体链补 Noto/Source Han/文泉驿/DejaVu 回退 | `AppFontService.cs`、`Styles/AppResources.axaml`、`Styles/Skins/OreSkin.axaml` | 字体下拉有值（无 GDI+）；Windows 仍优先 Segoe UI，Linux 中文可回退渲染 |
| ✅ L-14 | 音频（B4，按 D4 默认）：`IAudioPlaybackEngine` 增加 `IsSupported`（`AudioPlaybackEngine` 按 `OperatingSystem.IsWindows()`，可传 `isWindows` 便于测试；非 Windows `PlayAsync` 在读取媒体前返回明确失败，不调用 WASAPI/WaveOut）；`RemoteAudioPlaybackEngine` 同平台判断；`AudioPreviewViewModel` 打开预览与点击播放前在 `IsSupported == false` 时直接显示 `AudioPreview.PlatformUnsupported`，不发播放请求 | `Core/AudioPreview/AudioPreview.cs`、`AudioPlaybackEngine.cs`、`RemoteAudioPlaybackEngine.cs`、`AudioPreviewViewModel.cs`、三语 resx | 单测 `Engine_UnsupportedPlatform_ReportsPlatformErrorWithoutTouchingMedia` 与 UI 测试 `AudioPreview_UnsupportedPlatformShowsReasonAndSkipsPlayback` 通过；Windows 播放路径不变；未实现 OpenAL（若以后需要另开任务；2026-12-31 已由 L-43 扩展为 Windows/Linux 双平台输出，保留原不支持分支给其他平台） |
| ✅ L-15 | Web UI（B5，按 D3 默认）：UI 项目仅在 `HD2TargetOs == windows` 定义 `HD2_WEBVIEW2` 并引入 `Microsoft.Web.WebView2`/`Microsoft.Web.WebView2.Core`；`PluginWebView2Control.cs`、`PluginWebView2Environment.cs` 用 `#if HD2_WEBVIEW2` 包裹，非 Windows 提供占位实现（普通 `Control`，`Configure`/`Reload` 报 `PluginWebView.PlatformUnsupported`，不引用 `CoreWebView2`）；`PluginUiSurfaceViewModel` 在非 Windows 的网页页面初始显示占位说明，`PluginPageView` 隐藏“重新加载”按钮 | `HD2Mimnt.UI.csproj`、`PluginWebView2Control.cs`、`PluginWebView2Environment.cs`、`PluginUiSurfaceViewModel.cs`、`PluginPageView.axaml`、三语 resx | Linux 构建 0 错误且产物不含 `Microsoft.Web.WebView2.Core.dll`/`WebView2Loader.dll`；Windows 构建 0 错误，插件 Web UI/声明式页面既有测试通过；WebKitGTK 接入另开任务 |
| ✅ L-16 | 7z（B6）：随包 `7za.exe`（Windows）之外加入 Linux x64 `7zz` 26.04（`Tools/7zip/7zz`，git 索引 100755）；按 `HD2TargetOs` 仅复制对应平台二进制与许可证（`License.txt` / `License.linux.txt`）；`SevenZipToolLocator` 新增 `Find`（Linux 缺失时回退 `PATH` 的 `7zz`/`7z`，Windows 不查 PATH）、`FindOnPath`、`EnsureExecutable`（补执行位）；`SevenZipArchiveWriter`、`RuntimeCapabilityProbe` 改走 `Find`；`Creator.SevenZipMissing` 三语文案补 Linux 安装提示 | `Tools/7zip/7zz`、`License.linux.txt`、`Tools/7zip/NOTICE.md`、`Infrastructure.csproj`、`SevenZipToolLocator.cs`、`SevenZipArchiveWriter.cs`、`RuntimeCapabilityProbe.cs`、`docs/references/licenses/7zip.LICENSE.txt`、`7zip.NOTICE.md` | Windows 构建 0 错误；定位器/探测/架构测试 29 通过；Ubuntu 26.04.1 虚拟机实测 `7zz i` 与 `a -t7z` 创建并列出归档成功；linux-x64 输出含 `Tools/7zip/{7zz,License.linux.txt,NOTICE.md}` 且不含 `7za.exe` |
| ✅ L-17 | 文件身份（B8）：`FileIdentity.IsSameFile` 增加 Linux `statx` 实现（显式布局 256 字节结构：`LinkCount` 偏移 16、`Inode` 32、`DeviceMajor/Minor` 136/140；设备号合成 `major<<32|minor`，要求设备+iNode 相同且目标链接数 ≥2）；新增 `FileIdentity.IsSameVolume`（Windows 按盘符根、Linux 按 `statx` 设备号，目标不存在时沿祖先取最近存在节点）；`HardLinkDeploymentMethod` 两处同卷判断改走 `IsSameVolume` | `Core/IO/FileIdentity.cs`、`HardLinkDeploymentMethod.cs` | Windows 构建 0 错误，`FileIdentityTests`/`HardLinkDeploymentMethodTests`/`Architecture` 28 通过；Ubuntu 26.04.1 虚拟机探针实测硬链接判定、副本拒绝、缺失子路径同卷、`/proc` 跨卷全部 PASS |
| ✅ L-18 | 分离进程（B7）：`DetachedProcess.Start` 按平台分派，Windows 保持 `CreateProcessW(bInheritHandles=false)`；Linux 经 `/bin/sh -c` 将 0/1/2 重定向 `/dev/null` 并 `exec setsid -f -- "$@"` 脱离会话（无 `setsid` 时仅重定向后 `exec`）；参数由 `SplitArguments` 拆分后经 `"$@"` 传递 | `Cli/DetachedProcess.cs` | `DetachedProcessTests`（4）与 `Architecture` 合跑 17 通过；Ubuntu 26.04.1 虚拟机实测管道命令替换中父进程约 0.7s 返回（未被子进程持有写端）、父退出后子进程存活并写入标记文件、测试进程已清理 |
| ✅ L-19 | CPU 拓扑与进程调度（B7，D6）：新增 `UnsupportedCpuTopologyProvider` 返回 `CpuTopology.CreateUnsupported("platform unsupported")`；UI/Agent 的 DI 按平台选择拓扑提供器（非 Windows 注册不支持实现），`Win32CpuTopologyProvider` 也加 `OperatingSystem.IsWindows()` 守卫；`GameCpuSchedulingService` 走既有拓扑不支持分支返回 `Unsupported` 且不调用控制器；设置页 `CpuSchedulingItem` 由 `IsCpuSchedulingSupported` 隐藏，`CpuScheduling.Support.PlatformUnsupported` 三语兜底；`GameProcessLocator` 注释指向 L-29 | `Core/Entities/CpuScheduling.cs`、`Infrastructure/Scheduling/UnsupportedCpuTopologyProvider.cs`、`Win32CpuTopologyProvider.cs`、`RuntimeFeatureRegistration.cs`、`AgentHost.cs`、`SettingsViewModel.GameScheduling.cs`、`SettingsView.axaml`、三语 resx | Windows 构建 0 错误；`UnsupportedCpuTopologyProviderTests`（4）与架构测试通过；`GameCpuSchedulingServiceTests` 回归通过；Linux 目标构建 0 错误 |
| ✅ L-20 | 单实例与协议（B7/S3）：`BrowserProtocolHost` 去掉 `Local\` 前缀按平台构造名称（或改用 Unix socket + 文件锁）；`WebsiteDownloadLauncher` 增加 `.desktop` 注册 | `BrowserProtocolHost.cs`、`WebsiteDownloadLauncher.cs`、`Program.cs` | Linux 二次启动能把 `nxm://` 链接转交主窗口；`BrowserProtocolHostTests` 在 Linux 通过 |

**退出标准**：B1–B8 在 Linux 上均可用或显式不支持；启动日志无 `DllNotFoundException`/`PlatformNotSupportedException`。

### Phase 2 — 功能语义平台化

**目标**：Linux 下核心业务路径（游戏检测、部署、插件、下载）语义正确。

| ID | 任务 | 涉及文件 | 验收 |
| --- | --- | --- | --- |
| ✅ L-21 | Steam 检测（S1）：新增 `Core/Platforms/LinuxSteamLocator`（纯函数：候选根 `~/.local/share/Steam`、`~/.steam/steam`、`~/.steam/root`、Snap 版 `~/snap/steam/common/.local/share/Steam`、Flatpak 版 `~/.var/app/com.valvesoftware.Steam/.local/share/Steam` 与 `$XDG_DATA_HOME/Steam`；`ParseLibraryFolders`；`GetLibraryGameDirectory`/`GetCompatDataDirectory`/`GetProtonPrefixDirectory`/`ResolveProtonPrefix`）；`GameDetectionService` 按平台生成候选，Linux 解析 `libraryfolders.vdf` 并扫描 `/mnt`、`/media`、`/run/media` 下 `SteamLibrary`/`Steam`（最多两层），`GameInfo` 新增 `SteamLibraryRoot` 与 `ProtonPrefixPath`，`compatdata/553850/pfx` 不存在时记录“需启用 Steam Play 并至少启动一次”提示；Windows 检测路径与顺序不变 | `Core/Platforms/LinuxSteamLocator.cs`、`GameDetectionService.cs` | `LinuxSteamLocatorTests`（8）、`GameDetectionServiceTests` 与架构测试共 49 通过；Windows 构建 0 错误；Ubuntu 26.04.1 LTS 虚拟机（dotnet SDK 10.0.116）实测探针：候选根含 `~/.local/share/Steam`，读取真实 `libraryfolders.vdf` 命中库，检测到 `steamapps/common/Helldivers 2`（bin/data/tools/helldivers2.exe 齐全），前缀路径 `compatdata/553850/pfx` 计算正确（该 VM 未生成前缀时返回 null）；Snap 路径该 VM 不存在属预期 |
| ✅ L-22 | 部署路径与大小写（S5）：扫描路径性 `OrdinalIgnoreCase`，抽 `PathComparer`；优先修部署/模组库/插件数据 | `Core/IO` 新比较器、`ModService*`、`Deployment*`、`PluginDataBroker.cs` 等 | Linux 同目录含大小写不同文件的模组导入/部署不互相覆盖；Windows 用例回归通过 |
| ✅ L-23 | Steam 采集（S2，D6）：Linux 下 `AllowSteamAccess` 探测返回不支持原因（原生 Linux 宿主无法加载 Windows `steam_api64.dll`，Proton 不改变这一点）；`SteamAccessResolver` 的路径归一与白名单按平台隔离，不让 Windows 假设泄漏到 Linux | `SteamAccessResolver.cs`、`PluginSandbox.cs`、插件权限页 | Linux 显示“当前平台不支持 Steam 采集权限”，Windows 行为不变 |
| ✅ L-24 | HellForge（S6，D5）：Linux 隐藏入口或返回“不支持”；`HellForgeSessionService` 现有 `UnsupportedPlatform` 文案接入 UI；D5 若选择经 Proton 调起 `HellForge.exe`，单独立项不在首版 | `HellForge*`、设置页/相关 ViewModel | Linux 无 HellForge 入口；CLI 对应命令返回明确错误 |
| ✅ L-25 | 自动更新（P0-5）：Linux 与 Windows 对齐——下载 `tar.gz` 解包、生成 POSIX `sh` 脚本 `apply-update.sh`、替换安装目录并自动重启；资产名按 `HD2TargetOs` 选择（Windows `zip` / Linux `tar.gz`） | `AppUpdateService.cs`、`AppUpdateConstants` | Linux 检查更新、自动下载替换与重启通过实机验证；Windows 更新路径不变 |
| ✅ L-26 | 字体与外观（S4）：默认字体链按平台；检查 `GlassMaterial`/`LiveBackdrop` 在 Linux 的窗口透明与降级 | `AppFontService.cs`、`GlassMaterialService.cs`、`LiveBackdropService.cs`、主题资源 | Linux 界面无缺字/方框；透明窗口不出现黑底伪影（或自动降级为实色） |
| ✅ L-27 | 路径与启动器复查：全仓 grep 反斜杠拼接与 `explorer.exe` 打开目录（`DirectDownloadView.axaml.cs:29`、`HellForgeView.axaml.cs:106`）；Linux 改 `xdg-open`；检查 `Path.GetTempPath` 下的子目录权限（bwrap 需要可读）与临时目录清理 | 上述视图、`Core/Platforms` 启动器辅助、全局 | 无硬编码反斜杠；Linux 打开下载目录/日志目录可用；bwrap 下插件可访问 IPC 与私有目录 |
| ✅ L-28 | Proton 前缀与 Windows 风格路径（2.6）：在 `Core/Platforms` 增加 Proton 路径解析纯函数（`GetCompatDataDir(steamLibraryRoot, appId)`、`GetPrefixDriveC`、`GetWindowsUserAppData`）；`SteamAccessResolver` 的 Arrowhead 配置与外部管理器迁移默认路径按 prefix 解析或改为提示用户手填；`compatdata` 不存在的场景给出“请在 Steam 中启用 Steam Play 并至少启动一次游戏”的提示 | `Core/Platforms/ProtonPaths.cs`、`SteamAccessResolver.cs`、`ManagerMigrationViewModel.cs`、`GameDetectionService.cs` | 单测覆盖 `pfx/drive_c/users/steamuser/AppData/Roaming` 拼接与无前缀时的提示；实机路径存在时结果正确 |
| ✅ L-29 | Proton/Wine 游戏进程识别（S7）：`GameProcessLocator` 增加 Linux 实现——按 `/proc/<pid>/comm`（`helldivers2.exe`）与 `/proc/<pid>/cmdline` 中的 Windows 路径校验，识别不到的进程树（`wineserver`/`services.exe`）不误判；游戏目录校验仍以 Linux 文件系统路径 `bin/helldivers2.exe` 为准 | `Infrastructure/Scheduling/GameProcessLocator.cs`、新 `ProtonGameProcessLocator`、`Core/Interfaces/IGameProcessLocator`、`RuntimeFeatureRegistration.cs` | 单测用伪造 `/proc` 样本验证；实机通过 Steam 启动游戏后能识别为运行中，退出后状态复位 |

**退出标准**：Linux 手动验收清单（第 6 节）核心项通过；Windows 全量回归通过。

### Phase 3 — 分发、测试与守门

| ID | 任务 | 涉及文件 | 验收 |
| --- | --- | --- | --- |
| ✅ L-30 | 发布布局脚本按 RID 参数化；Linux 自包含包 tar.gz 产出与布局校验 | `scripts/organize-selfcontained-publish.ps1`（或新增 `.sh`）、`release.yml`、`dev-release.yml` | 标签触发可产出 `HD2Mimnt-<ver>-linux-x64(-self-contained).tar.gz`；5 个入口无 `.exe` 校验通过 |
| ✅ L-31 | 打包 `.desktop`、图标（SVG/PNG 多尺寸）、`nxm://` MIME 声明 | 新 `packaging/linux/`、`scripts/` | 解压后执行安装脚本可出现在应用菜单；`xdg-open nxm://...` 能唤起应用 |
| ✅ L-32 | 测试平台化：`PlatformFactAttribute`（`tests/HD2Mimnt.TestSupport`）；Windows-only 用例打 `Platform=Windows` trait；Linux 作业运行平台无关测试 | `TestSupport`、受影响测试文件、CI workflow | Linux 作业绿（观察期允许已知失败列表）；Windows 测试数量不减 |
| ✅ L-33 | 架构守卫：`ArchitectureTests` 新增规则——`DllImport`、`Microsoft.Win32`、`Registry` 只能出现在带平台判定的类型/白名单中 | `tests/HD2Mimnt.Tests/Architecture/*` | 故意新增裸调用时测试失败 |
| ✅ L-34 | 文档：新增 `docs/agent-guides/platform-and-linux.md`（平台端口约定、易错点、验证命令），`docs/README.md` 与 `AGENTS.md` 索引登记；README 平台说明更新 | `docs/agent-guides/`、`docs/README.md`、`AGENTS.md`、`README.md` | 链接有效；新指南遵循现有写作格式 |

### Phase 4 — 实机验收与收尾

| ID | 任务 | 验收 |
| --- | --- | --- |
| ◐ L-40 | 实机矩阵验证：Ubuntu 24.04（X11 与 Wayland 各一次）、Steam Deck / Bazzite（可选） | 第 6 节清单逐项记录结果与日志 |
| ✅ L-41 | 修复验收发现的问题并补回归测试 | 修复项均有测试或明确的“平台限制”记录 |
| ✅ L-42 | 发布说明与已知限制（CHANGELOG、README 平台表） | 用户可读到 Linux 支持范围与已知不支持项 |
| ✅ L-43 | 音频预览 Linux 输出（L-14 后续，覆盖 D4 原“先禁用”默认）：NAudio 升级到 3.4.0 并按 `HD2TargetOs` 条件引用（Windows 保持 `NAudio.Wasapi` + `NAudio.WinMM` 原播放路径；Linux 用 `NAudio.Alsa`，Linux 目标定义 `HD2_AUDIO_ALSA`，`CreateOutput` 用 `AlsaOut` + float `SampleToWaveProvider`）；`IsSupported` 对 Windows/Linux 为真（构造参数 `isSupported`），`RemoteAudioPlaybackEngine` 同步；`DescribeFailure` 翻译 `DllNotFoundException`/`AlsaException`；`AudioPreview.PlatformUnsupported` 三语文案去掉“仅支持 Windows” | `Directory.Packages.props`、`HD2Mimnt.Infrastructure.csproj`、`AudioPlaybackEngine.cs`、`RemoteAudioPlaybackEngine.cs`、三语 resx、`AudioPreviewTests`、`AudioPreviewUiTests`、`ThirdParty/NAudio/NOTICE.md`、`SettingsViewModel.About.cs` | Windows 构建 0 错误；音频、远程预览、架构、翻译单测 35 通过；音频 UI 测试 4 通过；linux-x64 构建/发布/布局校验通过且 `lib/` 仅含 `NAudio.Core.dll` 与 `NAudio.Alsa.dll`；Ubuntu 26.04.1 实测 `AlsaOut` 以 48 kHz 双声道 float 打开默认设备（PipeWire ALSA 插件）、播放/暂停/停止成功，应用音频预览列出 326 条音频且无“平台不支持”横幅（无硬件声卡，实际出声未验） |

### 实施记录（Phase 2/3，2026-12-31）

- **L-20～L-29**：均已落地并补单测。关键偏差/补充：
  - 路径比较抽为 `Core/IO/PathComparer`（Windows `OrdinalIgnoreCase` / Linux `Ordinal`），部署、模组导入/孤儿清理/版本比较、插件数据、`PathGuard`、`GameInstallationPaths`、`HellForgeModExporter` 统一走它。
  - Linux 协议注册写入 `$XDG_DATA_HOME/applications/hd2mimnt.desktop`，仅当当前默认处理器为空或已是本应用时才执行 `xdg-mime default`（不抢占第三方处理器）；`packaging/linux/install.sh` 同一口径。
  - Steam 采集权限在非 Windows 返回 `IsSupported=false` 与原因，`PluginHostManager` 写告警日志且不向插件透传 Steam 环境变量；HellForge 的 9 条 CLI 命令统一由 `RequireWindows` 拒绝，UI 导航与设置项隐藏/强制 Official。
  - 自动更新资产按平台命名；首版 Linux 仅提供“下载更新包”（打开当前平台 `tar.gz` 资产，缺失回退发布页），`PrepareAsync`/`LaunchPendingInstaller` 拒绝自动安装。**后续（2027-01-02）已补齐 Linux 自动安装**：`SupportsAutoInstall` 在 Windows/Linux 均为真，Linux 下载 `tar.gz` 后解包（`GZipStream` + `TarFile.ExtractToDirectory`）、生成 POSIX `sh` 脚本 `apply-update.sh` 并在应用退出后替换安装目录与重启，体验与 Windows 对齐；日志写到暂存版本目录的 `apply-update.log`。
  - `LinuxSteamLocator.GetCompatDataDirectory` 修正为 `<Steam库根>/steamapps/compatdata/<appId>`；`ProtonPaths` 提供 `drive_c/users/steamuser/AppData/{Roaming,Local}` 映射，`ManagerMigrationViewModel` 在 Linux 按 `CurrentGameInfo.ProtonPrefixPath` 生成默认路径，无前缀时留空由用户手填。
  - `ProtonGameProcessLocator` 遍历 `/proc/<pid>/cmdline` 归一 Wine 路径后与 `<gameDirectory>/bin/helldivers2.exe`（不区分大小写）比对，只识别不杀进程；UI/Agent 按平台注册。
- **L-30 / L-31**：`organize-selfcontained-publish.ps1` 支持 `-RuntimeIdentifier`；新增共用 `verify-publish-layout.ps1`；`release.yml`/`dev-release.yml` 增加 `build-linux` 双形态构建并把 `packaging/linux/` 复制进包根目录、`chmod +x` 安装脚本与五个入口后校验并打 `tar.gz`。Linux 图标直接从 Windows `src/HD2Mimnt.UI/Assets/app.ico` 的 256 PNG 提取并缩放为 16/32/48/128/256，SVG 内嵌同一 256 PNG，保持与 Windows 图标一致。Windows 上已实测 `linux-x64` 自包含 publish → organize → verify 通过。
- **L-32**：`PlatformFactAttribute` 作为共享源文件放在 `tests/HD2Mimnt.TestSupport/`（TestSupport 工程不引用测试框架；Tests v2 / UITests v3 各自链接编译）；Windows 专属用例改用 `[PlatformFact("Windows")]` + `[Trait("Platform","Windows")]`（`BrowserProtocolHostTests` 两例、`AyakaModsCredentialTests` 一例、`NexusModsCredentialTests` 两例、`SoundFixTests` 一例、`PluginInstallIsolationTests` 一例、`PluginSandboxTests` 一例）；`linux-build.yml` 新增 `linux-test-observation` 作业运行 `Platform!=Windows&Category!=Slow&Category!=Performance` 子集，`continue-on-error: true`（D7 观察期只告警）。
- **L-33**：`ArchitectureTests.WindowsNativeApis_OnlyInWhitelistedTypes_True` 扫描全部模块，`DllImport`/`LibraryImport` 与 `Microsoft.Win32.Registry*` 只能出现在 `ArchitectureRules.WindowsNativeApiTypes` 白名单中；白名单条目减少也会提示清理。
- **L-34**：新增 `docs/agent-guides/platform-and-linux.md`，登记到 `AGENTS.md` 与 `docs/README.md`；README/README.en/CHANGELOG/RELEASE_PROCESS、`project-basics.md`、`testing-and-lifecycle.md` 同步更新。
  - **L-43 音频预览 Linux 输出（2026-12-31）**：解码链不变，仅替换输出层。NAudio 2.2.1 元包在 3.x 已拆分为平台包：Windows 用 `NAudio.Wasapi` + `NAudio.WinMM`，Linux 用 `NAudio.Alsa`（MIT，3.4.0，P/Invoke 系统 `libasound.so.2`，不随包分发）；`Infrastructure.csproj` 按 `HD2TargetOs` 条件引用，并仅在 Linux 定义 `HD2_AUDIO_ALSA` 编译 `AlsaOut` 分支。NAudio 3 的 `ISampleProvider`/`IWaveProvider` 读取接口改为 `Span` 重载（`Read(Span<float>)`，NVorbis 0.10.5 已有 `ReadSamples(Span<float>)`）；`AlsaOut` 内部自带 `SampleChannel`（软件音量）并协商 IEEE float→16-bit→24-bit，因此喂 float `SampleToWaveProvider` 避免二次量化。单测 `Engine_UnsupportedPlatform...` 改为 `isSupported: false` 并断言通用 “not supported”；UI 测试改为对比 `UiLocalization.Current["AudioPreview.PlatformUnsupported"]`。虚拟机 `/proc/asound/cards` 为空但 PipeWire 的 ALSA 默认 PCM 可打开：探针实测 `AlsaOut` 默认设备 48000 Hz 2 声道 float 初始化、播放、暂停、恢复、停止均正常；应用音频预览列出 326 条音频且不显示“平台不支持”横幅（实机无硬件声卡，实际出声未验）。备选未采用：SoundFlow（MiniAudio 原生库随包，需改打包）、BASS（非商业免费限制）。
- **Phase 4 实机验收（2026-12-31，Ubuntu 26.04.1 GNOME Wayland + XWayland；虚拟机 `/home/awa/.local/share/Steam` 与 `compatdata/553850` 已存在，自包含 `tar.gz` 经 scp 传输）**：
  - L-40 已验：`install.sh`/`uninstall.sh` 生成与清理桌面入口、图标（`desktop-file-validate` 通过）及 `xdg-mime` 默认 `nxm` 处理器；应用在 XWayland 下启动，中文字体与不透明外观正常，配置文件/模组库/设置页面可切换；模型预览（24 网格 / 49,800 三角形 / 17 贴图）正确渲染出角色、纹理与地面网格；自动检测到游戏目录 `/home/awa/.local/share/Steam/steamapps/common/Helldivers 2`；同一会话内带 `nxm://` 参数的第二次启动转发给主窗口并退出（主窗口日志显示进入协议下载处理）；CLI `--help`、`game detect`、`game version`、`deploy status`、`game scheduling status`（Disabled）、`hellforge status`（当前平台不支持）正常；文件夹 `mod import`、硬链接部署（源/目标 inode 相同）、符号链接部署（`readlink` 指向模组库）、`undeploy` 清理无残留；`app` 设置中游戏来源只显示官方游戏（HellForge 单选框隐藏）、关于页“检查更新”返回最新版本。未验：X11 会话、Steam Deck/Bazzite、Steam Play 未启用/无前缀提示、真实 Steam 启动游戏与 Proton 下加载器、压缩包导入、浏览器下载移交、插件沙箱实机、自动更新（后续已另行实机验证，见 L-25 与验收清单）。
  - L-41 实机发现并修复（均已回归）：
    1. `PipeProbe.Exists` 在 Linux 仍 P/Invoke `kernel32!GetFileAttributesW`，`HD2Mimnt.Cli`/Agent 启动即 `DllNotFoundException` → Windows 保留原逻辑，Unix 改探测 `CoreFxPipe_<name>` 套接字（`CliPipeProtocolTests.PipeProbe_*` 覆盖）。
    2. `CliPipeProtocol.GetScope` 未平台化且与 `BrowserProtocolHost.GetScope` 重复 → 统一由 `CliPipeProtocol.GetScope()` 提供，后者委托；Linux 不转大写/不加域前缀（UI `BrowserProtocolHostTests` 4 通过）。
    3. `packaging/linux/uninstall.sh` 增加清理 `mimeapps.list` 中值为 `hd2mimnt.desktop` 的 `nxm` 行（虚拟机验证卸载后 `xdg-mime query` 为空、重装恢复）。
    4. Linux 启动后 Avalonia X11 默认向 `com.canonical.AppMenu.Registrar` 导出全局菜单，GNOME Wayland（XWayland）无该服务 → `CrashGuard` 持续记录“后台任务异常未被观察”（`org.freedesktop.DBus.Error.ServiceUnknown`）并弹错误通知 → `Program.BuildAvaloniaApp()` 在 Linux 上设置 `X11PlatformOptions.UseDBusMenu = false`；用 `dbus-monitor --session` 验证启动期无该服务调用（对照手动 `gdbus call` 可捕获），日志无新增错误。
    5. 模型预览在虚拟机中视口空白且无报错：Avalonia X11 默认 `GlxRendererBlacklist` 含 `llvmpipe`（该虚拟机无 GPU 加速，走 Mesa 软件 GL），GLX 被拒后整体回退 Skia 软件渲染，合成器无 GPU interop，`OpenGlControlBase` 静默未初始化（Avalonia 日志 `[Error] OpenGL`：`Renderer 'llvmpipe ...' is blacklisted by 'llvmpipe'`、`Compositor backend doesn't support GPU interop`）→ `Program.BuildAvaloniaApp()` Linux 分支设置 `GlxRendererBlacklist = []`（仍保留默认 `Glx, Software` 回退），实机 GL 4.6 Core / llvmpipe 下 `OpenGlControlBase` 初始化成功。
    6. 上述 GLX 可用后模型预览仍报 `System.InvalidOperationException: 0:45(7): error: illegal use of reserved word 'packed'`：片元着色器把 GLSL 保留字 `packed` 用作局部变量，Windows/ANGLE 放过、Mesa 严格拒绝 → 改名 `dataSample`；实机渲染角色、纹理与地面网格正常（24 网格 / 49,800 三角形 / 17 贴图）。（临时诊断用 `Avalonia.Logging.Logger.Sink` 捕获 `[Error] OpenGL`，已移除）
    7. 音频预览列表与工具条的播放/暂停/停止/音量 glyph 在 Linux 显示为乱码汉字：XAML 硬编码 `FontFamily="Segoe MDL2 Assets"` 私用区码点（`\uE768`/`\uE769`/`\uE71A`/`\uE767`），Linux 无该字体回退到中文字体 → 改用 `UtilityIcon`（FluentAvalonia 内置 Fluent 图标字体，`FASymbol` 3.0.2 已有 `Play`/`Pause`/`Stop`/`Volume`），ViewModel 暴露 `PlaybackIconKind`/`PlayIconKind` 语义属性；Windows 与 Linux 图标一致。
    8. 设置 → 外观 → 界面字体只剩“界面字体”标题与说明，字体来源下拉、字体族下拉、文件输入和预览卡片全部消失：`FASettingsExpanderItem` 是 `ContentControl`，该项同时写了 `Content="{loc:Loc Settings.Appearance.FontSource}"` 与直接子元素 `StackPanel`；XAML 初始化时子元素覆盖 `Content`（Windows 因此本来就没有标题），而 Linux 上 `UiLocalization.Attach`/语言检测在界面创建后触发 `Revision++`，`loc:Loc` 绑定把 `Content` 回写为标题文本，控件块被顶出可视树。修复：去掉该项的 `Content` 绑定，只保留子控件块与 `Description`（与 Windows 现有布局一致，Windows 视觉零变化）；CPU 调度项同模式一并去掉 `Content` 绑定防切换语言时丢失控件。`InterfaceFontUiTests` 增加 `SetLanguageAsync` 后 `TopLevel.GetTopLevel(FontSourceInput)` 非空的断言；虚拟机实机已确认三件套控件与预览卡片恢复显示。
  - 实机观察/已知边界：.NET 命名互斥体在 Unix 为 POSIX 会话作用域，`setsid` 或不同 SSH 会话启动的实例会各自成为主窗口（桌面同一会话内的主窗口 + `xdg-open` 转发正常）；CLI 通过 UI 管道导入/部署后，模组库页面需点“刷新模组库”才出现新模组（与 Windows 同一 CLI 管道路径，未改）；既有 CLI 缺陷 `mod create pack <目录> <输出包>`（`BuildFromDirAsync` 固定要求 1 个位置参数且未读取输出路径，Windows 同样失败）待修，不属 Linux 改动。L-42 已由 README/CHANGELOG 覆盖。

---

## 5. 测试策略

1. **平台无关层（Core/Application 纯逻辑）**：随现有测试直接跑；新增纯函数（路径候选、VDF 解析、平台比较器、`ExecutablePathResolver`、能力矩阵）用普通单元测试覆盖两平台输入。
2. **平台相关层**：
   - Windows 专属测试（`WindowsAppContainerSandbox`、`Win32CpuTopologyProvider`、注册表协议注册、DPAPI）打 `[Trait("Platform", "Windows")]`。
   - Linux 专属测试（`statx` 同一文件、bubblewrap 探针、`/proc` 拓扑）打 `[Trait("Platform", "Linux")]` 并在 Linux 作业运行。
   - `UITests` 继续用 Avalonia Headless；注意 Linux 上字体回退会影响文本断言，必要时固定测试字体。
3. **回归口径**：每 Phase 先跑 Windows 全量（借鉴 `testing-and-lifecycle.md` 的顺序执行约定），再跑 Linux 平台无关子集；共享 `bin/obj` 时保持顺序构建。
4. **手动验收**：见第 6 节，每次发布前在实机执行并记录。

---

## 6. Linux 手动验收清单

- [x] 首次启动进入主窗口，无未处理异常；日志无 `DllNotFoundException`/`PlatformNotSupportedException`。（2026-12-31 虚拟机已验；GNOME 下已关闭 X11 DBus 全局菜单导出，消除 `AppMenu.Registrar` 未观察异常）
- [x] 设置 → 通用/外观：主题切换、字体列表、语言切换（跟随系统 `LANG`）。（2026-12-31 用户实机确认主题/字体/语言切换正常；界面字体控件块被本地化绑定顶掉的 Linux 特有缺陷已修复并在虚拟机复验）
- [ ] 游戏检测：自动找到 Steam 库与 `Helldivers 2` 目录；识别到 `compatdata/553850/pfx`（Steam Play 已启用）；手动修改路径生效。
- [ ] Proton 前置条件：Steam Play 未启用或 `compatdata/553850` 不存在时给出明确提示，不把“缺少前缀”误报为“找不到游戏”。
- [ ] 游戏启动：点击启动经 `steam://rungameid/553850` 唤起 Steam，Proton 启动游戏；游戏运行中进程识别为运行中（若 L-29 落地），退出后状态复位。
- [ ] 模组库：导入本地压缩包、显示缩略图、搜索与 `@标签`、分类。
- [ ] 浏览器下载移交：`~/Downloads` 或浏览器默认目录中的下载能被识别。
- [ ] 部署：复制 / 符号链接 / 硬链接三种方式；重复部署增量判定正确；跨挂载点回退复制；部署后在 Proton 下启动游戏验证加载器能加载（实机观察，失败时按“加载器/Proton 兼容性”记录，不归为部署逻辑缺陷）。
- [ ] 配置切换、启用/停用、清理部署后游戏目录无残留。
- [ ] 插件：安装、启动、停止、卸载；`bwrap` 存在时显示隔离状态，缺失时降级并显示原因；插件 Web UI 显示“不支持”占位。
- [x] `nxm://`：Linux 注册后从浏览器唤起，已有窗口接收链接。（2026-12-31 虚拟机同一会话 `xdg-open` 转发已验；浏览器直接唤起未验）
- [ ] CLI：`HD2Mimnt.Cli` 常用命令与 `ui`/`agent` 分离启动；MCP Agent 能连接。
- [ ] Worker：模型预览打开/关闭不崩溃、内存回收日志正常；音频预览可打开并播放。（2026-12-31 实机已验模型预览渲染（24 网格 / 17 贴图）与纹理/地面网格显示、音频预览打开后列出 326 条音频且无“平台不支持”横幅（L-43）；关闭回收日志与实际出声未验——虚拟机无硬件声卡）
- [x] 自动更新：检查更新可提示，点击“下载并安装”后下载当前形态的 `tar.gz`、自动替换安装目录并重启（安装目录不可写时提示手动下载）；暂存版本目录的 `apply-update.log` 无错误。（2027-01-02 Ubuntu 26.04 虚拟机实测：用真实 `AppUpdateService` + `LaunchPendingInstaller` 驱动，将 `~/hd2-update-e2e/install` 的 0.4.1-alpha 安装目录更新为 0.4.2-alpha 新包——覆盖标记文件、保留旧版独有文件、清理暂存 `staged` 与 `apply-update.sh`、日志记录 `waiting` → `update complete`、`setsid -f` 重启的新 `HD2Mimnt.UI` 脱离会话运行；二次更新验证了安装目录内残留进程被清理、旧暂存版本目录被回收。期间发现并修复 Windows 构建时模板 CRLF 导致脚本 `set: Illegal option -` 的问题。同日又做真实 GitHub 流程测试：临时将版本降为 0.4.0-alpha、更新源指向预发布 `dev-0.4.2-alpha2`，虚拟机部署 0.4.0-alpha 后 `HD2Mimnt.Cli app update-check` 报 `0.4.2-alpha2`、`app update-apply --yes` 从 GitHub 真实下载 55,675,505 字节 `update.tar.gz` 并暂存；执行生成的脚本替换后安装目录 `HD2Mimnt.UI.dll`/`lib/HD2Mimnt.Application.dll` MD5 与暂存一致、安装目录内残留进程被清理、暂存目录与脚本删除、日志 `waiting for pid` → `update complete: restarted HD2Mimnt.UI`、新 UI 进程 PPID=1。该轮暴露 `AppContext.BaseDirectory` 尾斜杠导致 `target_dir` 结尾 `/`、`case` 模式变 `//*` 无法匹配残留进程的问题，已在 `PrepareAsync` 用 `Path.TrimEndingDirectorySeparator` 修复并补测试；三处临时测试改动已全部恢复，`AppUpdate` 相关测试 64 项通过，虚拟机与本地临时产物已清理。）
- [ ] 退出应用后 `ps` 无残留的 PluginHost / Worker / Agent 进程。

---

## 7. 风险与缓解

| 风险 | 影响 | 缓解 |
| --- | --- | --- |
| Windows 旧 DPAPI 密文在 Linux 无法解密 | 跨平台共享同一数据目录时账号需重新登录 | 解密失败返回可识别错误并引导重新登录；文档说明 |
| 硬链接同卷判定受挂载点（bind mount、overlayfs）影响 | 误判导致硬链接失败 | 统一走 `st_dev` 比较，失败时按既有兼容性检查回退复制 |
| SkiaSharp 与 Avalonia 自带 Skia 版本冲突 | 原生库加载冲突或体积膨胀 | 显式对齐版本（`Directory.Packages.props`），验证 `linux-x64` 与 `win-x64` 原生库布局 |
| 7-Zip Linux 版架构/许可证 | 仅 x64 / 需随包分发许可文本 | 首版仅 x64；`7zz` 源码许可与来源写入 `docs/references/licenses/` |
| Avalonia 12 在 Wayland 下透明/输入问题 | 外观降级不彻底、点击穿透 | 实机验证；必要时在 Linux 强制实色背景（已有降级判断可扩展） |
| Proton 下 Wine 进程树识别不稳定（`/proc/<pid>/comm` 截断、前缀路径映射、不同 Proton 版本进程结构差异） | 游戏运行状态误判、进程结束误伤 `wineserver` | 只在能按 `/proc/*/cmdline` 校验到 `bin/helldivers2.exe` 时认定，否则返回未知；不自动杀进程；按 Proton 版本实机采样后写测试样本 |
| 外置 Steam 库位于 NTFS/exFAT 或 Steam Deck SD 卡 | 硬链接/符号链接不可用、大小写与权限差异 | 兼容性检查按实际探测结果回退复制；测试覆盖 exFAT 不可链接场景 |
| Steam Play（Proton）未启用或游戏未启动过，`compatdata/553850` 不存在 | 依赖前缀的功能（配置路径、进程校验）无数据 | L-21/L-28 明确提示“启用 Steam Play 并至少启动一次游戏”，不视为错误 |
| Linux CI 不稳定（字体、Headless、`bwrap` 权限） | 误报阻塞 PR | D7 观察期只告警；固定测试字体；CI 中显式安装 `bubblewrap` |
| 大小写敏感导致隐藏差异 | 个别模组文件被覆盖/漏部署 | L-22 静态扫描 + 部署路径测试覆盖；已知差异写入手动验收 |

---

## 8. 工作量粗估（人日，不含实机排期与外部评审）

| 阶段 | 内容 | 估算 |
| --- | --- | --- |
| Phase 0 | 构建条件化、入口解析、探针、Linux 构建 CI | 2–3 |
| Phase 1 | 凭据、绘图/字体、音频、WebUI、7z、文件身份、分离进程、协议/单实例 | 6–10 |
| Phase 2 | Steam 检测、部署路径大小写、Proton 前缀与进程识别、Steam 采集/HellForge/更新语义、外观 | 5–8 |
| Phase 3 | 发布打包、`.desktop`、测试平台化、架构守卫、文档 | 3–5 |
| Phase 4 | 实机验收与修复 | 2–4 |
| 合计 | | 18–30 |

估算基于已核对的代码范围，未包含 D3（WebKitGTK）与 D4（OpenAL）若选择“完整实现”带来的额外成本。

---

## 9. 外部参考

- .NET `System.Drawing.Common` 仅支持 Windows：[Microsoft Learn](https://learn.microsoft.com/dotnet/core/compatibility/core-libraries/6.0/system-drawing-common-windows-only)
- .NET 运行时标识符（RID）目录：[Microsoft Learn](https://learn.microsoft.com/dotnet/core/rid-catalog)
- `DataProtectionScope` / `ProtectedData` 平台限制：[Microsoft Learn](https://learn.microsoft.com/dotnet/api/system.security.cryptography.protecteddata)
- .NET 在 Unix 上的 `UseShellExecute` 行为（`xdg-open`）：[Microsoft Learn](https://learn.microsoft.com/dotnet/api/system.diagnostics.processstartinfo.useshellexecute)
- Linux Secret Service / libsecret：[freedesktop.org 规范](https://specifications.freedesktop.org/secret-service/)
- XDG MIME 应用关联（`xdg-mime`、`.desktop` 的 `MimeType`）：[freedesktop.org Desktop Entry 规范](https://specifications.freedesktop.org/desktop-entry-spec/latest/)
- bubblewrap 项目：[GitHub](https://github.com/containers/bubblewrap)
- 7-Zip 官方下载（含 Linux `7zz`）：[7-zip.org](https://www.7-zip.org/download.html)
- `statx(2)` 系统调用：[man7.org](https://man7.org/linux/man-pages/man2/statx.2.html)
- Avalonia 平台支持说明：[Avalonia Docs](https://docs.avaloniaui.net/docs/guides/platforms/)
- NAudio 平台与后端说明：[GitHub](https://github.com/naudio/NAudio)


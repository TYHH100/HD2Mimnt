# 平台适配与 Linux 桌面

修改平台相关代码、构建配置、发布打包或排查 Linux 行为时先读本文件。整体设计与任务清单见[Linux 桌面支持实施计划](../plans/HD2Mimnt%20Linux%20%E6%A1%8C%E9%9D%A2%E6%94%AF%E6%8C%81%E5%AE%9E%E6%96%BD%E8%AE%A1%E5%88%92.md)。首版 Linux 目标为 Steam + Steam Play（Proton）运行《绝地潜兵 2》的桌面环境。

## 常见错误做法与正确做法

- **路径比较一律走 `PathComparer`**（`src/HD2Mimnt.Core/IO/PathComparer.cs`）：Windows 使用 `OrdinalIgnoreCase`，Linux 使用 `Ordinal`。部署计划/对账、模组导入/孤儿清理/版本比较、插件数据与清单、`PathGuard.IsInsideRoot`、`GameInstallationPaths`、`HellForgeModExporter` 已统一；新代码不要再直接写 `StringComparer.OrdinalIgnoreCase` 比较文件路径。协议名、扩展名、标签、`SourceKey` 中的 `guid:` 等非路径标识仍保持原有规则。来源：[StringComparer](https://learn.microsoft.com/dotnet/api/system.stringcomparer)、[PathComparer](../../src/HD2Mimnt.Core/IO/PathComparer.cs)。

- **平台判定集中、降级显式**：纯路径/命名规则放 `Core/Platforms`（如 `LinuxSteamLocator`、`ProtonPaths`、`PlatformFolderLauncher`、`SevenZipToolLocator`、`ExecutablePathResolver`），平台实现走 `Infrastructure` 或 Core 端口，UI/Application 不散落平台分支。不支持的能力返回结构化原因并写入界面/日志，不 `catch { return; }`、不静默成功。UI/Agent/Worker 组合根按平台注册实现（`RuntimeFeatureRegistration`、`AgentHost`、`PortRegistration`）。

- **Windows 原生 API 必须带平台守卫并登记白名单**：`DllImport`/`LibraryImport` 与 `Microsoft.Win32.Registry` 只能出现在 `ArchitectureRules.WindowsNativeApiTypes` 列出的类型中，且调用路径先做 `OperatingSystem.IsWindows()`（或 `IsWindowsVersionAtLeast`）判定；`ArchitectureTests.WindowsNativeApis_OnlyInWhitelistedTypes_True` 会拦住新增裸调用。`Microsoft.Win32.SafeHandles` 不属于注册表，不在规则范围内。来源：[Platform-specific APIs](https://learn.microsoft.com/dotnet/core/compatibility/platform-specific-apis)、[SupportedOSPlatform](https://learn.microsoft.com/dotnet/standard/analyzers/platform-compat-analyzer)。

- **构建属性只认 `HD2RuntimeIdentifier`**：`Directory.Build.props` 由它推导 `HD2TargetOs`（缺省 `windows`），控制 `SupportedOSPlatform`、WebView2 包与 `app.ico`/`7za.exe` 等内容项。Linux 构建/测试传 `-p:HD2RuntimeIdentifier=linux-x64`，不要用全局 `-r linux-x64`（全局 RID 流入库项目导致 `bin/obj` 路径错位）。切换 Windows/Linux 构建前必须重新 `dotnet restore`，否则共享 `obj/project.assets.json` 会报 `NETSDK1047`。

- **Linux Steam 根与前缀**：候选顺序包含 `~/.local/share/Steam`、`~/.steam/steam`、`~/.steam/root`、Snap 版 `~/snap/steam/common/.local/share/Steam`、Flatpak 版 `~/.var/app/com.valvesoftware.Steam/.local/share/Steam` 与 `$XDG_DATA_HOME/Steam`；库路径从 `libraryfolders.vdf` 读取，可额外扫描 `/mnt`、`/media`、`/run/media` 下 `SteamLibrary`/`Steam`。Proton 前缀固定为 `<Steam库根>/steamapps/compatdata/553850/pfx`（注意 `compatdata` 与 `steamapps` 同级，**不是** `steamapps/common/SteamApps/compatdata`），Windows 用户目录为 `pfx/drive_c/users/steamuser`；前缀缺失时提示“在 Steam 中启用 Steam Play 并至少启动一次游戏”，不要当成“找不到游戏”。来源：[Proton prefix](https://github.com/ValveSoftware/Proton/wiki/Proton-FAQ#how-do-i-use-a-custom-proton-prefix)、[LinuxSteamLocator](../../src/HD2Mimnt.Core/Platforms/LinuxSteamLocator.cs)、[ProtonPaths](../../src/HD2Mimnt.Core/Platforms/ProtonPaths.cs)。

- **Proton 进程识别只看校验成功的 `helldivers2.exe`**：`ProtonGameProcessLocator` 遍历 `/proc/<pid>/cmdline`，把参数按 Wine 路径归一（去引号、`\`→`/`、去掉 `X:` 盘符，`Z:` 映射根）后与期望的 `<游戏目录>/bin/helldivers2.exe` 做 `OrdinalIgnoreCase` 比较；`comm == helldivers2.exe` 的进程优先，否则取首个匹配兜底。`wineserver`/`services.exe` 与其它目录的同名进程不误判，且**只识别、不杀进程**。不要用 `/proc/<pid>/exe`（指向 wine 预加载器）或进程名直接判定。来源：[proc(5)](https://man7.org/linux/man-pages/man5/proc.html)、[ProtonGameProcessLocator](../../src/HD2Mimnt.Infrastructure/Scheduling/ProtonGameProcessLocator.cs)。

- **单实例与协议注册**：`BrowserProtocolHost` 的互斥体名 Windows 用 `Local\` 前缀、Linux 不加前缀；`GetScope` 在 Linux 不转大写、不加 `Local\`，避免把 `/tmp` 路径和用户名改写后与真实实例对不上。`WebsiteDownloadLauncher` 在 Linux 写入 `$XDG_DATA_HOME/applications/hd2mimnt.desktop`（`MimeType=x-scheme-handler/nxm;`，`Exec` 按桌面入口引号规则转义并带 `%u`），仅当 `xdg-mime query default x-scheme-handler/nxm` 为空或已是本应用时才设置默认处理器，不抢占第三方默认关联。`packaging/linux/install.sh` 使用同一口径。来源：[Desktop Entry 规范](https://specifications.freedesktop.org/desktop-entry-spec/latest/)、[MIME Applications Associations](https://specifications.freedesktop.org/mime-apps-spec/latest/)。

- **跨平台管道与作用域只能有一份实现**：`CliPipeProtocol.GetScope()` 是 CLI 管道与 `BrowserProtocolHost` 单实例/协议管道的唯一作用域算法（`BrowserProtocolHost.GetScope()` 直接委托，Linux 不转大写、不加域前缀）；不要再复制一套公式，否则 Linux 下会出现 CLI 找不到 UI 管道、或仅大小写不同的数据目录被折叠成同一作用域。`PipeProbe.Exists` 在 Windows 用 `GetFileAttributesW` 探测 `\\.\pipe\{name}`，Linux 必须探测运行时约定的 `Path.GetTempPath()/CoreFxPipe_{name}` Unix 套接字文件（.NET 在 Unix 上把命名管道实现为临时目录下的套接字）；只删 Windows P/Invoke 分支或只改声明不够，公共入口没有平台分支就会让 CLI/Agent 启动即 `DllNotFoundException: kernel32.dll`，而架构白名单只约束“调用集中在哪些类型”，不保证入口有守卫。来源：[Named pipes on Unix (dotnet/runtime)](https://github.com/dotnet/runtime/tree/main/src/libraries/System.IO.Pipes)、[PipeProbe](../../src/HD2Mimnt.Core/IPC/PipeProbe.cs)。

- **Linux 单实例与 `nxm://` 转发是 POSIX 会话级的**：.NET 命名互斥体在 Unix 上按会话（session）隔离，`setsid`、不同 SSH/终端会话启动的实例互不识别、各自成为主窗口；从图形桌面启动的主窗口与浏览器/`xdg-open` 触发的第二实例在同一会话内能正确转发并退出（与 Windows `Local\` 的会话内单实例语义一致）。实机验证单实例要在同一会话内连续启动两次，不要用 `setsid` 起一个实例再在别的会话里测转发；不要据此误判转发逻辑。
- **`uninstall.sh` 同时清理协议关联**：`packaging/linux/uninstall.sh` 删除桌面入口与图标后，仅移除 `mimeapps.list` 中值完全等于 `hd2mimnt.desktop` 的 `nxm` 行（保留指向第三方处理器的关联）；`install.sh` 仅在默认处理器为空或已是本应用时才写入，两者口径一致。

- **Linux 关闭 Avalonia X11 的 D-Bus 全局菜单导出**：`X11PlatformOptions.UseDBusMenu` 默认为 `true`，Avalonia 会在启动时向 `com.canonical.AppMenu.Registrar` 注册窗口菜单；GNOME Wayland（XWayland）等环境没有该 D-Bus 服务，请求失败抛 `org.freedesktop.DBus.Error.ServiceUnknown`，任务被 GC 终结时由 `CrashGuard` 记为“后台任务异常未被观察”并弹错误通知。应用没有原生菜单需要导出，`Program.BuildAvaloniaApp()` 在 Linux 上以 `With(new X11PlatformOptions { UseDBusMenu = false })` 关闭（选项须在 `UsePlatformDetect()` 前配置），不要把这类异常当成 CrashGuard 噪音去忽略。验证方法：用 `dbus-monitor --session` 监视启动过程，应无 `com.canonical.AppMenu.Registrar` 调用（对照可 `gdbus call` 手动调用一次确认监控有效）。来源：[X11PlatformOptions 源码](https://github.com/AvaloniaUI/Avalonia/blob/master/src/Avalonia.X11/X11PlatformOptions.cs)、[D-Bus](https://www.freedesktop.org/wiki/Software/dbus/)。

- **模型预览在 Linux/虚拟机上的两个前提**：`ModelPreviewViewport` 派生自 `OpenGlControlBase`，需要真 OpenGL 3+ 与可用的合成器 GPU interop。Avalonia X11 默认把 `llvmpipe`（无 3D 加速的虚拟机/远程桌面常见）与 `SVGA3D` 列入 `GlxRendererBlacklist`，命中后整体回退 Skia 软件合成，`OpenGlControlBase` 连 `OnOpenGlInit` 都不会调用且应用侧收不到异常（只有 Avalonia `[Error] OpenGL` 日志 "Compositor backend doesn't support GPU interop"），界面表现为预览区域空白无报错；`Program.BuildAvaloniaApp()` 在 Linux 上以 `X11PlatformOptions { GlxRendererBlacklist = [] }` 让软件 GLX 也可用（默认渲染模式仍为 `Glx, Software`，GLX 初始化失败会回退）。另一条是 **GLSL 不能使用保留字作标识符**：片元着色器曾用 `packed` 作局部变量，Windows/ANGLE 接受而 Mesa 报 `illegal use of reserved word 'packed'` 导致 shader 编译失败（该错误会经 `RenderFailed` 显示在预览底部），改名 `dataSample` 后正常。排查“界面正常、视口空白”时先用 `Avalonia.Logging.Logger.Sink` 捕获 `[Error] OpenGL` 日志，区分“`OnOpenGlInit` 未调用＝GLX/合成器不可用”与“shader 编译失败”。来源：[OpenGlControlBase 源码](https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Avalonia.OpenGL/Controls/OpenGlControlBase.cs)、[Avalonia X11PlatformOptions](https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Avalonia.X11/X11Platform.cs)、[GLSL 规范](https://registry.khronos.org/OpenGL/specs/gl/GLSLangSpec.4.60.pdf)。

- **Linux 首版明确不支持的能力（界面/CLI 必须显式提示）**：
  - 插件 Steam 采集权限（`SteamAccessResolver` 返回 `IsSupported=false`，原生 Linux 宿主无法加载 Windows `steam_api64.dll`）；
  - HellForge 集成（CLI `hellforge` 命令统一 `RequireWindows` 返回失败，导航与设置项在非 Windows 隐藏/强制 Official）；
  - 自动更新安装（`AppUpdateConstants.SupportsAutoInstall` 只 Windows 为真，Linux 提供“下载更新包”打开当前平台 `tar.gz` 资产，不生成 PowerShell 脚本）；
  - CPU 核心调度（注册 `UnsupportedCpuTopologyProvider`，设置页隐藏）、Web UI（`HD2_WEBVIEW2` 仅 Windows 编译，非 Windows 显示占位原因）；
  - 玻璃透明背景（`GlassMaterialService` 非 Windows 直接不透明，不请求 `TransparencyLevelHint`，避免透明露黑底）。
  新增平台能力时同步改对应能力矩阵与 UI 可见性，不要只静默返回默认值。

- **音频预览在 Linux 通过 ALSA 输出**：解码链（WEM → ww2ogg → NVorbis）与 Windows 共用托管实现；输出端按 `HD2TargetOs` 引用 NAudio 3 拆分包——Linux 用 `NAudio.Alsa`（`AlsaOut`，仅 Linux 目标定义 `HD2_AUDIO_ALSA`），Windows 保持 `NAudio.Wasapi` + `NAudio.WinMM`。`NAudio.Alsa` 运行期 P/Invoke 系统 `libasound.so.2`、不随包分发，目标系统需装 `libasound2t64`（Ubuntu 24.04+）或 `libasound2`；默认 PCM 通常由 PipeWire/PulseAudio 的 ALSA 插件接管，因此无硬件声卡的虚拟机（`/proc/asound/cards` 为空）也能打开并静默播放。`IsSupported` 只判断 Windows/Linux 平台、不探测设备；缺库或无设备时 `PlayAsync` 返回明确原因（`DescribeFailure` 翻译 `DllNotFoundException` / `AlsaException`）。来源：[NAudio.Alsa](https://www.nuget.org/packages/NAudio.Alsa)、[NAudio](https://github.com/naudio/NAudio)。

- **界面图标不要硬编码 `Segoe MDL2 Assets`**：该字体仅 Windows 存在，Linux 上 Avalonia 回退到系统中文字体后，私用区码点（如 `\uE768` 播放、`\uE769` 暂停、`\uE71A` 停止、`\uE767` 音量）会被映射成乱码汉字（音频预览曾显示为“跳”）。统一用 `controls:UtilityIcon`（`FASymbolIcon`，字体随 FluentAvalonia 打包，`FASymbol` 3.0.2 已有 `Play`/`Pause`/`Stop`/`Volume`）；ViewModel 只暴露语义化的 `Kind` 字符串（如 `PlaybackIconKind`/`PlayIconKind` 返回 `"Play"`/`"Pause"`），不要在 XAML 写 PUA 码点或 `FontFamily="Segoe MDL2 Assets"`。来源：[FluentAvalonia FASymbol](https://github.com/amwx/FluentAvalonia/blob/master/src/FluentAvalonia/UI/Controls/IconElement/FASymbol.cs)。

- **桌面打开目录用 `PlatformFolderLauncher`**：Windows `explorer.exe`（选中文件用 `/select,`），Linux `xdg-open`（`CreateRevealFile` 打开父目录）；不要再硬编码 `explorer.exe` 或用反斜杠拼接路径。

- **字体与图标**：默认字体链按平台（Linux 回退 Noto Sans CJK SC / Source Han Sans SC / WenQuanYi Micro Hei / Noto Sans / Ubuntu / DejaVu Sans）；Linux 打包图标与 Windows `src/HD2Mimnt.UI/Assets/app.ico` 同源（`packaging/linux/icons/` 的 256 PNG 直接取自 ico，其它尺寸由它缩放）。

- **测试平台化**：Windows 专属用例使用 `[PlatformFact("Windows")]`（共享源文件 `tests/HD2Mimnt.TestSupport/PlatformFactAttribute.cs` 链接到 Tests/UITests 各自编译，TestSupport 工程本身不引用测试框架）并加 `[Trait("Platform","Windows")]`；Linux 专属用例用 `[PlatformFact("Linux")]` + `[Trait("Platform","Linux")]`。平台无关用例不要加 trait。Linux CI 的 `linux-test-observation` 作业运行 `Platform!=Windows&Category!=Slow&Category!=Performance` 子集，D7 观察期 `continue-on-error: true`，只在告警层面暴露失败，稳定后再转为门禁。来源：[xUnit Traits](https://xunit.net/docs/getting-started/v3/parallelization)。

- **Linux 发布布局与打包**：`release.yml`/`dev-release.yml` 的 `build-linux` job 用 `dotnet publish … -p:HD2RuntimeIdentifier=linux-x64 -o publish/linux` 产出两种形态（框架依赖无 deps.json，自包含启用 `GenerateDependencyFile=true` 并经 `organize-selfcontained-publish.ps1 -RuntimeIdentifier linux-x64` 把托管程序集收进 `lib/`、改写 5 份 deps.json），再 `cp -R packaging/linux/. publish/linux/` 并 `chmod +x` 安装脚本与五个入口，校验由共用脚本 `scripts/verify-publish-layout.ps1 -PublishDir … -RuntimeIdentifier linux-x64 [-SelfContained]` 完成（Linux 分支额外检查无 `.exe`/`WebView2Loader.dll`/`7za.exe`，含 `libe_sqlite3.so` 等原生库、`Tools/7zip/7zz`、`install.sh`/`uninstall.sh`/`.desktop` 模板/多尺寸图标，并在非 Windows 上校验脚本执行位），最后打包为 `HD2Mimnt-<ver>-linux-x64[-self-contained].tar.gz`。两个工作流的 Linux job 是同一套逻辑的两份副本，改一处须同步另一处。来源：[dotnet publish](https://learn.microsoft.com/dotnet/core/tools/dotnet-publish)、[RID catalog](https://learn.microsoft.com/dotnet/core/rid-catalog)。

- **出包校验的最低限度**：本机（Windows）可用 `scripts/organize-selfcontained-publish.ps1`/`verify-publish-layout.ps1` 针对 `dotnet publish … -p:HD2RuntimeIdentifier=linux-x64 --self-contained true -o <临时目录>` 产物实测；验证完删除临时目录。临时目录不要留在仓库内。

## 验证命令

```powershell
# Windows 全量（切回 Windows 构建前先还原，避免 obj 残留 linux RID）
dotnet restore HD2Mimnt.slnx
dotnet build HD2Mimnt.slnx --no-restore
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj --no-build --filter "Category!=Slow"
dotnet test tests/HD2Mimnt.UITests/HD2Mimnt.UITests.csproj --no-build

# Linux 目标构建（与 linux-build.yml 一致）
dotnet build src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -c Release -p:HD2RuntimeIdentifier=linux-x64

# Linux 平台无关子集（在 Linux 上执行；Windows 上只用于确认过滤语法）
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj -c Release -p:HD2RuntimeIdentifier=linux-x64 --filter "Platform!=Windows&Category!=Slow&Category!=Performance"
dotnet test tests/HD2Mimnt.UITests/HD2Mimnt.UITests.csproj -c Release -p:HD2RuntimeIdentifier=linux-x64 --filter "Platform!=Windows&Category!=Performance"

# 架构守卫（含 Windows 原生 API 白名单）
dotnet test tests/HD2Mimnt.Tests/HD2Mimnt.Tests.csproj --no-build --filter "FullyQualifiedName~HD2Mimnt.Tests.Architecture"
```

## 外部参考

- [.NET 跨平台与平台兼容性分析器](https://learn.microsoft.com/dotnet/standard/analyzers/platform-compat-analyzer)
- [.NET 运行时标识符目录](https://learn.microsoft.com/dotnet/core/rid-catalog)
- [dotnet publish](https://learn.microsoft.com/dotnet/core/tools/dotnet-publish)
- [Desktop Entry 规范](https://specifications.freedesktop.org/desktop-entry-spec/latest/)
- [MIME 应用关联规范](https://specifications.freedesktop.org/mime-apps-spec/latest/)
- [proc(5)](https://man7.org/linux/man-pages/man5/proc.html)
- [statx(2)](https://man7.org/linux/man-pages/man2/statx.2.html)
- [Steam Play / Proton FAQ](https://github.com/ValveSoftware/Proton/wiki/Proton-FAQ)
- [bubblewrap](https://github.com/containers/bubblewrap)

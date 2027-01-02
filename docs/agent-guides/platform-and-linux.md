# 平台适配与 Linux 桌面

修改平台相关代码、构建配置、发布打包或排查 Linux 行为时先读本文件。整体设计与任务清单见[Linux 桌面支持实施计划](../plans/HD2Mimnt%20Linux%20%E6%A1%8C%E9%9D%A2%E6%94%AF%E6%8C%81%E5%AE%9E%E6%96%BD%E8%AE%A1%E5%88%92.md)。首版 Linux 目标为 Steam + Steam Play（Proton）运行《绝地潜兵 2》的桌面环境。

## 常见错误做法与正确做法

- **路径比较一律走 `PathComparer`**（`src/HD2Mimnt.Core/IO/PathComparer.cs`）：Windows 使用 `OrdinalIgnoreCase`，Linux 使用 `Ordinal`。部署计划/对账、模组导入/孤儿清理/版本比较、插件数据与清单、`PathGuard.IsInsideRoot`、`GameInstallationPaths`、`HellForgeModExporter` 已统一；新代码不要再直接写 `StringComparer.OrdinalIgnoreCase` 比较文件路径。协议名、扩展名、标签、`SourceKey` 中的 `guid:` 等非路径标识仍保持原有规则。来源：[StringComparer](https://learn.microsoft.com/dotnet/api/system.stringcomparer)、[PathComparer](../../src/HD2Mimnt.Core/IO/PathComparer.cs)。

- **平台判定集中、降级显式**：纯路径/命名规则放 `Core/Platforms`（如 `LinuxSteamLocator`、`ProtonPaths`、`PlatformFolderLauncher`、`SevenZipToolLocator`、`ExecutablePathResolver`），平台实现走 `Infrastructure` 或 Core 端口，UI/Application 不散落平台分支。不支持的能力返回结构化原因并写入界面/日志，不 `catch { return; }`、不静默成功。UI/Agent/Worker 组合根按平台注册实现（`RuntimeFeatureRegistration`、`AgentHost`、`PortRegistration`）。

- **Windows 原生 API 必须带平台守卫并登记白名单**：`DllImport`/`LibraryImport` 与 `Microsoft.Win32.Registry` 只能出现在 `ArchitectureRules.WindowsNativeApiTypes` 列出的类型中，且调用路径先做 `OperatingSystem.IsWindows()`（或 `IsWindowsVersionAtLeast`）判定；`ArchitectureTests.WindowsNativeApis_OnlyInWhitelistedTypes_True` 会拦住新增裸调用。`Microsoft.Win32.SafeHandles` 不属于注册表，不在规则范围内。来源：[Platform-specific APIs](https://learn.microsoft.com/dotnet/core/compatibility/platform-specific-apis)、[SupportedOSPlatform](https://learn.microsoft.com/dotnet/standard/analyzers/platform-compat-analyzer)。

- **构建属性只认 `HD2RuntimeIdentifier`**：`Directory.Build.props` 由它推导 `HD2TargetOs`（缺省 `windows`），控制 `SupportedOSPlatform`、WebView2 包与 `app.ico`/`7za.exe` 等内容项。Linux 构建/测试传 `-p:HD2RuntimeIdentifier=linux-x64`，不要用全局 `-r linux-x64`（全局 RID 流入库项目导致 `bin/obj` 路径错位）。切换 Windows/Linux 构建前必须重新 `dotnet restore`，否则共享 `obj/project.assets.json` 会报 `NETSDK1047`。

- **Linux Steam 根与前缀**：候选顺序包含 `~/.local/share/Steam`、`~/.steam/steam`、`~/.steam/root`、Snap 版 `~/snap/steam/common/.local/share/Steam`、Flatpak 版 `~/.var/app/com.valvesoftware.Steam/.local/share/Steam` 与 `$XDG_DATA_HOME/Steam`；库路径从 `libraryfolders.vdf` 读取，可额外扫描 `/mnt`、`/media`、`/run/media` 下 `SteamLibrary`/`Steam`。Proton 前缀固定为 `<Steam库根>/steamapps/compatdata/553850/pfx`（注意 `compatdata` 与 `steamapps` 同级，**不是** `steamapps/common/SteamApps/compatdata`），Windows 用户目录为 `pfx/drive_c/users/steamuser`；前缀缺失时提示“在 Steam 中启用 Steam Play 并至少启动一次游戏”，不要当成“找不到游戏”。来源：[Proton prefix](https://github.com/ValveSoftware/Proton/wiki/Proton-FAQ#how-do-i-use-a-custom-proton-prefix)、[LinuxSteamLocator](../../src/HD2Mimnt.Core/Platforms/LinuxSteamLocator.cs)、[ProtonPaths](../../src/HD2Mimnt.Core/Platforms/ProtonPaths.cs)。

- **Proton 进程识别只看校验成功的 `helldivers2.exe`**：`ProtonGameProcessLocator` 遍历 `/proc/<pid>/cmdline`，把参数按 Wine 路径归一（去引号、`\`→`/`、去掉 `X:` 盘符，`Z:` 映射根）后与期望的 `<游戏目录>/bin/helldivers2.exe` 做 `OrdinalIgnoreCase` 比较；`comm == helldivers2.exe` 的进程优先，否则取首个匹配兜底。`wineserver`/`services.exe` 与其它目录的同名进程不误判，且**只识别、不杀进程**。不要用 `/proc/<pid>/exe`（指向 wine 预加载器）或进程名直接判定。来源：[proc(5)](https://man7.org/linux/man-pages/man5/proc.html)、[ProtonGameProcessLocator](../../src/HD2Mimnt.Infrastructure/Scheduling/ProtonGameProcessLocator.cs)。

- **单实例与协议注册**：`BrowserProtocolHost` 的互斥体名 Windows 用 `Local\` 前缀、Linux 不加前缀；`GetScope` 在 Linux 不转大写、不加 `Local\`，避免把 `/tmp` 路径和用户名改写后与真实实例对不上。`WebsiteDownloadLauncher` 在 Linux 写入 `$XDG_DATA_HOME/applications/hd2mimnt.desktop`（`MimeType=x-scheme-handler/nxm;`，`Exec` 按桌面入口引号规则转义并带 `%u`），仅当 `xdg-mime query default x-scheme-handler/nxm` 为空或已是本应用时才设置默认处理器，不抢占第三方默认关联。`packaging/linux/install.sh` 使用同一口径：默认处理器必须**精确等于** `hd2mimnt.desktop` 才算本应用（不要写成 `*hd2mimnt.desktop` 通配，会把第三方 `xxx-hd2mimnt.desktop` 误判为本应用并覆盖其关联）；`Exec` 引号内除 `"`、`` ` ``、`$`、`\` 外，字面 `%` 必须写成 `%%`（否则桌面启动器会把路径里的 `%u` 等当字段码展开），运行期 `QuoteDesktopArgument` 同步处理。来源：[Desktop Entry 规范](https://specifications.freedesktop.org/desktop-entry-spec/latest/)、[MIME Applications Associations](https://specifications.freedesktop.org/mime-apps-spec/latest/)。

- **跨平台管道与作用域只能有一份实现**：`CliPipeProtocol.GetScope()` 是 CLI 管道与 `BrowserProtocolHost` 单实例/协议管道的唯一作用域算法（`BrowserProtocolHost.GetScope()` 直接委托，Linux 不转大写、不加域前缀）；不要再复制一套公式，否则 Linux 下会出现 CLI 找不到 UI 管道、或仅大小写不同的数据目录被折叠成同一作用域。`PipeProbe.Exists` 在 Windows 用 `GetFileAttributesW` 探测 `\\.\pipe\{name}`，Linux 必须探测运行时约定的 `Path.GetTempPath()/CoreFxPipe_{name}` Unix 套接字文件（.NET 在 Unix 上把命名管道实现为临时目录下的套接字）；只删 Windows P/Invoke 分支或只改声明不够，公共入口没有平台分支就会让 CLI/Agent 启动即 `DllNotFoundException: kernel32.dll`，而架构白名单只约束“调用集中在哪些类型”，不保证入口有守卫。来源：[Named pipes on Unix (dotnet/runtime)](https://github.com/dotnet/runtime/tree/main/src/libraries/System.IO.Pipes)、[PipeProbe](../../src/HD2Mimnt.Core/IPC/PipeProbe.cs)。

- **Linux 单实例与 `nxm://` 转发是 POSIX 会话级的**：.NET 命名互斥体在 Unix 上按会话（session）隔离，`setsid`、不同 SSH/终端会话启动的实例互不识别、各自成为主窗口；从图形桌面启动的主窗口与浏览器/`xdg-open` 触发的第二实例在同一会话内能正确转发并退出（与 Windows `Local\` 的会话内单实例语义一致）。实机验证单实例要在同一会话内连续启动两次，不要用 `setsid` 起一个实例再在别的会话里测转发；不要据此误判转发逻辑。
- **`uninstall.sh` 同时清理协议关联**：`packaging/linux/uninstall.sh` 删除桌面入口与图标后，仅移除 `mimeapps.list` 中值完全等于 `hd2mimnt.desktop` 的 `nxm` 行（保留指向第三方处理器的关联）；`install.sh` 仅在默认处理器为空或已是本应用时才写入，两者口径一致。多值行（`hd2mimnt.desktop;other.desktop;`）不会被改写，属已知边界。

- **桌面安装/卸载脚本的输入边界**：`install.sh` 不复制程序，桌面入口 `Exec` 指向解压目录，因此会从 `HD2Mimnt.UI` 向上逐级检查到 `/`：属主必须是当前用户或 root、其他用户不可写、同组可写仅当属组是当前用户主组（umask 002 下解压出的 775 目录正常通过，`/tmp` 的 1777 与 777 共享目录被拒绝）——防止解压到共享目录后程序被他人替换，用户点 `nxm://` 链接时以用户身份执行；路径含控制字符（换行会破坏 `.desktop` 行结构，曾让 `sed` 报错留下空入口）直接拒绝；`.desktop` 先写临时文件再 `mv` 原子替换，不跟随已有软链。两脚本都把非绝对路径的 `XDG_DATA_HOME`/`XDG_CONFIG_HOME` 视为无效并回退默认目录（XDG 规范要求绝对路径）；`uninstall.sh` 只删固定文件名、无通配与 `rm -rf`，`sed -i --follow-symlinks` 保留指向 dotfiles 仓库等软链的 `mimeapps.list` 并只改目标内容。来源：[Desktop Entry 规范](https://specifications.freedesktop.org/desktop-entry-spec/latest/)、[XDG Base Directory 规范](https://specifications.freedesktop.org/basedir-spec/latest/)、[sed(1)](https://man7.org/linux/man-pages/man1/sed.1.html)。

- **Linux 关闭 Avalonia X11 的 D-Bus 全局菜单导出**：`X11PlatformOptions.UseDBusMenu` 默认为 `true`，Avalonia 会在启动时向 `com.canonical.AppMenu.Registrar` 注册窗口菜单；GNOME Wayland（XWayland）等环境没有该 D-Bus 服务，请求失败抛 `org.freedesktop.DBus.Error.ServiceUnknown`，任务被 GC 终结时由 `CrashGuard` 记为“后台任务异常未被观察”并弹错误通知。应用没有原生菜单需要导出，`Program.BuildAvaloniaApp()` 在 Linux 上以 `With(new X11PlatformOptions { UseDBusMenu = false })` 关闭（选项须在 `UsePlatformDetect()` 前配置），不要把这类异常当成 CrashGuard 噪音去忽略。验证方法：用 `dbus-monitor --session` 监视启动过程，应无 `com.canonical.AppMenu.Registrar` 调用（对照可 `gdbus call` 手动调用一次确认监控有效）。来源：[X11PlatformOptions 源码](https://github.com/AvaloniaUI/Avalonia/blob/master/src/Avalonia.X11/X11PlatformOptions.cs)、[D-Bus](https://www.freedesktop.org/wiki/Software/dbus/)。

- **模型预览在 Linux/虚拟机上的两个前提**：`ModelPreviewViewport` 派生自 `OpenGlControlBase`，需要真 OpenGL 3+ 与可用的合成器 GPU interop。Avalonia X11 默认把 `llvmpipe`（无 3D 加速的虚拟机/远程桌面常见）与 `SVGA3D` 列入 `GlxRendererBlacklist`，命中后整体回退 Skia 软件合成，`OpenGlControlBase` 连 `OnOpenGlInit` 都不会调用且应用侧收不到异常（只有 Avalonia `[Error] OpenGL` 日志 "Compositor backend doesn't support GPU interop"），界面表现为预览区域空白无报错；`Program.BuildAvaloniaApp()` 在 Linux 上以 `X11PlatformOptions { GlxRendererBlacklist = [] }` 让软件 GLX 也可用（默认渲染模式仍为 `Glx, Software`，GLX 初始化失败会回退）。另一条是 **GLSL 不能使用保留字作标识符**：片元着色器曾用 `packed` 作局部变量，Windows/ANGLE 接受而 Mesa 报 `illegal use of reserved word 'packed'` 导致 shader 编译失败（该错误会经 `RenderFailed` 显示在预览底部），改名 `dataSample` 后正常。排查“界面正常、视口空白”时先用 `Avalonia.Logging.Logger.Sink` 捕获 `[Error] OpenGL` 日志，区分“`OnOpenGlInit` 未调用＝GLX/合成器不可用”与“shader 编译失败”。来源：[OpenGlControlBase 源码](https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Avalonia.OpenGL/Controls/OpenGlControlBase.cs)、[Avalonia X11PlatformOptions](https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Avalonia.X11/X11Platform.cs)、[GLSL 规范](https://registry.khronos.org/OpenGL/specs/gl/GLSLangSpec.4.60.pdf)。

- **自动更新按平台走各自的脚本与归档格式**：`AppUpdateConstants.SupportsAutoInstall` 在 Windows/Linux 均为真（其它平台只提供手动下载），资产名按 `GetAssetNameTemplate(isWindows, selfContained)` 匹配（Windows `zip`、Linux `tar.gz`），安装形态仍按安装根目录是否有 `System.Private.CoreLib.dll` 判定（Linux 自包含包根目录同样保留该引导文件，框架依赖包没有）。`AppUpdateService` 在 Linux 用 `GZipStream` 解包后交给 `TarFile.ExtractToDirectory`——**`TarFile` 不会自动创建目标目录**（`ZipFile.ExtractToDirectory` 会），首次更新前需先 `Directory.CreateDirectory(staged)`；解包后给五个入口与安装脚本补执行位（umask/解包实现可能丢 `+x`）。脚本 `apply-update.sh` 用 POSIX sh 写成：等主进程退出（把僵尸态 `Z` 视为已退出）→ 按 `/proc/<pid>/exe` 清理安装目录内的残留子进程 → `cp -a` 覆盖并重试 5 次 → 完整性校验 → `setsid -f`/`nohup` 重启 → 删除暂存与自身，日志写到暂存版本目录的 `apply-update.log`（失败时保留现场，下次更新前随旧暂存目录清理）。脚本内不要用 `source` 作变量名（bash 内建命令），路径按 POSIX 单引号 `'\''` 转义；**生成 Linux 脚本必须把换行归一化为 LF**（`LinuxScriptTemplate.Replace("\r\n", "\n")`）：C# raw string 会保留源码文件的行尾，Windows 检出/构建时模板含 CRLF，生成到 Linux 上 `/bin/sh` 会把 `\r` 当成参数一部分（`set -u\r` 报 `Illegal option -` 直接退出，且日志尚未建立、无任何报错提示），测试需断言脚本不含 `\r`。`AppContext.BaseDirectory` 末尾带目录分隔符，`PrepareAsync` 传给脚本的安装目录必须先经 `Path.TrimEndingDirectorySeparator` 归一化，否则脚本中 `target_dir='/path/install/'` 会让 `case "$exe" in "$target_dir"/*)` 变成双斜杠 `//*` 而无法匹配 `/proc/<pid>/exe`，安装目录内的残留进程不会被清理，进而导致 `cp -a` 覆盖因文件占用重试失败。`LaunchPendingInstaller` 用 `/bin/sh -c` 关闭标准句柄并 `setsid -f` 启动脚本（与 Cli `DetachedProcess` 同口径）。测试可用构造参数 `isWindowsOverride: false` 在 Windows 上覆盖 Linux 分支，脚本语法检查在有 `/bin/sh` 的平台上用 `sh -n`（Windows 测试机跳过）。来源：[TarFile.ExtractToDirectory](https://learn.microsoft.com/dotnet/api/system.formats.tar.tarfile.extracttodirectory)、[GZipStream](https://learn.microsoft.com/dotnet/api/system.io.compression.gzipstream)、[setsid(1)](https://man7.org/linux/man-pages/man1/setsid.1.html)、[POSIX Shell Command Language](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/V3_chap02.html)。

- **自动更新脚本的输入边界与权限**：脚本不接受外部参数，所有路径由应用生成并做 POSIX 单引号转义（`'` → `'\''`），占位符用单次正则替换（避免路径中含 `<SOURCE>` 等字样被顺序 `Replace` 二次改写）。`update.Version` 来自远端 release tag，进入暂存路径前必须校验：`AppUpdateVersion.TryParse` 只接受 semver 预发布字符（ASCII 字母数字、连字符、点分隔），`PrepareAsync` 再用 `IsSafeVersionDirectoryName` 拒绝空值、`..`、`/`、`\` 等非法目录名，防止异常 tag 让暂存目录或失败清理越界。生成的 `apply-update.sh` 带防御性守卫：PID 非数字、路径为空、指向 `/`、源/目标相同或目录不存在时立即退出；`rm -rf -- "$source_dir"` 只作用于 `staged` 目录且必须保持完整引用，不要改成 `"$source_dir"/*` 之类通配写法。脚本以当前用户权限运行、不提升权限，`EnsureWritable` 在下载前拒绝不可写的安装目录（系统级安装需手动下载）；脚本权限 0755，解包后与脚本内都会给入口补 `+x`。强杀残留进程前再次校验 `/proc/<pid>/exe` 仍在安装目录内，缩小扫描到强杀之间 PID 复用导致误杀的窗口。来源：[Semantic Versioning 2.0.0](https://semver.org/)、[POSIX Shell Command Language](https://pubs.opengroup.org/onlinepubs/9699919799/utilities/V3_chap02.html)、[proc(5)](https://man7.org/linux/man-pages/man5/proc.html)。

- **应用清单与精准清理**：发布包根目录的 `app-manifest.json` 由 CI 在布局整理与 `chmod` 之后生成（`scripts/generate-app-manifest.ps1`），哈希在构建期对刚产出的文件现场计算，不存在预先知道哈希的问题；清单本身不列入 `files`。更新时 `AppUpdateService` 校验清单 `schemaVersion`、版本、RID、安装形态与路径安全，并核对清单与暂存包实际文件集合/大小一致；包内任何文件路径落入安装目录内的存储根（应用数据/模组库/缓存，便携布局）时直接拒绝更新。旧版本废弃文件清理要求安装目录旧清单的 `appVersion` 等于当前运行版本（上次更新失败造成新清单+旧文件时跳过），只对“旧清单有、新清单没有、不在存储根、非重解析点且当前 SHA-256 仍等于旧清单”的文件生成 `remove-files.txt`（`sha256<TAB>相对路径`）；两平台安装脚本先把暂存区清单移出，覆盖复制与完整性校验成功后再复核哈希删除旧文件并清理空目录，最后才把新清单换入安装目录，避免中途失败留下错配。旧版本没有清单或新包没有清单时跳过清理，只做覆盖复制；首次升级后新清单落盘，下一次更新起启用清理。

- **Linux 首版明确不支持的能力（界面/CLI 必须显式提示）**：
  - 插件 Steam 采集权限（`SteamAccessResolver` 返回 `IsSupported=false`，原生 Linux 宿主无法加载 Windows `steam_api64.dll`）；
  - HellForge 集成（CLI `hellforge` 命令统一 `RequireWindows` 返回失败，导航与设置项在非 Windows 隐藏/强制 Official）；
  - CPU 核心调度（注册 `UnsupportedCpuTopologyProvider`，设置页隐藏）、Web UI（`HD2_WEBVIEW2` 仅 Windows 编译，非 Windows 显示占位原因）；
  - 玻璃透明背景（`GlassMaterialService` 非 Windows 直接不透明，不请求 `TransparencyLevelHint`，避免透明露黑底）。
  新增平台能力时同步改对应能力矩阵与 UI 可见性，不要只静默返回默认值。

- **音频预览在 Linux 通过 ALSA 输出**：解码链（WEM → ww2ogg → NVorbis）与 Windows 共用托管实现；输出端按 `HD2TargetOs` 引用 NAudio 3 拆分包——Linux 用 `NAudio.Alsa`（`AlsaOut`，仅 Linux 目标定义 `HD2_AUDIO_ALSA`），Windows 保持 `NAudio.Wasapi` + `NAudio.WinMM`。`NAudio.Alsa` 运行期 P/Invoke 系统 `libasound.so.2`、不随包分发，目标系统需装 `libasound2t64`（Ubuntu 24.04+）或 `libasound2`；默认 PCM 通常由 PipeWire/PulseAudio 的 ALSA 插件接管，因此无硬件声卡的虚拟机（`/proc/asound/cards` 为空）也能打开并静默播放。`IsSupported` 只判断 Windows/Linux 平台、不探测设备；缺库或无设备时 `PlayAsync` 返回明确原因（`DescribeFailure` 翻译 `DllNotFoundException` / `AlsaException`）。来源：[NAudio.Alsa](https://www.nuget.org/packages/NAudio.Alsa)、[NAudio](https://github.com/naudio/NAudio)。

- **界面图标不要硬编码 `Segoe MDL2 Assets`**：该字体仅 Windows 存在，Linux 上 Avalonia 回退到系统中文字体后，私用区码点（如 `\uE768` 播放、`\uE769` 暂停、`\uE71A` 停止、`\uE767` 音量）会被映射成乱码汉字（音频预览曾显示为“跳”）。统一用 `controls:UtilityIcon`（`FASymbolIcon`，字体随 FluentAvalonia 打包，`FASymbol` 3.0.2 已有 `Play`/`Pause`/`Stop`/`Volume`）；ViewModel 只暴露语义化的 `Kind` 字符串（如 `PlaybackIconKind`/`PlayIconKind` 返回 `"Play"`/`"Pause"`），不要在 XAML 写 PUA 码点或 `FontFamily="Segoe MDL2 Assets"`。来源：[FluentAvalonia FASymbol](https://github.com/amwx/FluentAvalonia/blob/master/src/FluentAvalonia/UI/Controls/IconElement/FASymbol.cs)。

- **桌面打开目录用 `PlatformFolderLauncher`**：Windows `explorer.exe`（选中文件用 `/select,`），Linux `xdg-open`（`CreateRevealFile` 打开父目录）；不要再硬编码 `explorer.exe` 或用反斜杠拼接路径。

- **字体与图标**：默认字体链按平台（Linux 回退 Noto Sans CJK SC / Source Han Sans SC / WenQuanYi Micro Hei / Noto Sans / Ubuntu / DejaVu Sans）；Linux 打包图标与 Windows `src/HD2Mimnt.UI/Assets/app.ico` 同源（`packaging/linux/icons/` 的 256 PNG 直接取自 ico，其它尺寸由它缩放）。

- **测试平台化**：Windows 专属用例使用 `[PlatformFact("Windows")]`（共享源文件 `tests/HD2Mimnt.TestSupport/PlatformFactAttribute.cs` 链接到 Tests/UITests 各自编译，TestSupport 工程本身不引用测试框架）并加 `[Trait("Platform","Windows")]`；Linux 专属用例用 `[PlatformFact("Linux")]` + `[Trait("Platform","Linux")]`。平台无关用例不要加 trait。Linux CI 的 `linux-test-observation` 作业运行 `Platform!=Windows&Category!=Slow&Category!=Performance` 子集，D7 观察期 `continue-on-error: true`，只在告警层面暴露失败，稳定后再转为门禁。来源：[xUnit Traits](https://xunit.net/docs/getting-started/v3/parallelization)。

- **Linux 发布布局与打包**：`release.yml`/`dev-release.yml` 的 `build-linux` job 用 `dotnet publish … -p:HD2RuntimeIdentifier=linux-x64 -o publish/linux` 产出两种形态（框架依赖无 deps.json，自包含启用 `GenerateDependencyFile=true` 并经 `organize-selfcontained-publish.ps1 -RuntimeIdentifier linux-x64` 把托管程序集收进 `lib/`、改写 5 份 deps.json），再 `cp -R packaging/linux/. publish/linux/` 并 `chmod +x` 安装脚本与五个入口，随后由 `scripts/generate-app-manifest.ps1` 生成 `app-manifest.json`（逐文件记录相对路径、大小与 SHA-256；清单不列出自身），再由共用脚本 `scripts/verify-publish-layout.ps1 -PublishDir … -RuntimeIdentifier … [-SelfContained] -Version … -RequireManifest` 校验布局与清单（清单路径安全、大小/哈希与实际文件一致、文件集合一一对应；Linux 分支额外检查无 `.exe`/`WebView2Loader.dll`/`7za.exe`，含 `libe_sqlite3.so` 等原生库、`Tools/7zip/7zz`、`install.sh`/`uninstall.sh`/`.desktop` 模板/多尺寸图标，并在非 Windows 上校验脚本执行位），最后打包为 `HD2Mimnt-<ver>-linux-x64[-self-contained].tar.gz`。Windows job 同样在布局整理后生成清单并调用同一校验脚本。两个工作流的 `build` 与 `build-linux` job 是同一套逻辑的两份副本，改一处须同步另一处。来源：[dotnet publish](https://learn.microsoft.com/dotnet/core/tools/dotnet-publish)、[RID catalog](https://learn.microsoft.com/dotnet/core/rid-catalog)、[Semantic Versioning 2.0.0](https://semver.org/)。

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

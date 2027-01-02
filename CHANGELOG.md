# 更新日志

本文件记录已发布版本的变更摘要；发布时按版本追加，详细提交记录见对应 GitHub Release。

## 未发布

- `feat(platform)`：新增 Linux 桌面支持（首版面向 Steam + Steam Play / Proton）：构建与目标平台条件化、凭据 AES-GCM 本地保护、SkiaSharp 缩略图、7z Linux `7zz`、`statx` 文件身份与硬链接同卷判断、分离进程、Linux Steam 库与 Proton 前缀检测、路径大小写比较器 `PathComparer`、`/proc` Proton 进程识别、字体回退与不透明外观降级。
- `feat(linux)`：Linux 下 `nxm://` 协议通过 `.desktop` + `xdg-mime` 注册（不抢占已有默认处理器）；发布流水线新增 `build-linux`（框架依赖/自包含 `tar.gz`、布局校验、`packaging/linux` 安装脚本与应用图标，图标与 Windows `app.ico` 同源）。
- `feat(platform)`：Linux 首版明确不支持的能力给出显式提示：插件 Steam 采集权限、HellForge 集成与 CLI 命令、CPU 核心调度、插件 Web UI、音效预览、玻璃透明背景（自动更新自动安装已随后对齐，见上方 `feat(linux)` 条目）。
- `test(platform)`：新增 `PlatformFactAttribute` 与 `Platform=Windows/Linux` trait，`linux-build.yml` 增加观察期平台无关测试作业（`continue-on-error`）；架构守卫新增 Windows 原生 API（`DllImport`/`Microsoft.Win32.Registry`）白名单。
- `docs(platform)`：新增[平台适配与 Linux 桌面指南](docs/agent-guides/platform-and-linux.md)；README 增加 Linux 支持范围与已知限制说明。
- `fix(platform)`：修复 Linux 下 `HD2Mimnt.Cli`（及 Agent 管道探测）启动即因 `PipeProbe` 调用 `kernel32!GetFileAttributesW` 抛出 `DllNotFoundException`；Linux 改为探测运行时命名管道套接字 `CoreFxPipe_<name>`。`CliPipeProtocol.GetScope` 与 `BrowserProtocolHost.GetScope` 合并为同一实现（Linux 不折叠大小写、不加域前缀）。
- `fix(linux)`：`packaging/linux/uninstall.sh` 卸载时清理 `mimeapps.list` 中指向 `hd2mimnt.desktop` 的 `nxm://` 默认关联。
- `fix(linux)`：Linux 下关闭 Avalonia X11 的 D-Bus 全局菜单导出（`X11PlatformOptions.UseDBusMenu = false`），避免 GNOME Wayland 等没有 `com.canonical.AppMenu.Registrar` 服务的环境启动后产生 `ServiceUnknown` 未观察任务异常与错误通知。
- `feat(linux)`：Linux 下部署方式的“符号链接”按本地习惯显示为“软链接”（新增 `Options.SoftLink`，Windows 仍显示“符号链接”）；仅显示文案变化，枚举值、设置值与已保存的默认部署方式不变。
- `fix(linux)`：Linux 下清空 Avalonia X11 的 GLX 渲染器黑名单（默认含 `llvmpipe`、`SVGA3D`），避免无 GPU 加速的虚拟机/桌面回退 Skia 软件合成后模型预览（`OpenGlControlBase`）静默空白；GLX 初始化失败时仍回退软件渲染。
- `fix(preview)`：模型预览片元着色器改用非保留字 `dataSample`（原 `packed` 在 Mesa 下编译失败导致视口空白），Windows 渲染不受影响。
- `feat(linux)`：音频预览支持 Linux 输出：NAudio 升级到 3.4.0 并按平台拆分包（Windows 保持 `NAudio.Wasapi`/`NAudio.WinMM` 的 WASAPI→WaveOutEvent 路径不变；Linux 目标改用 `NAudio.Alsa` 的 `AlsaOut` 走系统 ALSA，需安装 `libasound2t64`/`libasound2`），音频预览不再在 Linux 显示“平台不支持”，缺少运行库或无可用输出设备时返回明确失败原因；关于页 NAudio 许可证更新为 MIT。
- `fix(linux)`：音频预览的播放/暂停/停止/音量图标改用 `UtilityIcon`（FluentAvalonia 内置 Fluent 图标字体），替换仅 Windows 存在的 `Segoe MDL2 Assets` 私用区码点；原先在 Linux 上回退到中文字体显示为乱码汉字。
- `feat(linux)`：Linux 支持应用自更新，与 Windows 体验对齐：按安装形态下载 `linux-x64` 的 `tar.gz`（框架依赖/自包含），解包到暂存目录并生成 POSIX `sh` 安装脚本；应用退出后脚本等待主进程退出、清理安装目录内的残留子进程、覆盖安装目录并校验完整性、重启应用后清理暂存与自身，日志留在暂存版本目录的 `apply-update.log`。安装目录不可写或缺少对应资产时仍提示手动下载。生成的 Linux 脚本统一使用 LF 换行（Windows 检出源码时 raw string 为 CRLF，会让 `/bin/sh` 解析失败）；版本号先做路径段安全校验（拒绝路径分隔符与 `..`），脚本对空路径、根目录与非数字 PID 做防御性退出检查；已在 Ubuntu 虚拟机实测完整替换与重启流程。
- `feat(update)`：发布包新增程序文件清单 `app-manifest.json`（CI 在布局整理后由 `scripts/generate-app-manifest.ps1` 生成每个文件的相对路径/大小/SHA-256，`verify-publish-layout.ps1` 逐文件复核并校验文件集合一致）；更新时校验清单与包内文件集合、拒绝写入安装目录内的用户存储根（便携布局），并对比已安装旧清单按哈希精准删除旧版本废弃程序文件（用户修改过的文件与存储根内文件保留、清理空目录），新清单仅在覆盖复制与完整性校验成功后换入安装目录；旧版本无清单时跳过清理、仅覆盖复制。
- `fix(settings)`：设置 → 外观 → 界面字体在语言版本刷新后丢失字体来源下拉、字体族下拉和预览卡片（Linux 启动语言检测时必现，其他平台切换语言也会触发）：`FASettingsExpanderItem` 同时绑定 `Content` 本地化文本与直接子元素，刷新时标题文本把控件块顶掉；界面字体项去掉冲突的 `Content` 绑定（与 Windows 现有布局一致），CPU 调度项同步修正同类隐患。新增切换语言后控件仍在可视树的回归断言。

- `fix(linux)`：加固 Linux 桌面安装/卸载脚本：`install.sh` 从 `HD2Mimnt.UI` 向上检查到 `/` 的属主与写权限（拒绝 `/tmp`、共享目录与组/其他用户可写目录，防止桌面入口 `Exec` 指向的程序被替换）、拒绝含控制字符的路径、字面 `%` 按桌面入口规范转义为 `%%`（运行期 `.desktop` 注册同步）、默认处理器改为精确匹配 `hd2mimnt.desktop`（原 `*hd2mimnt.desktop` 通配会误判第三方 `xxx-hd2mimnt.desktop`）、`.desktop` 改为临时文件原子替换；两脚本忽略非绝对路径的 `XDG_*` 变量；`uninstall.sh` 用 `sed -i --follow-symlinks` 保留软链形式的 `mimeapps.list`。

## 0.4.0-alpha — 2026-11-27

- `feat(plugins)`：新增纯网页插件与 WebView2 内嵌 UI，完善 Lua、混合插件和声明式界面运行时；已安装插件整包隔离到独立目录，按插件 ID 存储，卸载不影响源文件与私有数据目录。
- `feat(hd2cl)`：角色库与 MMD 导出支持 7z；成品可保留配色与选项缩略图，支持多选批量转换并合并头身拆分版本。
- `feat(import)`：完善模组导入选项与模型预览兼容性，支持三层嵌套选项及合集组件版本选择。
- `feat(preview)`：模型预览新增原生形变资源处理、部件目录与资源覆盖检查，并修复透明件显示。
- `feat(profiles)`：完善模组缺失清理、同 GUID 导入更新和本地版本内容对比。
- `fix(release)`：发布布局校验纳入 Agent 入口，修正 Codeberg 镜像推送流程。

## 0.3.3-alpha — 2026-11-26

- `feat(cli)`：CLI 重写为常驻服务端 + 薄客户端，命令域扩至 130 条，覆盖 GUI 全部可命令化功能；支持 `--async` 后台任务与机器可读命令清单。
- `feat(scheduling)`：新增 CPU 核心调度（性能核优先/严格亲和），支持 Win11 跨处理器组掩码与停车核心判定。
- `feat(mod)`：新增二分排查，分批启停并部署观察以定位冲突模组。
- `feat(hellforge)`：同步 0.5 集成（战争/分享设置、版本与语言状态）；自定义星球编辑仅覆盖阵营/子阵营/敌人组，其余操作仍需在官方客户端完成；模组列表按指纹缓存。
- `feat(updates)`：新增 Codeberg 镜像更新渠道与回退机制；自更新下载前可选备份数据库。
- `feat(db)`：数据库完整性守卫与恢复/迁移全程校验；新增 SQL 数据安全门禁流水线。
- `feat(ai)`：新增 Agnes AI 提供商。
- `fix`：修复修改模组选项后重部署撞 `DeploymentFiles.Id` 主键；全仓安全审计修复；发布说明改按 API 读取标签注解。

## 0.3.2-alpha — 2026-11-20

- `feat(hd2cl)`：导出压缩包名字追加 ▲，区分源 IAS 成品。
- `fix(hd2cl)`：修正骨骼调色板索引；支持超 2 GB 补丁边车。

## 0.3.1-alpha — 2026-11-20

- `feat(tags)`：用户自建标签与 `@标签` 搜索，支持多项取交集、与关键字组合及输入补全；标签颜色按名称全局共享。
- `feat(ui)`：导航栏显示部署概览（已部署模组、托管文件、未托管补丁数）；界面动效统一受外观设置开关控制。
- `feat(hellforge)`：专页分区布局与直添模组、联机模组码复制比对、模组同步后自动重启；HD2IAS 与依赖加载器的 Lua 模组参与同步。
- `feat(hd2cl)`：角色库与 MMD 支持导出 7z 压缩包。
- `build(release)`：取消单文件发布，托管程序集收进 `lib/`；发布产物不再生成 `deps.json`。
- `perf`：SQLite 启用连接池、离线快照合并发布、配置行集合就地刷新。
- `fix`：补丁含 Package 时仍按外观包导出；旧库缺列兼容；默认配置迁移跳过失效成员。

## 0.3.0-alpha — 2026-11-15

- 完整变更见 [`V0.2.2-alpha...V0.3.0-alpha`](https://github.com/TYHH100/HD2Mimnt/compare/V0.2.2-alpha...V0.3.0-alpha)。

## 0.2.2-alpha — 2026-11-10

- 完整变更见 [`V0.2.1-alpha...V0.2.2-alpha`](https://github.com/TYHH100/HD2Mimnt/compare/V0.2.1-alpha...V0.2.2-alpha)。

## 0.2.1-alpha — 2026-11-10

- `fix(profile)`：导入完成后联动刷新配置页模组列表。修复 Worker 子进程写库不触发主进程事件、导致新模组必须重启软件才可见的问题。
- `feat(ui)`：浅色主题窗口毛玻璃材质，默认系统丙烯酸，可选可调模糊的实时玻璃。
- `feat(theme)`：确保启动期主题在窗口创建前生效，避免首帧闪白。

## 0.2.0-alpha — 2026-11-09

自 0.1.0-alpha 以来的首个功能版本，累计 86 个提交、520+ 个文件变更。

- **插件系统补全**：命令贡献、AI 中介、声明式界面、Lua 与混合插件。
- **后台任务独立进程化**：校验、导入、部署、清理、模型/音频预览迁移到 Worker 进程。
- **部署重写**：当前状态对账 + 更新后自动增量部署；MDL3 原生伴生组件与 EAC 证书自动补装。
- **模型预览**：新增 GPU 视口与覆盖层，接入法线/遮蔽/粗糙度/金属度与线性空间光照；新增音频预览。
- **兼容性检查**：检查结果持久化、启动增量检查、一键修复、损坏补丁角标。
- **外观**：新增矿石风与 Helldivers 主题、外置字体支持。
- **应用内更新**：检查新版本并支持下载后自动重启安装。

## 0.1.0-alpha — 2026-10-25

- 首个 alpha 版本；提交记录见 [`V0.1.0-alpha`](https://github.com/TYHH100/HD2Mimnt/commits/V0.1.0-alpha)。

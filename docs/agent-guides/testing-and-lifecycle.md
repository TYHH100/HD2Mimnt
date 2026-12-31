# 测试与后台生命周期

运行构建/测试，或修改 TaskService、轮询、SQLite 生命周期、备份、日志及性能采样时先读本文件。

## 易错点与正确做法

- Repository 通过 `HD2MimntDbContext.OpenConnectionAsync` 取得本次操作独占的短连接，并用 `using` 释放；上下文不缓存连接，连接禁用池。初始化单独串行化，不在释放时切换日志模式、清空全局池或强制 GC。读取完整配置时，头部、成员与分隔符共用同一读事务快照。来源：[SQLite 并发访问](https://learn.microsoft.com/dotnet/standard/data/sqlite/database-errors)。

- 备份恢复使用 SQLite `BackupDatabase` 将已校验的临时库恢复到目标库，不关闭其它操作持有的连接，不覆盖活动数据库文件或删除其 WAL/SHM；恢复和设置写入仍共用设置闸门。来源：[SQLite 在线备份](https://learn.microsoft.com/dotnet/standard/data/sqlite/backup)。

- TaskService 的取消返回时必须已等待 Worker 清理和最终状态保存；启动与完成使用实际任务信号，不靠固定延时。强制终止后的进度不得再覆盖终止状态；退出取消并等待执行体。测试用可控清理信号验证等待关系，不能靠额外 sleep 使断言通过。来源：[任务取消](https://learn.microsoft.com/dotnet/standard/parallel-programming/task-cancellation)。

- 必须等待的页面联动使用返回 `Task` 的回调。事件触发的异步刷新交给可等待的串行队列，统一报告错误，并在退出与服务释放前排空。备份恢复命令等待页面刷新结束后才报告整体成功。来源：[异步返回类型](https://learn.microsoft.com/dotnet/csharp/asynchronous-programming/async-return-types)。

- 文件日志遇到 `IOException` / `UnauthorizedAccessException` 时只向调试输出报告，不再调用 `ILogger`，也不能把日志错误抛回业务调用链，否则 SQLite 保存失败会被日志异常替换。数据库保存失败仍须传播，不能发布新设置快照或成功通知；用数据库和日志同时只读、恢复可写后的重试回归。排查 SQLite Error 8 时记录实际数据库路径和 `SqliteExtendedErrorCode`，检查主库、WAL/SHM 与父目录，不能仅凭错误 8 认定文件只读属性或自动改权限。来源：[SQLite 返回码](https://www.sqlite.org/rescode.html)、[Microsoft.Data.Sqlite 数据库错误](https://learn.microsoft.com/dotnet/standard/data/sqlite/database-errors)。

- 日志记录级别在“设置 → 日志”保存到 SQLite，默认值按构建配置区分：`DiagnosticLogSettings.DefaultLevel` 在 Debug（开发版）为 `Trace`（全开，输出所有信息）、Release 为 `Warning`；设置页默认值必须用该常量，禁止另写死 `Warning`。显示筛选默认 Trace 且不改变记录级别。`ILogger` 筛选只读取 `DiagnosticLogSettings` 的内存快照，禁止在筛选回调读取 SettingsService/SQLite，避免设置服务记录日志时重入设置锁。读取日志从尾部限制条数和字节数，允许共享写入；多行堆栈合并为同一条，级别判断来自记录头，不搜索正文中的“错误”字样。来源：[.NET 日志筛选](https://learn.microsoft.com/dotnet/core/extensions/logging#configure-logging)、[FileShare](https://learn.microsoft.com/dotnet/api/system.io.fileshare)。

- Headless 实际点击验证在工具栏、弹窗等改变布局后，应先排空 Dispatcher、更新布局并调用 `CaptureRenderedFrame` 刷新合成命中场景，再执行 `InputHitTest` 和鼠标输入。单独 `UpdateLayout` 或 `RenderTargetBitmap.Render` 可能显示新位置却命中旧场景，不能据此误改业务绑定。来源：https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Headless/Avalonia.Headless/HeadlessWindowExtensions.cs

- UI 测试程序集默认关闭界面动效（`TestAppBuilder` 的 `AfterSetup` 与 `UiScope.CreateAsync` 的 `enableMotion=false`），需要动效的用例显式开启并在结束时恢复原值。原因：Avalonia 12 的命中测试基于合成器回读矩阵，浮层入场（缩放/位移）期间视觉位置与排版坐标不一致，按 `TranslatePoint` 得到的排版坐标点击刚打开的弹窗、抽屉会落空，表现为“按钮中心命中空”或点击后状态不变。保存外观设置的用例会把动效重新打开，`UiScope` 释放时恢复进入前的状态；真实使用中命中跟随动画后的位置，用户点哪儿就是哪儿，不受影响。来源：https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Avalonia.Base/Rendering/Composition/CompositionTarget.cs

- 部署清理的同步文件删除在后台执行。进度通过捕获 UI 上下文的 `Progress<T>` 回传，文件级更新限频，结束后的旧回调用本次操作标识拦截。部署/清理采用与导入一致的居中进度浮窗，不改成底部进度条；关闭浮窗仅收起显示，后台继续执行，顶部入口可重新打开，取消和退出须等待执行体结束再释放令牌和服务。回归用暂停的同步清理验证浮窗、收起后 UI 实际输入、跨页重新打开、取消保留追踪与重试。来源：[异步场景与 Task.Run](https://learn.microsoft.com/dotnet/csharp/asynchronous-programming/async-scenarios)、[Progress<T> 上下文](https://learn.microsoft.com/dotnet/api/system.progress-1)。

- 修改后先顺序执行 `dotnet build HD2Mimnt.slnx --no-restore` 和相关测试；共享 SQLite 输出的测试程序集已禁用类级并行，避免全局池清理互相干扰。
- 主套件分快速/慢速两层：SQL 时序门禁 10 类 + Worker 子进程 4 类共 14 个类标有 `[Trait("Category","Slow")]`。日常验证跑快速层 `dotnet test tests/HD2Mimnt.Tests --no-build --filter "Category!=Slow"`；提交前、慢层相关改动或排查时再跑全量或 `--filter "Category=Slow"`。给慢层新增用例必须同步加 Trait，否则快速层周期会被拖长；`scripts/run-sql-safety-tests.ps1` 按 FQN 过滤，不受 Category 影响。
- 分层规则由 `tests/HD2Mimnt.Tests/Architecture/` 的架构测试守护（`dotnet test tests/HD2Mimnt.Tests --no-build --filter "FullyQualifiedName~HD2Mimnt.Tests.Architecture"`）：Core 只能依赖 PluginSDK；PluginSDK 自包含；Infrastructure 不依赖 Application 与各进程宿主；Application 不依赖 UI 与进程宿主；PluginHost 不携带 Infrastructure/Application；Worker/Agent/Cli 不依赖 UI；UI 的 View/ViewModel 不直接访问 SQLite 与 DbContext。Application、UI 引用 Infrastructure 具体实现的存量记录在 `ArchitectureRules` 的基线里，**基线只允许缩减**：出现“新增越界类型”说明新代码越过了抽象层，应补 Core 接口或改走 Application 服务，不要把类型加进基线。测试失败信息会列出每个越界类型及其引用的具体实现。同一套架构测试还约束 `DllImport`/`LibraryImport` 与 `Microsoft.Win32.Registry` 只能出现在 `ArchitectureRules.WindowsNativeApiTypes` 白名单中，新增调用须先确认入口有 `OperatingSystem.IsWindows()` 守卫再登记白名单。
- 架构测试没有引入 NetArchTest（当前 NuGet 镜像无此包），用反射 + IL 解析自实现。扩展扫描器时注意：.NET Core 上 `OpCode.Value` 是内部紧凑编号而不是 IL 字节，真实编码取自 `System.Reflection.Metadata.ILOpCode`，操作数类型取自 `OpCodes`，两者按字段名关联（`Tail` 对应 `Tailcall`）；模块级编译器生成类型（匿名类型、闭包，名称以 `<` 开头）无法归属业务类型，扫描时跳过。`Scan_ResolvesEveryReferencedToken_True` 保证没有解析失败的令牌，该用例失败时其余规则的结论不可信。来源：[ECMA-335 指令集](https://learn.microsoft.com/dotnet/api/system.reflection.metadata.ilopcode)、[OpCodes](https://learn.microsoft.com/dotnet/api/system.reflection.emit.opcodes)。
- `HD2Mimnt.StabilityTests` 已删除（2026-11-21）：仅有的两个 5-10 分钟用例长期 `Skip` 手动跑，默认运行零贡献且无外部引用；需要长期稳定性验收时按 `HD2Mimnt.PerformanceTests` 的手动层模式搭建。同批清理了无 csproj 的 `HD2Mimnt.ModelConversion.Tests` 空壳目录（仅剩 bin/obj 残留）。
- SQL 数据安全门禁：`pwsh scripts/run-sql-safety-tests.ps1`（`-NoBuild` 跳过构建）顺序执行外键级联、删除顺序、并发删除、恢复被写锁阻塞、迁移候选库损坏等用例；恢复被锁阻塞的用例会等待约 5 秒 busy_timeout，属于预期耗时。故障注入使用触发器或真实锁，不用 sleep 猜测时序。
- CI 门禁：`.github/workflows/sql-safety.yml` 在 `dev`/`master` 推送提交时执行同一脚本；不做每日定时或 PR 重复触发。
- Linux 构建门禁：`.github/workflows/linux-build.yml` 在推送与 PR 上以 `-p:HD2RuntimeIdentifier=linux-x64` 构建 `HD2Mimnt.UI.csproj`，另有 `linux-test-observation` 作业以同一属性运行平台无关测试子集（`--filter "Platform!=Windows&Category!=Slow&Category!=Performance"`，UI 测试排除 Performance）；D7 观察期该作业 `continue-on-error` 只告警，稳定后再转为门禁。Windows 专属用例使用 `[PlatformFact("Windows")]` 并加 `[Trait("Platform","Windows")]`，不要只写 `if (!OperatingSystem.IsWindows()) return;` 让用例在 Linux 空跑通过。Linux 目标允许保留 CA1416 警告清单，新增的平台专属调用必须有 `OperatingSystem.IsWindows()`/`IsLinux()` 守卫或走 `Core/Platforms` 抽象。切回默认 Windows 构建前须重新还原（去掉 `--no-restore` 执行 `dotnet restore`），否则 `NETSDK1047`。

- 仅在实际需要时添加文档和测试，不用占位页面或“Coming Soon”文案冒充完成。

- 测试异步进度回调时不要用默认 `Progress<T>` 后立即断言，使用同步测试进度实现或显式等待回调完成。

- 可取消的排队任务要在后台执行体开始时再次检查状态，避免取消后被异步启动逻辑恢复为运行中。

- TaskService 的进度回调不能用并发异步写库；同一任务的进度、完成和取消状态必须串行持久化，避免 SQLite 行状态被旧进度覆盖。

- BenchmarkDotNet 会生成额外产物；基准完成后清理临时目录，并在报告中记录实际数据集规模和测量边界。

- 大数据性能验收不能只看测试通过、托管堆或全场平均/P95：图片需使用独立路径并等待实际解码，记录进程私有内存、分阶段输入延迟与最大停顿；Headless 截图耗时不能换算为桌面 FPS。批量写测试每轮交替状态，避免测成无变化操作；SQL 压力与 UI 联合测试需确认负载持续覆盖操作。复现与边界见[1 万模组实测](../reports/large-library-performance-2026-10-17.md)。来源：[SQLite 异步限制](https://learn.microsoft.com/dotnet/standard/data/sqlite/async)、[进程私有内存](https://learn.microsoft.com/dotnet/api/system.diagnostics.process.privatememorysize64)。

- UI 大数据验收使用 `HD2MIMNT_DATA_PATH` 隔离目录；开发工具测试模组必须有稳定的 `HD2Mimnt Test ` 名称前缀，清理时按前缀匹配，不能按用户模组路径或模糊目录名删除；导入源目录必须在每项完成或失败后清理。

- 性能采样脚本默认输出到 `%TEMP%\HD2MimntPerformance`；短时启动样本只能验证采样链，长时验收必须记录持续时间、采样间隔、数据集和 UI 操作范围，完成后删除临时输出。

- 托管堆采样只在显式设置 `HD2MIMNT_METRICS_PATH` 时启用，使用 `GC.GetTotalMemory(false)` 记录；不要在普通运行路径中无条件启动诊断定时器。

- 备份必须通过 `BackupService` 生成临时 SQLite 快照后再压缩，恢复前必须校验路径位于备份目录，并在覆盖当前数据库前要求确认。

- 应用设置由 `SettingsService` 通过 `ISettingsRepository` 保存到 SQLite `Settings` 表，`Value` 是保留类型的 JSON 文本。旧 `settings.json` 仅迁移一次，数据库已有键优先；导入与 `SettingsMigrations` 标记同事务提交，成功加载后才删除旧文件。不能只凭空表判断是否迁移，否则重置后残留 JSON 会复活旧值。新备份只含数据库；旧备份先在临时数据库导入其 JSON 并校验，再覆盖当前库，不能混入当前目录的旧 JSON。恢复覆盖与设置写入共用设置闸门，成功后重载并发布变化。来源：https://www.sqlite.org/lang_transaction.html 、https://www.sqlite.org/lang_upsert.html

- `Microsoft.Data.Sqlite` 的异步 API 实际同步执行，设置写事务在后台线程使用短连接；启动加载直接同步读取，禁止用 `Wait()` 等待会回到 UI 调度器的异步方法。短连接禁用连接池，避免备份恢复/目录搬迁时留下文件占用。数据库失败测试使用 SQLite 事务/触发器制造写入错误，不能再锁 `settings.json`。启动定位用的 `storage-locations.json` 负责在数据库打开前定位数据目录，不属于应用偏好设置。来源：https://learn.microsoft.com/dotnet/standard/data/sqlite/async 、https://learn.microsoft.com/dotnet/standard/data/sqlite/connection-strings

- 表结构演进没有迁移框架：`HD2MimntDbContext.InitializeSchemaAsync` 用 `CREATE TABLE IF NOT EXISTS` 建新表，历史新增列靠 `ALTER TABLE ... ADD COLUMN` 逐列补齐（补列前先查 `pragma_table_info`）。**新增列必须同时改 CREATE TABLE 和补列逻辑**，只改前者会让旧库升级后缺列。守护测试在 `tests/HD2Mimnt.Tests/Infrastructure/DatabaseSchemaTests.cs`：结构快照 `schema-snapshot.txt`（268 项）锁住当前列集合，历史补列清单 `HistoricalColumns` 删除后重新初始化必须全部恢复，另验证重复初始化幂等。新增补列时同步 `HistoricalColumns` 与快照文件，并在失败信息里确认旧库升级路径。初始化通过数据库旁的 `.init.lock` 文件锁跨进程串行化（释放后尽力删除），FTS 触发器重建使用 `BEGIN IMMEDIATE` 并在事务内复查，避免 UI 与 Worker/Agent 首次升级并发执行 DDL。来源：https://www.sqlite.org/lang_altertable.html

- `DeploymentTransactions` 是已移除的旧部署事务表，仍带指向 `Mods`/`Profiles`/`LogicalMods` 的无级联外键；当前版本不再读写，初始化在表非空时清空遗留行，避免删除模组或配置时触发 `FOREIGN KEY constraint failed`。`DeploymentStateMigrationService` 使用 `BEGIN IMMEDIATE` 先取得写锁再读取迁移，避免多进程同时启动时升级写锁遇到 `SQLITE_BUSY_SNAPSHOT`。

- 设置的同步读取不能等待跨越数据库 `await` 的写入闸门：保存续体等待 UI 线程、配置页刷新在 UI 线程等待读锁时会死锁。读操作使用最近一次提交的只读字典快照，写入/重置/恢复仍串行，数据库成功后整体发布新快照，再释放闸门并通知；失败不发布。回归用受控挂起写入验证读取立即返回旧值，并覆盖成功、失败及实际部署方式保存后的分类点击。来源：https://learn.microsoft.com/dotnet/csharp/asynchronous-programming/async-scenarios

- 日志页面只能读取有限的尾部记录，文件日志读取要允许共享写入；不要一次性把整个日志文件加载进 UI 内存。

- 插件 manifest 的解析和校验属于 `IPluginService`，View 只负责文件选择和权限确认，不要在 code-behind 中复制安装逻辑。

- SQLite 上下文串行初始化 schema，释放时只标记上下文已结束，后续打开连接应拒绝；已取得的独占连接由调用方释放。不要在生产 `DbContext.Dispose` 中调用全局 `ClearAllPools` 或强制 GC，否则会干扰并行测试和其他上下文的连接。

- `ModsFTS` 是 external content 的 FTS5 表，触发器中更新/删除必须用 `INSERT INTO ModsFTS(ModsFTS, ...) VALUES('delete', old...)` 再插入新值；直接 `UPDATE`/`DELETE` 会按内容表已更新的值反查旧词条，改 `Name` 为含数字/符号的名称（如 `MDL3 3.0.0-dev.52`）时抛 `SQLITE_CORRUPT`（Error 11），而 `PRAGMA integrity_check` 仍显示 ok。初始化只在触发器缺失或定义不匹配时重建并 `INSERT INTO ModsFTS(ModsFTS) VALUES('rebuild')`，定义匹配时零 DDL；索引缺词条会让后续写触发器报 `database disk image is malformed`，因此 `ModRepository` 的 Mods 写操作遇到 FTS 损坏错误会先 `rebuild` 再重试一次。回归见 `ModVersionHistoryTests.Update_WithNewManifestName_ReplacesTitle`、`ModFtsRecoveryTests`。来源：https://www.sqlite.org/fts5.html#external_content_tables

- Avalonia Headless 测试在同一进程只能进行一次 `AppBuilder.SetupWithoutStarting()`；新增窗口布局测试必须复用现有测试应用或拆分到独立测试程序集，不能再创建第二个 AppBuilder，否则会出现初始化冲突、资源缺失或测试宿主不退出。

- Avalonia Headless 测试的 `AppBuilder.SetupWithoutStarting()` 必须在测试宿主拥有的 UI 线程上初始化；若测试程序集并行发现或从错误线程触发静态初始化，可能出现 `The calling thread cannot access this object because a different thread owns it`，应先隔离该测试程序集/关闭并行后再判断业务代码是否回归。

- 共享 `bin/obj` 输出的构建和测试必须顺序执行；并行启动会锁定 Core 或 UI 程序集，产生误导性的 CS2012 文件占用错误。

- 运行中的 UI 或 Visual Studio 锁住常规输出时，可用 `dotnet build HD2Mimnt.slnx --no-restore -m:1 -p:OutputPath=<独立临时绝对目录>/` 保留现有 obj 并隔离输出；随后 `dotnet test <测试项目> --no-build --no-restore -p:OutputPath=<同一目录>/ --filter <相关用例>` 顺序运行。确认输出中的测试程序集路径与实际通过数量，不能将无测试执行的 exit 0 当作通过；完成后删除该临时目录。来源：https://learn.microsoft.com/dotnet/core/tools/dotnet-test

- 任务中心或其它覆盖层的自动刷新必须有明确的 Start/Stop 生命周期；关闭面板和应用退出时取消刷新令牌，并串行化加载，不能留下后台轮询或让旧快照覆盖新状态。

- 任务中心列表必须按 Id 原地合并快照（实体实现变更通知），不能每秒重建 `ObservableCollection` 或列表项对象：容器反复销毁重建会让进度条从 0 重新动画，表现为“界面一直在刷新、进度条乱跳”。合并只用一次集合替换之外的最小操作（属性赋值、`Move`），删除和排序按 Id 处理。

- 只有内存里存在执行句柄的任务才能流转实时状态：数据库里的 `Running`/`Waiting` 记录可能来自上次进程异常退出或终态落库失败，启动时统一收尾为终态，取消/强制终止对没有执行句柄的记录也必须直接写终态，否则任务中心会出现既取消不掉也终止不了的僵尸任务（按钮看起来可点，实际是空操作）。

- 任务完成事件必须在最终状态写入数据库并从运行任务集合移除后发布；UI 通知处理器只负责呈现结果和刷新视图，不能在事件回调中重新执行任务状态持久化。

- 进程 Worker（`HD2Mimnt.Worker`）必须与主程序读同一份数据目录：子进程通过继承的 `HD2MIMNT_DATA_PATH`/`storage-locations.json` 定位数据库，不能回落到默认 `%LOCALAPPDATA%`，否则隔离测试或存储搬迁后 Worker 会操作另一份库。新增 Worker 服务时在 `Program.ConfigureServices` 注册，不要在子进程里复制主程序的完整 DI。

- **跨进程写库不会触发主进程事件**：UI 的刷新全靠 `ModService.ModsChanged`、`ProfileService.ProfilesChanged` 等进程内事件，任务搬到 Worker 后这些事件在子进程里发布，主程序收不到。写入侧必须在批次结束后显式补发通知（如 `LibraryViewModel.ImportedModsChanged`，由 `MainWindowViewModel` 联动刷新配置页卡片、归属状态与冲突结果），否则表现为“提示成功但列表不变，重启后才看到数据其实已经进库”。导入完成还要刷新已打开的本地版本面板，不能只刷新卡片；Worker 同 GUID 更新已落盘的历史快照必须立即可见。新增 Worker 写库任务时同步补通知，并优先用回环宿主 + 独立服务图（独立 `ModService`/`ProfileService` 实例共用同一数据库）写回归用例，不要为单个用例冷启动真实子进程。

- 取消进程 Worker 必须立即转发：桥接（`TaskService.ProcessWorker`）要用令牌与完成回执竞速，先调用 `CancelWorkerAsync`（发送 Cancel 消息、等待宽限期、超时 Kill），再等待 Worker 清理并返回 `Cancelled`；只在 Worker 自然结束后检查令牌会让任务中心一直卡在“运行中”。来源：[任务取消](https://learn.microsoft.com/dotnet/standard/parallel-programming/task-cancellation)

- Worker 管道关闭但没有任何终态回执时必须判为崩溃（等待进程退出并读取退出码后 `SetCrashed`），否则 `WaitForCompletionAsync` 永久等待；同理，连接阶段失败、启动异常和 Worker 回传 Error 要分别映射为超时/失败，不能混成一个状态。管道帧读写统一用 `HD2Mimnt.Core.IPC.PipeFrame`，子进程侧的客户端也要用它（手写读取会短读截断）。来源：https://learn.microsoft.com/dotnet/api/system.io.pipes.namedpipeclientstream.connectasync

- 命名管道服务端不要用 `PipeTransmissionMode.Message`：对端卡死、不读管道时服务端 `WriteAsync` 会永久阻塞，取消消息根本发不出去（.NET 10 实测）。`PipeFrame` 已自带长度前缀分帧，主程序与 Worker 之间的管道统一用字节模式，并且发送取消消息本身也要有超时，超时直接进入 Kill 分支。来源：[NamedPipeServerStream](https://learn.microsoft.com/dotnet/api/system.io.pipes.namedpipeserverstream.-ctor)

- Worker 的“结果回执”与“进程清理”是两件事：监听循环先 `SetResult`，随后才在 finally 里杀进程、移出运行表。取消接口必须在回执后继续等待 `CleanupCompleted`，否则调用方（含任务中心）拿到 Cancelled 时进程仍在运行，`IsWorkerRunningAsync` 仍为 true。

- Worker 端批量作业单项失败不中断整体：逐项上报进度，结束时汇总 `PartiallyFailed` 与错误列表；主程序桥接先判 `PartiallyFailed` 再判 `Success=false`，否则部分失败会被误标为 `Failed`。

- 真实 Worker 进程的集成测试通过 `HD2MIMNT_DATA_PATH` 指向临时目录并在用例内初始化数据库；该变量是进程级状态，相关测试集合必须 `DisableParallelization`，并在结束时恢复原值、删除临时目录。宿主可执行文件路径、连接超时与取消宽限期在 `WorkerHostManager` 构造中可注入，便于用快速失败的程序验证连接超时。崩溃/挂起/优雅取消用 `tests/HD2Mimnt.WorkerStub` 替身进程验证（行为由 Command 的 `Arguments["Behavior"]` 指定），不要为测试往生产 Worker 里加休眠开关。来源：[xUnit v2 collection](https://xunit.net/docs/running-tests-in-parallel)

- 预览会话（`PreviewWorkerSession`）单独验证：真实 Worker 端到端用例用 `AppContext.BaseDirectory/HD2Mimnt.Worker.exe`（UI 引用 Worker 后会自动复制）加 `HD2MIMNT_DATA_PATH` 临时库，覆盖模型包、贴图解码与音频清单，并在关闭后断言 `IsRunning == false`；协议层用 WorkerStub 的 Preview 会话回显请求/事件。UI 测试默认注入本地 reader/播放器，避免每个预览用例都冷启动子进程；专门验证进程生命周期的用例才不注入。预览大块结果经临时文件传输，测试结束必须删除文件，Worker 退出时也会清理自己的会话目录。
- UI 测试里的 `HD2MIMNT_DATA_PATH` 必须覆盖整个 scope 生命周期，而不是构建完服务容器就恢复：子进程 Worker 是测试动作发生时才启动的，提前恢复会让它打开真实用户数据目录。需要注入阻塞式部署方法的 UI 测试改用回环 `IWorkerHostManager`（在本进程执行 `DeploymentWorkerTask`/`CleanupWorkerTask`），只有管道传输被替换，TaskService→Worker 任务的链路仍然真实。
- Worker 任务要用完整服务图：导入/部署/清理依赖 `SettingsService`、`ProfileService`、`DeploymentStateMigrationService`、`IDeploymentMethod`×3、IAS/MDL3 伴生与 `LoaderRegistry.Initialize`，与 `HD2Mimnt.Cli/HeadlessHost` 保持一致；启动时先完成部署状态迁移和配置初始化，纯校验任务可跳过这些写入。Worker 里不要用 `Progress<T>`（无同步上下文，顺序不可控），进度统一走 `WorkerProgressReporter`（同步发送 + 100ms 节流，首条必须送达，否则长任务首帧阻塞时 UI 一直停在不确定态）。
- Worker 不能弹窗：压缩包密码与 HD2IR 组件确认必须走 `Prompt`/`PromptResponse` 双向消息（`WorkerHost.PromptAsync` ↔ `WorkerHostManager` 的 `WorkerPromptHandler`）。主程序监听循环收到 Prompt 后要异步处理、不能 await 卡住循环（否则进度和取消都收不到），并发写管道要有发送闸门。没有 Handler 的 Worker 直接拒绝请求，业务按失败/取消处理。
- `DeployProfileAsync`/`ReconcileAfterModUpdateAsync` 不抛异常，失败与取消通过 `DeploymentResult.Status` 返回：Worker 任务必须按状态映射 Completed/PartiallyFailed/Cancelled/Failed，只看异常会把失败部署报成成功。
- 子进程写库不会触发主进程的 `ModsChanged`/`DeploymentsChanged` 事件；`TaskCompleted` 后要对 Import/Deployment/Cleanup 调用 `OfflineInteropService.RequestRefresh()`，否则离线快照停留在旧状态。导航部署概览还要按 Deployment/Cleanup 的任务终态刷新，不能只订阅 `DeploymentsChanged`；无论发起浮层是否抑制通用通知，都要刷新三项统计。来源：https://learn.microsoft.com/dotnet/standard/events/observer-design-pattern
- 发起方自己会提示结果的任务（`RunProcessTaskAsync`：导入/部署/清理浮层）用 `TaskCompletedEventArgs.NotifyUser=false` 抑制通用“后台任务已完成”通知；只有任务中心单独发起的任务保留通用通知，否则用户会同时收到两条重复提示。

- 强制终止任务必须与后台执行体的最终写入使用同一任务级闸门；先标记并持久化 `ForceTerminated`，后台取消回调不能覆盖终止状态，也不能重复发布完成事件。

- Avalonia 12 的 `Avalonia.Headless.XUnit` 依赖 xUnit v3，与现有 xUnit v2 单元测试分项目运行；UI 测试放在 `HD2Mimnt.UITests`，通过 `AvaloniaTestApplication` 复用宿主 UI 线程，不能给旧测试程序集引入第二套 xUnit。来源：https://www.nuget.org/packages/Avalonia.Headless.XUnit/12.0.3

- Headless 多用例合并运行若出现 `Cannot get KeyValueStorage on the idle test context`，先逐用例分进程、顺序运行以区分宿主上下文错误与业务断言失败；不得将隔离通过表述为合并运行已修复，也不要通过再创建 AppBuilder 绕过宿主。当前 Avalonia.Headless.XUnit 12.0.3 / xUnit v3 3.2.2 组合已复现此问题。来源：https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Headless/Avalonia.Headless.XUnit/AvaloniaTestRunner.cs
- **全量 UITests 本地运行已由用户裁定不可用（2026-11-21）**：`dotnet test` 全跑会在 idle test context 级联下秒挂（实测 219/229 用例 1ms 内基础设施失败），属 Headless 宿主故障而非业务回归。UI 改动验证 = `dotnet build` 0 错误 + 主套件 `HD2Mimnt.Tests`（快速层见上文）+ 用户真机验收；不要跑全量 UITests、不要为其修基线或建 worktree 对比，除非用户另行要求。

- `Microsoft.Data.Sqlite` 打开连接时默认启用外键约束（与原生 SQLite 默认相反）。聚合写入必须按外键依赖顺序（主行 → 包 → 组件 → 部署文件，`DeployableFiles.PackageId` 引用 `PackageSources`）并包在同一事务；仓储测试用临时库 + `InitializeDatabaseAsync()`，`DeploymentRecords`/`DeploymentFiles` 的外键要求先插入 `Profiles`/`Mods` 前置行。来源：https://learn.microsoft.com/dotnet/standard/data/sqlite/foreign-keys

- 聚合读取禁止逐父行子查询（N+1）：先取父行集合，再用 `SqliteBatching.BindInParameters` + `Chunk(500)` 批量 IN 装载子表并按归属列分组（批次查询须同时 SELECT 归属列，映射器不读它）。实测 500 模组聚合读取从 ~3.2s 降到 ~28ms。来源：https://learn.microsoft.com/dotnet/standard/data/sqlite/parameters

- "路径必须位于根内"与长度前缀管道帧是共享设施：新代码一律使用 `HD2Mimnt.Core.IO.PathGuard.IsInsideRoot/ResolveInsideRoot` 和 `HD2Mimnt.Core.IPC.PipeFrame`（含 ReadExactly 短读循环与 8MB 帧上限），不要手写 `GetFullPath + StartsWith` 前缀比较或第二份帧读取器。`LruCache` 构造可传驱逐回调释放原生资源（如 Bitmap），回调在锁外执行；预览加载的「串行化 + 取消代际」令牌（`AudioPreviewViewModel`/`ModelPreviewViewModel`）Cancel 后新加载仍可用。

- 管道探测超时易错点：`NamedPipeClientStream.ConnectAsync` 连接**不存在**的管道不会立即失败，而是等满超时才抛 `OperationCanceledException`（.NET 10 实测行为）。管理器未运行时这是每条 CLI 命令的固定开销——CLI 管道探测取 300ms×3 次约 1.3 秒封顶（`HD2Mimnt.Cli/Program.cs` 的 `TryConnectAsync`），勿调回秒级超时；管理器监听实例重建是毫秒级窗口，靠 3 次短重试覆盖而非单次长等。来源：https://learn.microsoft.com/dotnet/api/system.io.pipes.namedpipeclientstream.connectasync

- 包版本只在仓库根 `Directory.Packages.props`（CPM）声明，项目引用不带 Version；公共属性（net10.0/Nullable/ImplicitUsings）在 `Directory.Build.props`。升版本先确认目标版本已被缓存（新版本需联网）。运行项目不依赖 GDI+：图像缩放/PNG 编解码统一用 SkiaSharp（版本与 Avalonia 12 一致，Linux 原生资产仅在 Linux 目标引入），字体枚举走 Avalonia/SkiaSharp；`System.Drawing.Common` 9.0.0 只保留给测试工程生成/读取样本图片。来源：https://learn.microsoft.com/nuget/consume-packages/Central-Package-Management 、https://github.com/mono/SkiaSharp

- 平台兼容警告（CA1416）由 `Directory.Build.props` 按目标平台注入程序集级 `SupportedOSPlatform`（`HD2TargetOs`：默认 `windows`，Linux 目标为 `linux`）——Windows 目标不应新增 CA1416；Linux 目标的 CA1416 清单逐项在 Phase 1/2 收敛，新增平台专属调用必须有 `OperatingSystem.IsWindows()`/`IsLinux()` 守卫或走 `Core/Platforms` 抽象。
- 平台降级测试约定：`IAudioPlaybackEngine` 测试替身需显式给 `IsSupported`（UI 的 `FakeAudioPlayback` 默认 `true`）；`AudioPlaybackEngine(isSupported: false)` 可在任意平台覆盖不支持分支（消息为通用的“not supported on this platform”）。NAudio 3 按平台拆分包：Windows 目标引用 Wasapi/WinMM，Linux 目标（`HD2TargetOs=linux`）引用 `NAudio.Alsa` 并定义 `HD2_AUDIO_ALSA`，切换目标后建议核对 `deps.json` 中的 `NAudio.*` 只含本平台包；Linux 实机没有声卡时 ALSA 默认 PCM 仍可能由 PipeWire 插件接管（无声音但可打开/播放/停止）。验证 WebView2 隔离时构建 linux-x64 后检查输出目录不含 `Microsoft.Web.WebView2.Core.dll` / `WebView2Loader.dll`。`FileIdentityTests` 的硬链接用例在非 Linux 早退，真实 `statx`/`setsid` 行为须在 Linux 实机或虚拟机验证（可用临时控制台链接 Core/Cli 源文件自包含发布到虚拟机；虚拟机已装 dotnet SDK 时可直接 `dotnet run` 链接目标源文件）。涉及 Linux 路径拼接的断言必须用 `Path.Combine` 生成期望值（测试在 Windows 上跑时 `Path.Combine` 产出反斜杠，硬编码 `/` 会失败，真实 Linux 运行时为 `/`）。

- UITests 合并运行的 "Cannot get KeyValueStorage on the idle test context" 级联：机制是测试遗留延迟工作（window.Close 级联、未到期定时器）在 xUnit v3 idle 上下文执行并毒化 headless 宿主，且 xUnit 把上一测试的清理失败记到下一测试头上；`UiScope.DisposeAsync` 的 RunJobs 排空可消除确定性触发，但未到期任务仍偶发，新增 UI 测试应在断言完成后排空 dispatcher 并确保后台服务可释放。根治需 Avalonia.Headless.XUnit/xunit.v3 上游修复。来源：https://github.com/AvaloniaUI/Avalonia/blob/12.0.3/src/Headless/Avalonia.Headless.XUnit/AvaloniaTestRunner.cs

- 五个进程入口共享同一套发布布局：`HD2Mimnt.UI`、`HD2Mimnt.Agent`、`HD2Mimnt.Cli`、`HD2Mimnt.PluginHost`、`HD2Mimnt.Worker` 都是普通多文件发布（CI 自包含、本地框架依赖），入口 exe 与入口 dll、各自的 `runtimeconfig.json` 留在根目录，其余托管程序集（含自包含的运行时程序集）统一收进 `lib/`，两种形态包外观一致。子进程是独立进程，不能只拿到 apphost：直接复制 `$(OutDir)` 里的单个 exe 会让子进程找不到依赖；以项目引用方式发布（UI 工程引用全部子项目，发布列表会自动带上它们的入口文件）即可，不要再为子进程单独做单文件发布。单文件发布（`PublishSingleFile=true`）只产出一个 `HD2Mimnt.UI.exe`，四个子进程入口 exe 全部消失，而它们靠 `AppContext.BaseDirectory` 定位，绝不能用于本应用。原生库与内容目录由主项目发布目录提供。Agent 是 CLI 的常驻服务端（`serve`）与一次性兜底（`run-once`），必须带 `RuntimeIdentifier=win-x64`——原生库（e_sqlite3 等）只有按 RID 平铺到输出根目录 DllImport 才能找到（开发布局实测：无 RID 时原生库困在 `runtimes/` 子目录导致 SqliteConnection TypeInitializationException）。来源：https://learn.microsoft.com/dotnet/core/deploying/
- CLI 拉起分离进程（Agent serve / UI）必须用 `CreateProcessW(bInheritHandles: false)`（`src/HD2Mimnt.Cli/DetachedProcess.cs`）：.NET `Process.Start` 的 bInheritHandles=TRUE 会让子进程继承父进程**所有**可继承句柄（不只 std 三件），CLI 从 bash 管道/重定向环境启动时，常驻子进程持有管道写端会让上游永远等不到 EOF（实测挂死）；重定向三 std 不足以解决，必须整体不继承。Linux 分支（`StartLinux`）经 `/bin/sh -c` 将 0/1/2 重定向 `/dev/null`，再用 `setsid -f -- "$@"` 脱离会话；`arguments` 必须先经 `SplitArguments` 拆分并以 `"$@"` 传递，不要把它拼进脚本字符串。Ubuntu 26.04.1 实测：管道命令替换中父进程立即返回，父退出后子进程仍存活。来源：https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw 、https://www.man7.org/linux/man-pages/man1/setsid.1.html
- CLI 管道探测用 `PipeProbe.Exists`（`GetFileAttributesW(\\.\pipe\name)`，亚毫秒）：先判存在再 `ConnectAsync`（300ms 封顶），不要只靠 ConnectAsync 超时。帧解析后的 `JsonElement` 若在 `JsonDocument` 释放后使用会 NRE（池化内存），服务端读帧立即 `RootElement.Clone()`；带类型标记的帧（control/progress/prompt）序列化必须携带 `t` 字段（record 上加 `T => FrameXxx` 只读属性），缺 `t` 会被服务端当命令帧解析出 null Tokens（实测 NRE + daemon status 失败）。
- 两种发布形态都为 `lib/` 收纳布局，但依赖的解析机制不同，不要混淆：CI 用 matrix 并行构建 `--self-contained false` 与 `true` 两个包，本地 VS 发布（两个 pubxml）与默认 `-r win-x64 --self-contained false` 是框架依赖。框架依赖由 UI 工程 `MoveManagedAssembliesToLib` 在 `Publish` 之后把根目录顶层的托管 dll 与 pdb 移进 `lib/`（入口 dll 除外），不生成 deps.json，靠 `src/Shared/LibAssemblyResolver.cs`（通过 `Compile Include` 链接进五个入口项目）的 `[ModuleInitializer]` 注册 `AssemblyLoadContext.Default.Resolving` 兜底解析——找不到 `lib/` 时自动失效，不能挪到 `Main` 第一行，因为 JIT 编译 `Main` 时就会解析方法体引用的依赖。自包含则保留 deps.json：发布时加 `-p:GenerateDependencyFile=true`，再由 `scripts/organize-selfcontained-publish.ps1` 把托管 dll/pdb 收进 `lib/`、把 5 个 deps.json 的 runtime 路径改写为 `lib/` 前缀，宿主按清单定位程序集。自包含不能用解析回调兜底：入口依赖的 `System.Runtime` 等在 ModuleInitializer 执行前就要解析，宿主加载 coreclr 前还需要根目录的 `hostfxr`/`hostpolicy`/`coreclr`/`clrjit`/`System.Private.CoreLib.dll`——只移文件不改写 deps 会报 `Failed to run as a self-contained app: hostpolicy.dll not found`（2026-12 实测）。原生库（`e_sqlite3`、`WebView2Loader` 等）与卫星资源目录（`zh-CN/` 等）始终留在根目录：解析脚本从 deps.json 的 native 段动态收集原生库并保留，不硬编码名单。同一目录先后发布两种形态会残留污染，CI 发布前显式清空 publish 目录。来源：https://learn.microsoft.com/dotnet/core/dependency-loading/understanding-assemblyloadcontext 、https://learn.microsoft.com/dotnet/csharp/language-reference/attributes/general#moduleinitializer-attribute
- WebView2 仅 UI 引用：`Microsoft.Web.WebView2` 显式排除 `build/buildTransitive`，只引用 Core 程序集并把 `runtimes/win-x64/native/WebView2Loader.dll` 作为根目录 Content；不要让包自带 WPF/WinForms 引用或把 Loader 留在 `runtimes/` 子目录。真实页面验证依赖系统 WebView2 Runtime，缺失时只验证错误提示，不得把 Headless 通过当作原生渲染通过。来源：[WebView2 distribution](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)
- `deps.json` 按形态区分：框架依赖不生成（五个入口 csproj 的 `GenerateDependencyFile=false`，靠 `lib/` 解析器兜底，2026-11/12 实测移除后 UI/CLI 均正常）；自包含必须生成并改写（CI 加 `-p:GenerateDependencyFile=true`，脚本把 runtime 路径指向 `lib/`），否则宿主在根目录找不到收拢后的托管程序集。`runtimeconfig.json` 不能去掉：hostfxr 按 `<exe>.runtimeconfig.json` 固定文件名读取；自包含含 `includedFrameworks`、框架依赖含 `framework`。易错点：PowerShell 5.1 下 `@($null).Count` 为 1，CI 校验须用 `$config.runtimeOptions.PSObject.Properties.Name -contains 'includedFrameworks'` 判断属性是否存在，不能用 `Count -gt 0`。来源：https://learn.microsoft.com/dotnet/core/deploying/single-file/overview 、https://github.com/dotnet/runtime/issues/108814
- 发布体积易错点：`Infrastructure` 的 `Avalonia` 引用带 `ExcludeAssets="runtime"`（仅提供 `ImageCacheService` 的编译期 `Avalonia.Base` 类型），勿改为无排除的完整引用——否则 Worker/Cli 的发布闭包会被迫带上整套 Avalonia，体积放大约 4MB/个；同时也勿在 Worker/Cli 路径新增对图像服务的调用（运行时缺少 Avalonia.Base 会 `TypeLoadException`，图像服务实际消费方只有 UI）。来源：https://learn.microsoft.com/dotnet/core/deploying/
- 给发布流程挂钩子时挂在 `AfterTargets="Publish"`（当前收拢 `lib/` 的 `MoveManagedAssembliesToLib` 就是这么做的），不要依赖只与单文件相关的 `GenerateSingleFileBundle`：产物已最新时该目标会整体跳过，挂在其上的钩子不会执行。要在发布列表计算阶段增删项时应挂到 `GeneratePublishDependencyFile`，并按 `RelativePath` 而不是 `Filename` 匹配项目引用产生的 apphost。来源：https://learn.microsoft.com/visualstudio/msbuild/target-build-order
- 安装目录更新必须保证程序集版本整体一致：Worker/Cli/PluginHost/Agent 与主程序在部署链路上互相调用，更新时子进程（部署 Worker、CLI Agent 常驻、插件宿主）会锁定自己的 exe，覆盖复制中途失败会留下“lib 新 + 旧 exe”混杂目录，运行期表现为 `Method not found: ProfileService..ctor(...)`——部署在 Worker 进程执行，旧 exe 调用点绑定旧 ctor 签名、从 `lib/` 加载新依赖（2026-11-22 真机实例：lib v0.3.2.0 + Worker/Cli/PluginHost v0.3.0.0）。`apply-update.ps1` 已在等待主进程退出后停止安装目录内残留子进程、复制后校验暂存包每个文件都落位；手动覆盖更新也要完整复制全部 exe/dll，不能只挑部分文件。UI 启动时 `CheckAssemblyVersionConsistency` 扫描 `HD2Mimnt.*` 版本并告警，排查此类报错先对比安装目录各程序集 FileVersion。依据：用户部署报错截图与安装目录实测。

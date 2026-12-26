# 导入与资源识别

涉及 ModImportService、压缩包、TOC、Type ID、Hash、导入浮窗或开发工具测试模组时先读本文件；外部拖放事件另读 [UI 指南](ui-and-avalonia.md)。

## 易错点与正确做法

- GPU 资源量经 `ModGpuUsageService` 计算：沿用部署选项和数字补丁顺序，按 `(TypeId, ResourceId)` 覆盖，零 GPU 载荷也保留覆盖语义。纹理逐 mip 计算并核对 TOC/伴随，Unit 主数据不全算显存；未知、缺失或解析失败不显示 0，也不把不完整结果当下界。静态资源量与运行时显存、相对原版增量分开；口径及来源见 [GPU 资源量说明](../features/MOD_GPU_USAGE.md)。

- 游戏参考 Unit 的 TOC 尺寸可包含内部结束记录之后的填充，不能沿用模组重建的 `ending + 8 == TOC size` 条件拒绝参考。详细读取验证 `ending >= 0x60` 且 `ending + 8 <= TOC size`，另行检查 LOD 范围；索引仍保存原始 TOC 尺寸，保留资源读取上限和歧义判断。真实样本的结束记录后多 8 字节，版本读取成功不代表详细读取成功，回归须覆盖带填充参考的预览、修复与恢复。预览失败展示缺失、歧义或具体读取错误；版本/LOD 已一致的样本无动作是有效结果。来源：[旧管理器参考读取](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Services/VersionCheck/GameUnitReferenceReader.cs)，[Apache 2.0 许可证](../../src/HD2Mimnt.Infrastructure/ThirdParty/Helldivers2ModManager/LICENSE.txt)。

- DSAR 块大小不等于单次资源读取大小。真实 `bundles*.nxa` 存在约 857 MiB 的合法未压缩块，块表不能套用 Unit 的 64 MiB 读取上限；未压缩块按存储偏移随机读取所需区间，不能解除上限后仍整块分配。磁盘索引载入也须接受大块，继续校验文件范围、顺序和未压缩尺寸一致性。回归包含大块内 TOC/Unit 读取、缓存复用和分配量；合成小块通过后仍需真实归档构建验收。依据为本地实际块表与 [旧管理器 DSAR 读取](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Services/VersionCheck/GameUnitReferenceReader.cs)，原有 [Apache 2.0 许可证](../../src/HD2Mimnt.Infrastructure/ThirdParty/Helldivers2ModManager/LICENSE.txt)保留。

- 游戏参考数据复用必须保存 bundle 块表、包映射、过滤器与 Unit 定位，不能只保存“已构建”标志。索引放当前 CachePath，按安装路径及归档指纹失效，跨进程加载校验摘要；构建完成后再次核对归档再原子发布，失败/取消保留旧文件，但不将旧定位视作当前参考。版本、LOD 与伴随内容按请求读取当前游戏，不为缓存复制整份游戏资源。见[兼容性说明](../features/MOD_COMPATIBILITY.md)，来源：[File.Move](https://learn.microsoft.com/dotnet/api/system.io.file.move)、[SHA256](https://learn.microsoft.com/dotnet/api/system.security.cryptography.sha256)。

- 兼容性扫描与修复通过 `ModCompatibilityService`；“TOC 可读”或“库内多数 Unit 版本”不能证明游戏兼容。参考按 Unit ID 比较；缺失、歧义或索引不完整保持未确认。DSAR 映射偏移 0 为归档内 uint64、偏移 8 为 bundle 内 uint32，不能互换。完整 Unit 定位索引按归档指纹失效，句柄每次调用释放。伴随按条目 offset/size 校验，恢复须主内容一致且来源唯一；暂存复检用原伴随或恢复路径。自动迁移保留版本已匹配的作者 LOD，不将一个自定义 Unit 的判断扩散到整包。失败/取消回滚当前模组，完成后清除内容缓存。范围及许可证见[后端说明](../features/MOD_COMPATIBILITY.md)。
- 模型兼容性判定必须只取 Unit 类型（`0xe0a48d0be9a7453f`）参与游戏版本比较。Lua、IK 骨骼、动画、Wwise 音效等资源没有对应游戏模型参考时，显示为检测范围外或未确认原因，不能把整套模组压成未知，也不能生成模型修复动作；同一模组中有可比对模型时，只按已找到参考的模型决定版本是否匹配，缺失参考只作为详情说明。TOC `entry_index`、尺寸、伴随范围及 GPU 采样诊断不能覆盖模型版本结果；`HasBlockingIssues` 只用于结构诊断，修复仍须独立预览与复检。真实库曾有 24 个可运行模组因权重采样和条目序号等规则误报。UI 角标只标记模型版本不匹配，未知/检测范围外不使用同一警告角标。来源：[旧管理器 Unit 提取](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Services/VersionCheck/VersionCheckService.cs)、[资源类型目录](../../src/HD2Mimnt.Core/Resources/ResourceTypeCatalog.cs)、[Apache 2.0 许可证](../../src/HD2Mimnt.Infrastructure/ThirdParty/Helldivers2ModManager/LICENSE.txt)。

- 在线名称的资源 ID 与归档 ID 分开：HD2SDK friendlynames.txt 为十进制 ulong 资源 ID，archivehashes.json 为十六进制归档 ID，可能省略前导零；不能把归档护甲名直接赋给同数字 Unit。整表更新、原子保存，检查批次查询内存，失败保留旧表和原哈希。`0xA4CD36` 与十进制 `10800438` 是同一个版本，禁止当成两个 schema。来源：[hashlists](https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition/tree/main/hashlists)、[许可状态](../../src/HD2Mimnt.Infrastructure/ThirdParty/HD2SDK-CommunityEdition/LICENSE-STATUS.md)。

- HD2IAS data 的清单 GUID / sidecar 只能证明库条目身份，不能证明主补丁仍存在。状态检测须回读库内真实资源；未部署、停用和空 stream/GPU 伴随文件不能误报。缺文件仍保留身份供原位修复，同版本修复不能被旧数据库哈希的“未变化”分支跳过。见 [HD2IAS 管理](../features/HD2IAS_MANAGEMENT.md)，依据为用户反馈 data 缺失没有提示；格式来源：[官方发布仓库](https://github.com/Estecsky/HD2-Integrated-Armor-System)。

- 系统标识（IAS 2.0 / 角色库 CL / 双系统包）按目录客观标识符检测，不按名称或路径猜测：根 `hd2_dual_formats.json` 的 `formats.role` / `formats.ias2` 分别写入 `HD2CL` / `IAS2`；`IAS2/` 目录或 `LuaExtracted/mods/ias_port/ias_*.lua` 写入 `IAS2`；角色库工具生成的清单（仅 Name/Guid/Description，可含 IconPath/Version，没有 Author/ModVersion/Tags）配根目录 16–32 位归档 ID 的 `.patch_1`～`.patch_3` 写入 `HD2CL`。检测在导入时与 `ModService.RefreshSystemTagsAsync` 中只追加缺失标签，不改写作者 `manifest.json`、不删除已有标签；存量库用 CLI `mod refresh-system-tags` 补扫，库初始化也会自动补一次。来源：用户 2026-12-17 提供的三份样本（IAS 2.0、角色库成品、双系统包）。

- HD2IAS 系统 Lua 生成按运行包所选路线的模板与正文构建，分别验证原文件、规范化正文和最终源码哈希。用户提供的 1.4.0 Lua 样本是 184 字节索引之后的源码 envelope（版本 2），不能套用 Wwise 回调字节码的 192 字节布局；编译检查仅 loadbuffer，不运行系统 Lua。身份取清单声明并由最终源码哈希约束，自定义追踪放独立 sidecar。运行时匹配不代表已安装 data 包有效；运行时不能混入普通 HD2IR 角色导入，生成的纯 data 则通过 ModService 作为常规模组入库和更新，不直接部署游戏。按清单身份、sidecar 或严格单资源模块入口匹配原条目，更新保留 ID 与配置引用，不能按名称覆盖。格式及双路线离线验证见 [HD2IAS 管理](../features/HD2IAS_MANAGEMENT.md)。来源：[Lua C API](https://www.lua.org/manual/5.1/manual.html#luaL_loadbuffer)、[官方版本包](https://github.com/Estecsky/HD2-Integrated-Armor-System)。

- 重复导入不能只比较 ZIP 文件名或常规目录 Hash：旧包规范化会生成清单 GUID，HD2IR 映射含运行时 ID/时间。保留原 Hash 契约，另按作者元数据和完整文件内容判断重复，排除生成身份；检查与落库串行，拒绝后清理准备副本。判重身份必须持久化：导入时一次遍历同时算出 Hash 与判重指纹（`ModHashService.CalculateWithFingerprintAsync`），指纹存 `Mods.ContentFingerprint`，保留版本存在版本索引里；判重只比较持久化指纹和作者元数据，旧库条目首次遇到时补算并回填，不能每次导入重扫整个模组库内容（用户 2026-11-04 反馈大库“判重比对”卡住）。判重候选必须由 `IModRepository.FindContentCandidatesAsync` 按 `idx_mods_hash`/`idx_mods_content_fingerprint` 取回（内容身份命中行 + `Hash` 或 `ContentFingerprint` 为 NULL/空的旧行），本地版本索引靠 `.hd2mimnt-versions` 一次目录列举再按 ID 批量取行；不能退回 `GetAllAsync` 逐行 `Directory.Exists` 加读版本 JSON，那等于每次导入重扫整个库。SQLite 里多个混合 `OR` 容易放弃索引，按分支 `UNION ALL` 才能在查询计划看到 `SEARCH ... USING INDEX`；测试用 `ALTER TABLE Mods DROP COLUMN ContentFingerprint` 模拟旧库时要先 `DROP INDEX idx_mods_content_fingerprint`，否则删列被索引挡住。判重前移到复制入库之前（预检在暂存树算身份，重复包不再先拷一份再丢弃）的前提是身份等价性：判重指纹排开了只有库内才会写的 `manifest.json`、`hd2mimnt.json`、`.hd2mimnt-options.json` 和 HD2IR 映射文件，所以暂存树与库内副本的指纹始终相等；完整目录 `Hash` 只在“库内不改写身份字节”时才相等，合集选项树、仍内嵌扩展的作者清单规范化、外部管理器迁回这三条分支必须复制后按库内容重算。预检只是省 I/O 的优化，判重与落库仍要在同一把 `_importGate` 里按权威值再走一遍，否则并发导入会同时通过预检各存一份；进度区间随之固定为 32-37 暂存树哈希、38 预检、40-80 复制、84-89 库内重算与复检。原位改内容的修复流程（兼容性修复、SoundFix）必须同时清空 `Hash` 与 `ContentFingerprint`，否则判重会读到过期身份。版本保留与重复导入是两个独立默认关闭的选项；更新/切换统一走 ModService，保持 Mod/Profile 身份并在失败时恢复版本索引。见[本地版本说明](../features/MOD_VERSION_HISTORY.md)。来源：[SHA256](https://learn.microsoft.com/dotnet/api/system.security.cryptography.sha256)、[ALTER TABLE](https://sqlite.org/lang_altertable.html)、[SQLite OR 与索引](https://www.sqlite.org/lang_optimizes.html)。

- 导入没有作者清单的普通模组时，要把推断档案写入库内模组目录（`ManifestParser.SaveGeneratedToFile`），无子目录也生成基础档案，部署仍按“无选项”全量扫描；子目录推断出的选项默认启用（`DefaultEnabled = true`），选项弹窗不能一打开就全部未勾选。库加载回填时，已在库中且根目录没有 `manifest.json` 的推断模组会补写生成档案（旧推断的空 Guid 同时替换并落库）；旧导入写入的默认关闭清单按“结构与当前子目录一致且无编辑”恢复启用，已有生成档案同步重写；作者清单、合集/HD2IAS 自有选项和用户已保存的选择不受影响。生成标记 `GeneratedManifest` 写入 `hd2mimnt.json` 扩展，根 `manifest.json`/`hd2mimnt.json` 不参与目录哈希和判重元数据，保证同一内容从文件夹、复制或重命名压缩包导入仍同哈希并触发重复导入保护；否则随机 Guid 与来源名会让哈希和作者元数据比较同时失效。合集与 HD2IAS 已有管理器自有选项/映射文件，标准清单又无法表达 `OptionGroups`/`GroupId`，不能写根 `manifest.json`；作者清单保持原字节。升级无清单模组时同样写生成档案。来源：[旧管理器导入生成清单](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Services/ModManagement/ModService.Import.cs)、[IncrementalHash](https://learn.microsoft.com/dotnet/api/system.security.cryptography.incrementalhash)、[合集导入](../features/MOD_COLLECTION_IMPORT.md)。

- HD2IR 分类结果不等于可部署文件：前端通过 Application 生成库内独立副本和组件映射，组件选择复用配置选项，骨骼与补丁统一登记到原部署追踪；不能只保存 LogicalMod 名称就报告导入成功。作者双文件清单保持原字节，组件映射放独立元数据。嵌套组合需要确认时不得静默合并，更新包不能当作角色包部署。回归原包移除后的部署、独立配置选择及取消清理，见 [HD2IR 接入](../features/HD2IR_INTEGRATION.md)。来源：[Avalonia UI 线程](https://docs.avaloniaui.net/docs/guides/development-guides/accessing-the-ui-thread)、[任务取消](https://learn.microsoft.com/dotnet/standard/parallel-programming/task-cancellation)。

- HD2IAS 角色导入的最外层名称必须是导入的压缩包名或文件夹名，内层作者清单名称只用于组件标题，不能覆盖库条目名。外层封面按包层级从外到内解析（该包清单 `IconPath`，其次根级 preview / cover / thumbnail / icon 图片），内层组件图片只作组件卡片预览。生成的组件分组与选项树写入管理器自有 `.hd2mimnt-options.json` 并投影到数据库清单；作者 `manifest.json` 保持原字节，不能把生成选项写回作者清单。配置页一级列组件、二级配置组件内选项与子选项，保存后回到一级；没有生成分组的普通模组保持单级列表。来源：用户 2026-10-18 反馈与本轮回归，见 [HD2IR 接入](../features/HD2IR_INTEGRATION.md)。

- 先识别 HD2IR/HD2IAS。普通散装目录只有一个带清单的子目录时沿用单模组导入，多个带清单子目录组成一个库条目，保留一级组件和二级选项。生成的选项写入管理器自有文件和数据库，作者子清单保持原字节。命名、路径映射、回填和部署规则见 [合集导入](../features/MOD_COLLECTION_IMPORT.md)。

- 创建页导出 7z 使用随包 `Tools/7zip/7za.exe`，保留原版许可证及来源说明，并检查构建／发布输出；不能只改后缀或依赖用户安装 7-Zip。仅暂存生成的清单和 UTF-8 文件列表，不复制整个源模组；按所选 LZMA2 档位压缩，非零退出码（含跳过文件警告）不可发布。取消时终止并等待子进程，再清理本次暂存和临时包；真实 7z 测试覆盖重导入、各档位、文件占用及取消。来源：[7-Zip](https://www.7-zip.org/)、[许可证](../../src/HD2Mimnt.Infrastructure/Tools/7zip/License.txt)。

- 清单版本检测不能只看 `Version`：`Options` 含对象元素时即使缺失 `Version` 也按 V1 处理（Legacy 的 `Options` 仅字符串数组）。否则作者漏写 `Version` 的对象形选项会被按 Legacy 整体丢弃，部署回退“无选项”只扫根目录，子目录补丁整包静默跳过（2026-11-11 用户“测试 ▲”实测：配置已启用但 0 部署记录，提示却为无需重新部署）。回归见 `ManifestParserTests.ParseFromJson_ObjectOptionsWithoutVersion_TreatedAsV1` 与 `DeploymentServiceIntegrationTests.DeployProfile_ObjectOptionsWithoutVersion_DeploysIncludedDirectories`。

- 导入无清单模组时的生成格式由设置 `Manifest.ForceV1`（`SettingKeys.ForceManifestV1`，默认开启，设置页模组库区有开关）决定：开启按 V1 生成，子目录为可独立启用的选项；关闭按 Legacy 生成，子目录为互斥下拉项。库内既有 Legacy 清单不会自动转换，`ModImportService.UpgradeModManifestToV1Async`/`UpgradeAllModsManifestToV1Async`（单个/批量，批量带进度）也只在设置开启时执行，禁用设置即维持 Legacy 行为；历史数据回填共用同一设置判定。来源：`ModImportService.InferManifestFromDirectory`（`ModImportService.cs:850`）。

- 创建页的格式选择必须贯通打开、预览、保存和 ZIP 导出；Legacy 省略 `Version`，`Options` 写相对目录字符串数组，校验所选目录，不校验隐藏的 V1 草稿。两种格式的内存草稿切换时保留各自内容，打开清单后按真实格式恢复；不能只改 UI 标签或把旧格式写成 V1 对象数组。来源：[旧版创建页面](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/ViewModels/CreatePageViewModel.cs)。

- `manifest.json` 必须保持旧管理器原有标准，自定义作者、网站、模组版本、标签、默认启用和未知扩展字段写到同目录 `hd2mimnt.json`，不得增加扩展引用字段。使用 `ManifestPackage` 分离／合并和双文件保存，文件读取走 `ManifestParser.ParseFromFile[Async]`，不能只解析标准清单字符串而遗漏扩展。创建、导入、迁移、反向导出和开发测试数据共用这一边界；部署／清理排除扩展文件，加载器依赖检测仍读取原扩展声明。来源：[创建说明](../features/MOD_CREATION.md)、[旧版 V1 定义](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Models/V1ModManifest.cs)。

- V1 父选项只有 `SubOptions` 时可以不写 `Include`，按启用状态收集所选子选项的目录，不能因此丢弃整份清单的映射并只检查根目录；独立叶选项缺少 `Include` 与显式空数组仍区分。导入和迁移的预览优先读取清单 `IconPath`，以迁入后的模组目录解析并保存库内路径；来源管理器未额外提供图片字段时也要保留清单图片。历史预览为空或失效时按相同规则回填，保留仍有效的自定义封面。来源：已复现的白鲸、Plum、Beacon 等 9 份清单及 42 个缺少预览字段的迁移记录；[.NET 相对路径解析](https://learn.microsoft.com/dotnet/api/system.io.path.getfullpath#system-io-path-getfullpath(system-string-system-string))。

- 清单的可选字段类型异常不能让已解析的名称、选项和图片一起丢失：GUID 先按字符串检查，Nexus ModId 先检查 JSON 类型再尝试读取整数，非法或超范围值只忽略该可选字段。`Include: null` 与字段缺失一致，只有数组才构成映射，不能变成 `Include: []` 的明确无文件语义。来源：[JsonElement.TryGetInt32 类型及范围要求](https://learn.microsoft.com/dotnet/api/system.text.json.jsonelement.trygetint32)。

- 正向导入、反向迁回及往返后部署共用 `ProfileModOptionResolver` 的映射完整性规则；反向写入器不能独立要求父分组必有 Include，否则会清空子选项映射并错误添加根目录“全部文件”。预览图回退也需覆盖每种管理器读取器，包括 Echelon 的源清单 IconPath。来源：[迁移模块说明](../features/EXTERNAL_MANAGER_MIGRATION.md)。

- 反向迁回使用 Application 快照与原生写入器；预览和执行前校验目标数据指纹，复制后的模组指纹与预览一致才提交。元数据备份与真正发布项分别记录，写入失败只恢复已发布项，避免锁住尚未更新的文件时中断其余回滚和清理。目标管理器正常退出后才写入；SQLite 使用备份 API 复制旧库，不能覆盖非空 WAL。来源：[双向迁移说明](../features/EXTERNAL_MANAGER_MIGRATION.md)、https://learn.microsoft.com/dotnet/standard/data/sqlite/backup

- Echelon 的选项引用映射须与 HD2Mimnt 部署一致：只匹配 Include 目录直属补丁，不能用路径前缀递归包含未选变体。Legacy 子目录转换为一个互斥子选项；原生只有分隔符起点时，为显式短范围和空组添加结束条目。库组织配置须用持久化标记识别，不能凭显示名称猜测。来源：[原生格式与往返验证](../features/EXTERNAL_MANAGER_MIGRATION.md)

- 外部管理器迁移复用 Application 的导入和配置服务；模组身份包含管理器、源数据目录、源条目 ID 与准备后内容哈希，不能只按名称或作者 GUID 覆盖用户记录。文件、图片、标签、清单和哈希完成后才落库；成功项保留供重试，未提交副本在失败/取消时清理。普通配置有成员未成功迁入时整份跳过；默认配置只跳过未迁入成员并合并其余成员，避免少量失效目录导致默认配置为空。HD2MM 的 `ModGuids` 是缓存，只有不在源库且在配置及全局状态表中均无保存状态的删除残留才可过滤，并提示数量；不能把有状态的缺失成员静默丢弃。来源：[迁移模块说明](../features/EXTERNAL_MANAGER_MIGRATION.md)、https://www.sqlite.org/lang_transaction.html

- 来源默认配置映射到目标已有 `IsDefault` 配置，保留目标 ID、名称、默认保护和活动状态；HD2MM 认固定默认 GUID，Arsenal 认 `default` 键，Echelon 版本 2 只认唯一 `Default` 名称，不能猜第一份或活动配置。合并保留无关成员及分隔符，重算剩余成员范围；成员、选项、分隔符及迁移快照标记在同一事务提交，重复快照保留用户后续编辑，失败不能先留下成功标记。来源默认配置中未成功迁入的成员只跳过该成员并报告，其它成员仍合并，分隔符范围按剩余成员重算；普通配置仍整份跳过。来源更新后替换它先前迁入的成员及分隔符，不能把新旧内容快照同时留在默认配置中启用；旧库模组副本仍保留。来源：[默认配置合并策略](../features/EXTERNAL_MANAGER_MIGRATION.md)、https://learn.microsoft.com/dotnet/standard/data/sqlite/transactions

- 迁移清单时将未知包元数据保留在独立扩展 JSON；`Version` 只保存格式、`ModVersion` 在扩展中保存模组版本，Legacy 不写 `Version`。缺少 `Include` 与显式 `Include: []` 语义不同，不能序列化成相同结果。Echelon 按集合的真实文件路径复制到独立目录，有选项时只部署被引用集合，无选项才部署全部集合；选项排列须同时转换选择索引。来源：[来源格式及验证范围](../features/EXTERNAL_MANAGER_MIGRATION.md)

- 源部署方向与目标不同时转换完整分隔符成员范围；固定 Lua 成员归入现有固定区域，库分隔符用独立禁用配置保留组织关系。自定义排序导致分组成员不连续时报告不兼容并跳过配置，不能悄悄扩大分组。HD2MM 源库用只读短连接，禁止把源设置中的凭据写入迁移记录或日志。来源：https://learn.microsoft.com/dotnet/standard/data/sqlite/connection-strings 、[迁移模块说明](../features/EXTERNAL_MANAGER_MIGRATION.md)

- 冲突扫描的补丁索引按块读取并以有限容量 LRU 缓存完整解析成功的结果；缓存键校验路径、长度、修改/创建时间，不能缓存损坏索引或选项/部署顺序。资源聚合的唯一条目避免逐条分配展示对象，只为真实跨模组覆盖生成详情；保留同一模组多个补丁的最终覆盖语义。修改索引读取后覆盖跨块读取及 Unit 版本随机定位，取消时归还缓冲区。来源：https://learn.microsoft.com/dotnet/api/system.buffers.arraypool-1

- SharpCompress `ReaderFactory` 的流式格式不包含 7z；先按内容签名检测 7z 并重置流位置，再用 `ArchiveFactory.OpenArchive` + `ExtractAllEntries`，其它格式保留 ReaderFactory 以支持 tar.gz 等复合流。格式支持测试必须实际生成/读取该格式，不能用 tar.gz 通过来代表 7z 已支持，也不能只凭扩展名选择读取器。来源：https://github.com/adamhathcock/sharpcompress/blob/master/docs/FORMATS.md

- 无清单压缩包先按旧管理器语义拍平“唯一根文件夹且根上无文件、内部没有任何 manifest.json”的一层目录再识别：简装补丁包的补丁在同名子文件夹里，不拍平时会推断出无 `Include` 的 V1 选项，部署按“缺 Include 回退全量目录”只扫模组根直属文件，收集不到补丁导致整包被跳过。所有把子目录转成选项的清单写入端（导入推断、Legacy→V1 升级、合集映射）都必须写入指向子目录的 `Include`；V1 是多选开关，启用几项就部署几项。历史已导入、未编辑过的推断清单在加载时按同样规则回填并重写生成档案，作者清单的显式映射不得覆盖。部署侧的兜底只针对“全部选项缺映射且无子选项”的推断形态：除根目录和 `data/` 外按启用选项名进入子目录，防止未来新的写入端漏写映射时整包被静默跳过；`Include: []` 是明确无文件，不能套用兜底。带清单的包保持原结构，交给嵌套清单查找与 HD2IR/合集识别；HD2IR 检测按路径片段匹配对拍平不敏感，合集对唯一包裹层已有独立处理。来源：[旧管理器根目录拍平](https://github.com/TYHH100/Helldivers2ModManager/blob/test/src/Helldivers2ModManager/Services/ModManagement/ModService.Import.cs)。

- 整棵解压树没有清单时，外层压缩包不是模组，必须展开其中的嵌套压缩包再识别：内层包解到同名同级目录、拍平包内唯一包裹层、成功后删除原包，否则库内只会保存一堆内层压缩包，部署扫不到补丁（用户 2026-10-27 的“5 个 RAR”样本）。展开只针对压缩包导入的临时树，不删用户文件夹与迁移源，且只展开根目录与一层子目录、只跑一轮；`.hd2irpack.zip` 保持不展开，HD2IR 识别也要先于展开，否则所有内层包会被并成一个 HD2IAS 组件。展开出的补丁目录只作为合集组件（默认启用、整目录一个 Include），普通散装目录没有清单时不得改判合集，根目录自带补丁时也不按合集处理。来源：[SharpCompress 支持的格式](https://github.com/adamhathcock/sharpcompress/blob/master/docs/FORMATS.md)、[合集导入](../features/MOD_COLLECTION_IMPORT.md)。

- 开发工具批量生成启用状态也必须调用批量接口，不能通过 AddModToProfileAsync 与 SetModEnabledAsync 的逐条组合模拟批量操作。

- 开发工具生成测试模组必须通过 Application 层服务完成导入和删除；ViewModel 不得直接创建 manifest、复制模组或删除模组目录，临时源目录必须按每项完成/失败清理。

- 开发工具的批量生成、启用状态和清理命令必须传递 CancellationToken，并提供可见取消入口；Application 服务在每项操作前检查取消并保证临时源目录清理。

- Application 导入服务创建 Mod 时必须显式赋值 `ImportedAt`，初始创建/修改/导入时间使用同一 UTC 时间；实体默认日期不是有效导入时间。详情页转成本地时间显示，旧记录缺失时显示“未记录”，不能用修改时间冒充导入时间。来源：https://learn.microsoft.com/dotnet/api/system.datetime.tolocaltime

- 资源引用关系扫描由 `Core/Analysis/ResourceReferenceScanner.cs` 与 `Application/Services/Mods/ModResourceRelationshipService.cs` 负责：只读补丁主数据，只把明确来源聚合为依赖——Unit 材质表（0x70）→ 材质、Lua 真实 `require("模块名")` 调用的模块名哈希（仅匹配 Lua 类型资源）→ 模块。普通字符串 token、表项键名与 `myrequire` 等拼接标识符不按资源名哈希匹配；Lua 只解析 `require`、`0x`/十进制数字 token 与原始字节 ID，裸 16 位十六进制 token（HD2CL_MODEL_V1 等数据清单中的材质/贴图列表）不代表依赖。Lua 表项 `["mods/..."]=[=[...]=]` / `{...}` 是源模组自带模块实现（加载器兼容层），被 `require` 时不计外部依赖。材质→贴图与通用 ID 扫描会被原版共享资源覆盖误判，不参与依赖；源模组自身提供目标资源、目标材质被多个不同模组引用或提供者的材质被多个源模组引用（共享原版材质/前置）时忽略。配置范围按部署顺序取最终生效提供者，库页列出全部提供者。

- 加载器与共享渲染前置按资源提供与格式声明判定，不按模组名称猜测：提供 `mods/lc/ias_appearance/registry` 模块 ID 的是 IAS 运行时（引导包）；提供 `mods/hd2qm/runtime/ias/profiles` 模块 ID 或 Lua 正文以 `HD2CL_MODULES_V1`/`HD2CL_CORE_BOOT` 开头的是 HD2CL 运行时（如 HD2角色库核心）。消费者侧：Lua 正文以 `HD2CL_MODEL_V1` 开头为 HD2CL 模型；`ModSystemTagDetector` 的 `IAS2`（`hd2_dual_formats.json` 的 ias2 或 IAS2 目录/脚本）、Lua 正文以 `HD2-Addon:` 开头、`WorkflowType`/`Tags`/`.hd2mimnt-hd2ir.json` 含 `HD2IAS` 或 `require` IAS 注册表模块（未被自身捆绑排除）为 IAS 支持。HD2CL 模型需要 HD2CL 运行时，IAS 支持/HD2IAS 组件需要 IAS 运行时，两者都有时加载器二选一（`LoaderChoices`，被依赖侧 Kind=LoaderChoice）；运行时提供者自身不建立加载器或渲染前置依赖。共享渲染前置按材质父 ID（Material 0x18）推定：HD2CL 模型，或含 Unit 且所有材质父 ID 均为 0（无原版着色器模板的自定义材质）且非 HD2IAS 组件的模型，需要全局 `render_config`；纯 `render_config` 覆盖模组（无 Unit/Material）是提供者，配置范围取部署顺序最后生效者，库范围列出全部提供者。HD2IAS 组件包无根 manifest 时按 `.hd2mimnt-options.json` 的选项 Include 目录收集 `components/*` 补丁；`ReadLuaBodyPrefixes` 只读前缀时必须按已读长度剥离版本 2 的 8 字节 envelope，否则大脚本的格式前缀识别会失效。补丁引用结果按文件戳与 Lua 候选集合指纹缓存，关闭详情时取消分析。来源：用户 2026-12-26 提供的模型→材质包、HD2CL 加载器（HD2角色库核心 1.6）、Eku/REPI 二合一、黑丝龙娘样本及 dev/生产库只读验证。

- 模组库分类按 HD2SDK 的资源 Type ID 匹配，使用 `ResourceTypeCatalog` 与 `Mod.ResourceTypeIds`，不要按旧 `ModCategory`、中文名称或预览图扩展名猜测。一个模组可包含多种类型；未知 ID 保留原值。Type ID 使用 `ulong`，SQLite 持久化为固定 16 位十六进制字符串 JSON，不能转成有符号整数或浮点数。旧库只增加列，保留原分类和用户标签。来源：https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition/blob/main/utils/constants.py

- 读取 Stingray TOC 分类只需索引：magic `0xF0000011`，72 字节头部、32 字节类型记录、80 字节资源记录，资源 Type ID 位于资源记录偏移 8；先校验索引长度，再读取，保持只读并检查取消。未扫描用 null，已扫描无类型用空列表，损坏索引失败不能缓存成成功。来源：https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition

- 模组添加按钮和外部拖放共用导入浮窗及批次入口。阶段进度由 Application 服务报告，未知耗时步骤显示不确定进度；剩余数量包含当前未完成项。排队的 UI 进度回调须校验批次/文件是否仍有效，不能覆盖完成或取消结果；取消不得被通用异常处理吞掉，未落库副本须清理，已落库模组不能因缩略图取消被算作失败。来源：https://learn.microsoft.com/dotnet/standard/parallel-programming/task-cancellation

- 模组详情 Hash 通过 Application 的 `ModHashService` 调用 Core 的 `ModDirectoryHash`，导入与迁回复制校验共用同一算法：规范化相对路径按 Ordinal 排序，以路径长度前缀和完整文件 SHA-256 摘要生成目录指纹；导入自动生成的档案（扩展标记）不参与指纹；不能用文件名/大小或首尾快速指纹冒充内容哈希。新导入在复制入库前的暂存树上计算并支持取消（合集选项树、清单规范化、迁回这三条分支按库内副本重算，见上文判重条目）；旧记录只在打开详情时补算空值并保存，不能在加载列表时扫描整个库。来源：https://learn.microsoft.com/dotnet/api/system.security.cryptography.incrementalhash

- 密码压缩包不能共享静态 `ReaderOptions`：逐次创建并通过 Application 密码库提供候选；ZIP 采用显式 ZipArchive 的逐条提取，7z 采用 Archive API 的 ExtractAllEntries，其它复合流保留 ReaderFactory。密码重试使用独立暂存目录，失败清理后再尝试；7z 加密头部错误密码可能表现为 LZMA DataError。加密输出经 7-Zip 标准输入传密码，禁止将密码放入日志、命令行或包内清单；当前 ZIP 仅 ASCII 密码，Unicode 使用 7z。2026-11-02 起密码库的界面入口已下线准备重写，`ArchivePasswordService`、`PasswordAwareArchiveExtractor` 与 DPAPI 设置键数据仍保留并在导入时自动尝试，重写时不能把它们当死代码删除，新存储要负责兼容或迁移旧密文。行为、验证范围和许可证见[模组创建](../features/MOD_CREATION.md#密码库与加密压缩包)。来源：[SharpCompress 格式支持](https://github.com/adamhathcock/sharpcompress/blob/master/docs/FORMATS.md)、[7-Zip 参数解析源码](https://github.com/ip7z/7zip/blob/main/CPP/Common/CommandLineParser.cpp)。

- SharpCompress 版本不得低于 0.50.6：0.50.4/0.50.5 的 `SevenZipFilePart.IsEncrypted` 对无数据流的空文件（`Folder == null`）误判为加密，未加密的 7z 也会弹出密码框，且输入任意密码即可继续。判断压缩包是否真要密码必须以实际解压结果为准；升级该依赖后先跑 `SevenZipWithEmptyFile_ShouldExtractWithoutRequestingPassword` 回归测试。来源：[0.50.6 修复实现](https://github.com/adamhathcock/sharpcompress/blob/0.50.6/src/SharpCompress/Common/SevenZip/SevenZipFilePart.cs)。

- 音效修复的补丁包解析不得整包 `ReadAllBytes`：数百 MB 级 `.patch_*` 通过 `Package.Load(path)`（MemoryMappedFile 按需区间读取）访问，哈希用流式 `SHA256.HashDataAsync`；重建结果以 `MemoryStream` 传给 `SoundFixTransaction.StageAsync(Stream)` 落临时文件，恢复流程同样按流校验/搬运，任何阶段都不整包驻留内存。来源：https://learn.microsoft.com/dotnet/api/system.io.memorymappedfiles.memorymappedfile

- 模型预览解码补丁贴图（DXGI 98/99 即 BC7）时，alpha 通道不能无条件当作透明度：部分导出工具（常见于 VRChat 转 HD2 模组）把纯 RGB 内容编码成 BC7，alpha 平面接近全 0，游戏材质不采样 alpha 所以正常；预览若当真会把整块网格在 alpha 剔除后只剩碎片（2026-10-31 用户"本体"贴图实测 94.5% 像素 alpha=0）。解码后按"alpha≥128 的像素不足 1% 即视为无效 alpha 并整张回填不透明"归一化（`PatchResourceInspectionService.NormalizeDecodedAlpha`），镂空/半透明贴图有成片不透明或半透明区域不会被误伤。DXGI 记牢：95/96/97 才是 BC6H，98/99/100 是 BC7。
- 补丁 TOC 行的 `+60 streamSize` 不总是真实长度：有些导出器把该字段写成与 DDS 尺寸/格式相关的固定值（实测 `8f497be3` 的 `.patch_98` 中同尺寸同格式贴图完全相同，且远超 `.stream` 文件长度），此时若仍按 `StreamSize > 0` 选 `.stream`，所有贴图都会解码失败、官方模型显示成白膜。选载荷源必须先用 DDS 头与 `GetTopMipByteCount`/`ComputeMipChainByteCount` 计算 mip 字节数：先信任落在 `.stream` 范围内的显式 `streamSize`；否则 `gpu_resources` 范围完整且 `gpuSize` 足够容纳顶层 mip 时用 GPU；否则按 DDS 计算出的完整 mip 链长度切片读 `.stream`。回归见 `ModelPreviewTexturePayloadSourceTests`（两种异常字段布局都能解码），真实样本需确认每张被引用的贴图都返回非空像素。

- IAS/HD2CL 模型预览的部件切换必须保留完整备选分支，不能沿用普通预览的 100 万顶点预算导致后部选项被丢弃；HD2CL 只渲染顶层 `display_units`/`base`/`parts` 对应主体 Unit，排除 `views`/`first_person` 分区副本，否则隐藏 TP 部件后分区副本仍显示。IAS 受控 Unit 不把 culling/碰撞球自动提升为可见主体，只隐藏已验证的退化点几何与无材质箱体代理；真实低多边形部件保留，同一 Unit 同时有真实网格时仍隐藏辅助网格。顶点 UV 可能使用 `float4`（格式 3），读取器必须按其 16 字节布局解码前两个通道，不能把未知格式当成整条流失败。回归需逐项断言“选项 Unit → 解码网格 → Scene 集合”均变化，不能只看下拉框绑定。来源：`ModelPreviewPartCatalog`、`ModelPreviewMeshSelector`、`ModelPreviewPartCoverageTests`、`ModelPreviewVertexFormatTests`。

- 多级嵌套子选项（V1 `SubOptions` 递归）在解析与回写都须递归：`ManifestParser.ParseSubOption`/写盘只递归一级就丢失第三层叶子 Include，部署计划缺映射退回全目录扫描、整包静默跳过（表现同 2026-11-11「测试 ▲」漏 Version 问题）。老库条目检测用 `HasNestedSubOptions`（库快照有子选项但无第三层 → 盘上合并清单重解析自愈，落库后不再触发）；**测试夹具的库内 Manifest 必须是真正的两级**（子选项带 Include、无嵌套），否则自愈门槛不触发（Expected/Actual 差一即此坑）；`Convert.ToHexString` 只收 `byte[]`，字符串要先 `Encoding.UTF8.GetBytes`。作者 `manifest.json` 原字节不动，嵌套结构存在 `hd2mimnt.json` 扩展里（ManifestPackage 合并读取）。

- 贴图里"颜色 vs 材质参数"与"sRGB vs 线性"都**不能按 DXGI 格式判断**，只能按材质语义（2026-11-04 实测：游戏本体与模组共 178 张 BaseColor 中 137 张是 BC7_UNORM(98)、仅 27 张是 _SRGB 的 99；Nar/Mra 这些数据贴图同样大量是 98，格式无法区分两者）。正确依据是语义哈希的通道序，且**词序即通道序、双分量法线占 R+G**：`Nar`/`NormalXyAoRoughMap` = RG 法线、B 遮蔽、A 粗糙度；`NormalXyRoughnessOpacity` = RG 法线、B 粗糙度、A 不透明度；`Mra` = R 金属、G 粗糙、B 遮蔽，**与 glTF 的 ORM 顺序相反**；`BaseColorMetalMap` = RGB 颜色 + A 金属。凡 Alpha 承载材质参数的贴图必须走 `TextureInspectionItem.AlphaIsMaterialParameter` 跳过上一条的归一化：低粗糙度、无金属（A 整张近 0）与高透明玻璃都会被回填成"完全粗糙/全金属/全不透明"。颜色采样进线性空间计算光照、输出前编码回显示色（预览按 2.2 幂，与解码严格互逆，故无光照材质还原色不变）。通道序依据来自 [HD2SDK hashlists/texturetypes.txt](https://github.com/Boxofbiscuits97/HD2SDK-CommunityEdition/blob/main/hashlists/texturetypes.txt)（仅作名称查询，许可状态见 [LICENSE-STATUS.md](../../src/HD2Mimnt.Infrastructure/ThirdParty/HD2SDK-CommunityEdition/LICENSE-STATUS.md)），交叉验证为本地贴图逐通道统计（法线通道均值≈127 且低方差、遮蔽高均值大变化、粗糙度低方差）。

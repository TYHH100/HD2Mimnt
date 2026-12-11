# IAS 2.0 模型转换

把作者提供的护甲模型包转成标准 HD2MM 模型模组：成品导入管理器库后打 `IAS2` 标签，由 IAS 2.0 前置在游戏内作为装备外观使用。转换使用独立 Worker 进程，扫描与识别留在主程序。

## 实验功能开关

转换尚未完成实机调试，整体挂在「设置 → 实验功能 → IAS 2.0 模型转换」后面（`SettingKeys.Ias2ConversionEnabled`，默认关闭）。关闭时：

- 工具页左侧不出现「IAS 2.0 模型转换」分类（`MoreViewModel` 按 `tools.ias2` 屏蔽）；
- 模组库与配置页右键不出现「转换为 IAS 2.0 模型…」；
- 批量「转为 IAS 2.0 模型」按钮与命令都不出现、不执行。

开关保存后立即生效（`SettingsService.SettingChanged`），关闭只隐藏入口，不中断已在进行的转换。CLI 的 `ias2` 命令不受开关限制，便于调试。

## 两条转换路线

- **配对路线**（`RigPack`）：模组自带 IAS 成品骨骼包（`HD2IndependentRig` / `*.hd2irpack.zip` / `mod_group.json` / `*.isolation.ini`），按隔离路由把原版部件私有化，并生成 F4 自由外观树。工具页与模组右键入口都走这条。
- **普通替换路线**（`Ordinary`）：模型部件就是原版装备编号，直接用原版装备目录做 F4 外观，不需要骨骼包。
- 识别只看包内资源与文件，不凭模组名；`Ready` 表示已是成品，`Unsupported` 表示没有护甲 Unit 或含非外观资源。

## 配色模组：一次转换出互斥选项

很多作者把「同一个模型 + 多种配色」写成几个平级的 V1 选项，每项都带「本体 + 配套 + 一个配色目录」，另有两套配套按配色切换。直接全量扫描会撞上同槽位补丁与互斥目录校验，只能要求用户先选一个颜色——这是不合理的，因为用户要的是一次装好、随时换色。

处理方式（`Ias2OptionPlanner` + `Ias2OptionBranches`）：

1. 以清单所在目录为基准解析每项 `Include`，统计目录出现次数；所有选项都包含的目录是模型本体（`SharedFolders`），其余是该选项的差异目录。
2. 只扫共享目录进主补丁；每个差异目录单独打包成成品 `Material/1/N`。多个选项共用同一份差异（例如两套白色系共用一套配套）时只复制一次，选项的 `Include` 指向同一目录。
3. 差异里若含 Unit，沿用主补丁同部件的私有 alias 与 bones id，只替换内容——部署后按槽位覆盖，换色即生效。
4. 成品清单写 `Options[0]`（根目录 `Addon` 开关）+ `Options[1]`（父选项 `外观配色`，`SubOptions` 为各配色，默认索引 0）。选项缩略图从清单 `Image` 或分支目录 `icon.*` 复制到 `Material/1/N/icon.*` 并改写为成品内相对路径。
5. 判定刻意保守：清单没有这种结构、任一选项没有差异目录、所有选项差异完全相同、或差异目录含主模型没有的部件时，退回单分支/显式报错，不猜测合并。

已知限制：差异目录按作者原始补丁整份复制，不同配色重复打包同一批贴图时成品体积接近源模组（实测 FS-23 源 2.6 GB、成品 zip 595 MB、展开约 2.3 GB）。默认子选项固定为清单第一项，不回推源模组当前选择。

## CLI

```bash
HD2Mimnt.Cli ias2 candidates --json
HD2Mimnt.Cli ias2 inspect <ID|名称> --json
HD2Mimnt.Cli ias2 variants <ID|名称> --json
HD2Mimnt.Cli ias2 convert <ID|名称> [--variant 版本] [--name 成品名] [--rig-pack 骨骼包] [--folders 目录] --yes
HD2Mimnt.Cli ias2 export <ID|名称> <输出目录> [--variant 版本] [--name 成品名] [--rig-pack 骨骼包]
```

- `convert` 会导入模组库，并在存在活动配置时把成品加入配置、启用成品、禁用源模组；`export` 只写压缩包，不改库与配置，导出名末尾追加 `▲`。
- CLI 没有版本浮窗：合集模组（多个可转换版本）必须用 `--variant` 或 `--folders` 指定，否则直接报错并列出可用版本。配色模组不会因此被要求选颜色。
- 颜色不是版本：`ias2 variants` 对配色模组只返回一个版本。

## 分层

| 层 | 文件 | 说明 |
| --- | --- | --- |
| Infrastructure | `ModelConversion/Ias2/Ias2Converter.cs` | 输入识别与路线分派 |
| Infrastructure | `ModelConversion/Ias2/Ias2OptionPlanner.cs` | 清单选项 → 共享目录 + 差异目录 |
| Infrastructure | `ModelConversion/Ias2/Ias2OptionBranches.cs` | 差异目录打包、Unit 私有身份重写、选项缩略图、清单 `Options` 与成品写出/校验 |
| Infrastructure | `ModelConversion/Ias2/Ias2PairedConverter.cs`、`Ias2OrdinaryConverter.cs` | 两条转换路线的编译与写出 |
| Application | `Services/Hd2IAS/Ias2ConversionService.cs` | 候选扫描、拉起 Worker、导入成品、配置切换、导出 |
| Worker | `Worker/Ias2ConversionWorkerTask.cs` | `Ias2Conversion` 任务 |
| UI | `Ias2ViewModel.cs`、`Ias2VariantSelection.cs`、`Ias2View.axaml` | 工具页、版本选择与转换前置判断 |
| UI | `SettingsView.axaml`、`SettingsViewModel.cs` | 实验功能开关 `Experimental.Ias2Conversion`（默认关闭） |
| CLI | `Application/Cli/CliHandlers.Integrations.cs`（`Ias2`） | `ias2` 命令域；Agent 侧需注册 `IIas2Converter` / `IIas2ConversionService` |

## 易错点

- 清单 `Include` 相对**清单所在目录**，不是模组根；`components/1/manifest.json` 里写的是 `本体`、`配色/白红`。按根解析会全部落空而误判为「无配色结构」。
- 差异目录必须整体打包：本仓库样例中 `配套/01` 与 `配套/03` 各含 3 个 Unit，其中 1 个内容不同；只把纯材质目录做成选项会沿用错误模型配套。
- 分支 Unit 的私有 alias 必须与主补丁一致（同 `entry`/类型/键），否则部署后覆盖不到主补丁的私有部件，表现为换色无效。
- 分支边车只在源模组带过时写；凭空补 `.stream` 会让游戏读到不存在的资源。
- 导出压缩包的根层直接是 `manifest.json`，不能多包一层同名目录，否则重新导入会被当成合集。
- `Ias2Source` 同槽位检查按「扫描范围」判定：已按选项切分的目录集合才能放宽合并，不要全局放开，否则真冲突会被静默覆盖。
- CLI 与 GUI 共用同一服务：Agent 若没有注册 `IIas2Converter` / `IIas2ConversionService`，`ias2` 命令会报 "No service for type …"。
- 新增 IAS2 入口必须同时检查实验开关：`LibraryViewModel` / `ProfileViewModel` 的 `IsIas2ConversionEnabled` 要并入 `HasIas2Selection`，右键菜单与命令各自兜底；工具页分类由 `MoreViewModel.ApplyUnavailableEntries` 屏蔽。只藏按钮不挡命令，开关关闭后残留入口仍会改写模组库。

## 验证

- `Ias2OptionPlannerTests`：组件清单三类配色结构、`SubOptions` 清单忽略、差异相同不算配色、选项无差异不算配色、无清单返回 null。
- 实验开关：`SettingsViewModelTests.ExperimentalCategory_ShouldDefaultOffAndPersistToggle`（默认关闭、保存、重置）、`ToolCategories_UnavailableEntries_ShouldHideAndRestoreWithoutLosingHiddenState`（分类屏蔽与入口自定义叠加）、`EntryCustomizationUiTests.ExperimentalIas2_ShouldHideToolCategoryUntilEnabled`（工具页分类随开关出现/消失）。
- 真实模组 `FS-23`（7 种配色）经 `ias2 export` 转换通过：不再要求先选颜色；成品清单为根开关 + `外观配色` 互斥组（7 项，缩略图指向 `Material/1/N/icon.png`）；`配套/01`、`配套/03` 各只打包一次，7 个配色目录各自独立；分支 3 个 Unit 的 id 全部落在主补丁的私有 Unit 集合内。游戏内换色与外观仍待实机验收。
- `[物理重置]Moe TwilightGlint B-08 轻装枪手` 与 `FS-23` 在 HD2CL 侧均只规划单一版本，可作为「不拆版本」的对照。

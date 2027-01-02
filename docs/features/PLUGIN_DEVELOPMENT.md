# 插件开发指南

本文描述当前**已实现并可用**的插件能力。归档文档中的 Phase 17 记录描述的是设计目标，执行链路以本文与源码为准。

## 1. 能做什么

| 能力 | 状态 | 说明 |
|---|---|---|
| 生命周期 | 可用 | `IPlugin.InitializeAsync` / `ShutdownAsync`，宿主**首次执行命令时按需拉起**，见第 2 节说明 |
| 命令贡献（管理页） | 可用 | `IPluginCommand`，`placement` 缺省时在插件管理页生成按钮 |
| 命令贡献（模组右键菜单） | 可用 | `placement: "modContextMenu"`，右键模组卡片出现该命令，调用时附带模组元数据 |
| 私有存储 | 可用 | `IPluginStorage`，限制在插件数据目录内，防路径穿越 |
| 私有配置 | 可用 | `IPluginConfiguration`，存 `plugin.config.json` |
| 日志回传 | 可用 | `IPluginLogger`，经 IPC 写入主程序日志 |
| 受限 AI | 可用 | `IPluginAiClient`，需 `ai.use` 权限；插件**拿不到 API Key** |
| 独立页面 | 可用 | `ui.pages`，安装后作为导航项出现；默认声明式区块，也可用 `kind: "webView2"` 内嵌本地 HTML |
| 浮窗 | 可用 | `ui.dialogs`，可由功能菜单、模组库工具栏或页面按钮打开 |
| 功能菜单 / 工具栏入口 | 可用 | `ui.menus`，支持 `mainMenu` 与 `libraryToolbar` |
| 主题包 | 可用 | `ui.themes`，白名单设计令牌（颜色/圆角/字号），可一键还原 |
| Markdown 结果渲染 | 可用 | 命令返回的 Markdown 在结果窗口按格式渲染，可切换原文 |
| 纯网页插件 | 可用 | `kind: "web"`，只提供 WebView2 页面，无需 DLL 或 Lua |
| Lua 脚本插件 | 可用 | `kind: "lua"` + `script`，宿主内置解释器执行，无需编译 |
| 脚本 + DLL 混合 | 可用 | 脚本主控，`hd2.dll.call` 调用程序集里的命令 |
| 模组只读数据（1.6.0） | 可用 | `IPluginModAccess`（上下文与命令均可用）：列表/分类/标签/搜索分页（`mods.read`）、文件清单（`mods.files.read`）、TOC 资源清单（`mods.resources.read`） |
| 部署与档案只读（1.6.0） | 可用 | `IPluginDeploymentAccess`：档案列表、激活档案、当前部署记录、部署计划预览（不写文件）；需要 `deployment.read` |
| 归档与资源解析（1.6.0） | 可用 | `IPluginArchiveAccess`：读模组内文件（`mods.files.read`）、哈希（`mods.files.read`）、两模组文件比较（`mods.files.read`）、兼容性摘要（`mods.resources.read`）、资源类型目录（无需权限） |
| 事件钩子（1.6.0） | 可用 | manifest 声明 `events` 后收到 `mod.imported` / `mod.deleted` / `mod.analyze` / `deployment.pre` / `deployment.post`；通知型，5 秒超时且不阻断主流程 |
| 模型预览材质着色器（1.7.0） | 可用 | `modelPreview.materialShaderCommand` 指向一条已在 `commands` 中声明的命令；模型预览时宿主把材质与贴图清单交给插件，插件返回 GLSL 与贴图绑定，见 6.3 |

> 为什么界面扩展必须保持数据边界：插件业务程序集运行在独立进程，一旦让插件程序集加载进 UI 进程，它就能读取主程序内存中的 API Key，第 6 节的安全边界将完全失效。WebView2 页面同样只通过受限消息桥调用命令，不暴露宿主对象或密钥。

## 2. 最小插件

编译型插件 = 一个实现 `IPlugin` 的入口类 + 任意数量的 `IPluginCommand` 实现 + `manifest.json`。纯网页插件不需要入口类，见第 3 节。

```csharp
public sealed class MyPlugin : IPlugin
{
    public PluginManifest Manifest { get; } = new()
    {
        Id = "com.example.myplugin",
        Name = "我的插件",
        Version = "1.0.0",
        ApiVersion = PluginSdkInfo.Version,
        Assembly = "MyPlugin.dll",
        EntryType = typeof(MyPlugin).FullName!
    };

    public Task InitializeAsync(IPluginContext context, CancellationToken ct = default) => Task.CompletedTask;
    public Task ShutdownAsync(CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class HelloCommand : IPluginCommand
{
    public PluginCommandDescriptor Descriptor { get; } = new() { Name = "hello", DisplayName = "打招呼" };

    public Task<PluginResult> ExecuteAsync(PluginCommandContext context, CancellationToken ct = default)
        => Task.FromResult(PluginResult.Ok($"args={context.Arguments}"));
}
```

命令通过 `Descriptor.Name` 分发；宿主启动时扫描程序集内所有实现，manifest 只是**声明**，两者必须一致（声明有、实现无会被记录为警告）。

> **宿主启动时机（懒加载）**：应用启动、安装、启用插件都**不会**拉起插件进程，只有第一次执行该插件的命令（且所需权限已授予）时才启动宿主并调用 `InitializeAsync`。因此界面贡献（页面/菜单/浮窗）在安装后立即出现——它们直接来自 manifest 的静态解析，不依赖插件运行；而 `InitializeAsync` 里的日志要到首次使用才会出现，这是设计行为。不要在 `InitializeAsync` 里假设"应用刚启动"，也不要用它做必须开机执行的工作。

### 2.1 .NET Framework 4.8 开发

`HD2Mimnt.PluginSDK` 同时提供 `net10.0` 与 `net48` 两个目标。插件作者可以只安装 **Visual Studio 2022 与 .NET Framework 4.8 开发包（targeting pack）**，不需要安装 .NET 10 SDK。

> `net48` 插件仍由 `.NET 10 HD2Mimnt.PluginHost.exe` 加载，**不是**在 .NET Framework CLR 中执行。WPF、`System.Web`、Remoting 等 Framework 独有 API 不在兼容范围内；第三方依赖也必须能在 .NET 10 中加载。自动依赖解析覆盖入口所在目录与插件根目录中的托管 DLL，原生依赖不在自动解析承诺内。

官方插件模板与示例维护在独立仓库，默认目标为 `net48`，并提供 `net10.0` 构建与打包脚本；仓库入口见本项目 README 的插件开发说明。模板通过本仓库发布的 `HD2Mimnt.PluginSDK` NuGet 包编译，不引用主仓库源码。

插件包可以只放某个目标的输出目录，也可以同时包含两版：

```text
MyPlugin/
├── manifest.json
├── net10.0/
│   ├── MyPlugin.dll
│   └── 其它托管依赖.dll
└── net48/
    ├── MyPlugin.dll
    └── 其它托管依赖.dll
```

入口选择顺序为：根目录文件 → `net10.0/` → `net48/`。`runtime` 只是元数据，不参与目标框架选择。安装时记录实际选中入口的 SHA-256，因此不要只复制单个 DLL；应保留该目标输出目录所需的完整依赖。

## 3. 插件形态

插件有四种常见形态，共用同一套清单、权限与界面模型：

| 写法 | `kind` | 入口 | 适合 |
|---|---|---|---|
| 纯网页 | `web` | 无入口文件，只提供 `webView2` 页面 | 静态页面、布局工具、本地交互 |
| 编译型 | `dotnet`（缺省） | `assembly` + `entryType` | 需要强类型、复杂逻辑、第三方库 |
| 脚本型 | `lua` | `script`（`main.lua`） | 快速迭代、轻量逻辑、改完即生效 |
| 混合型 | `lua` + `assembly` | 脚本主控，DLL 提供底层能力 | 大部分逻辑用脚本写，重活交给 DLL |

`dotnet`、`lua` 和混合型运行在独立宿主进程中；`web` 不启动宿主进程。四者都通过 manifest 贡献界面，插件程序集不会进入 UI 进程。

### 纯网页插件（无需 DLL）

```json
{
  "id": "com.example.web-panel",
  "name": "网页面板",
  "version": "1.0.0",
  "apiVersion": "1.5.0",
  "kind": "web",
  "ui": {
    "pages": [{
      "id": "home",
      "title": "网页面板",
      "kind": "webView2",
      "entry": "web/index.html"
    }]
  }
}
```

目录中只需要 `manifest.json` 和网页资源：

```
WebPanel/
├── manifest.json
└── web/
    ├── index.html
    ├── styles.css
    └── app.js
```

`web` 插件不能声明 `commands`，也不会启动插件宿主。页面可以用普通 JavaScript 在本地完成交互；只有需要访问管理器数据、部署模组、读写插件存储或 AI 时，才改用 `lua` / `dotnet`，或添加混合运行时。完整示例见独立插件模板仓库的 `WebUiStatic` 示例。

### 3.1 目录结构

```
MyLuaPlugin/
├── manifest.json
├── main.lua          # 入口脚本
├── util.lua          # 可选，用 hd2.require("util") 加载
└── MyTools.dll       # 仅混合插件需要
```

```json
{
  "id": "com.example.lua-plugin",
  "name": "Lua 插件",
  "version": "1.0.0",
  "apiVersion": "1.4.0",
  "kind": "lua",
  "script": "main.lua",
  "assembly": "MyTools.dll",     // 可选，混合插件才填
  "commands": [
    { "name": "my-command", "displayName": "我的命令", "placement": "modContextMenu" }
  ]
}
```

脚本型插件的 `entryType` 不再是必填项；`assembly` 在纯脚本插件里省略即可。

### 3.2 生命周期

```lua
function on_load()            -- 可选，加载时调用；抛错会判定插件加载失败
  hd2.log.info("已加载")
end

function on_shutdown()        -- 可选，进程退出前调用
end
```

### 3.3 命令

manifest 里声明的每个命令都调 `on_command`，参数是宿主传进来的表：

```lua
function on_command(name, args)
  if name ~= "my-command" then
    return hd2.result.fail("未知命令：" .. tostring(name))
  end

  local mod = args.mod or {}       -- 从模组右键菜单触发时有 mod 表
  return hd2.result.ok(nil, hd2.ui.update("replace", {
    hd2.ui.markdown("## " .. tostring(mod.name)),
    hd2.ui.facts({ { label = "版本", value = tostring(mod.version) } })
  }))
end
```

返回值有三种写法：

| 返回 | 含义 |
|---|---|
| `hd2.result.ok(message, ui)` | 成功，可带文本与界面更新 |
| `hd2.result.fail(error)` | 失败，错误显示在管理器里 |
| 直接返回字符串 / 区块数组 | 字符串当消息，区块数组等价于 `replace` |
| 返回 `nil` | 视为“脚本没处理”，回落到 DLL 同名命令 |

### 3.4 `hd2` API 表

脚本能触达宿主的方式只有这张表，**没有 `io`、`os`、`debug`、`loadfile`、`dofile`、`require`、`package`，也没有网络与反射**。

| 命名空间 | 方法 | 说明 |
|---|---|---|
| `hd2.plugin` | `id` / `name` / `version` / `directory` | 插件身份信息（只读） |
| `hd2.log` | `info` / `warn` / `error` / `debug` | 写入主程序日志 |
| `hd2.storage` | `dir` / `read` / `write` / `exists` / `delete` | 插件私有目录内的文件 |
| `hd2.config` | `get` / `set` / `delete` / `keys` | 插件私有配置 |
| `hd2.ai` | `available()` / `chat(prompt, opts)` | 受限 AI；请求由主程序代发，脚本拿不到密钥 |
| `hd2.json` | `encode` / `decode` | 表与 JSON 互转 |
| `hd2.ui` | `markdown` / `text` / `heading` / `divider` / `notice` / `facts` / `list` / `input` / `actions` / `update` / `status` | 构造声明式界面 |
| `hd2.result` | `ok(message, ui, data)` / `fail` / `ui` | 构造返回值；第三个参数用于 WebView2 结构化数据 |
| `hd2.dll` | `available()` / `names()` / `has(name)` / `call(name, args)` | 混合插件调用 DLL 命令 |
| `hd2.mods` | `all()` / `get(id)` / `by_category(c)` / `by_tag(t)` / `search(q, opts)` / `files(id)` / `resources(id)` | 只读模组数据（1.6.0）：列表/详情/搜索需 `mods.read`，`files` 需 `mods.files.read`，`resources` 需 `mods.resources.read` |
| `hd2.deploy` | `profiles()` / `active_profile()` / `current()` / `plan(profileId?)` | 只读部署与档案（1.6.0，需要 `deployment.read`） |
| `hd2.archive` | `read(id, path, maxBytes?)` / `hash(id)` / `resource_type(typeId)` / `compatibility()` / `diff(leftId, rightId)` | 只读归档与资源解析（1.6.0） |
| `hd2.require` | `require("util")` | 加载插件目录内的 `.lua`，拒绝 `..` 与绝对路径 |

`hd2.mods` / `hd2.deploy` / `hd2.archive` 的返回值统一是 camelCase 表（与事件负载字段名一致）；查询不到时返回 `nil`，权限不足或主程序拒绝时抛出脚本错误（命令失败）。资源 Type ID 超过 Lua 数字精度，`resource_type` 请传十六进制字符串（如 `"0xcd4238c6a0c69e32"`）。`hd2.archive.read` 默认最多返回 256 KiB，最大可请求 1 MiB，超出部分截断并标记 `isTruncated`；二进制或非 UTF-8 内容按 Base64 返回（`isBinary = true`）。

`hd2.ai.chat` 成功返回文本，失败返回 `nil, 原因`：

```lua
local text, err = hd2.ai.chat("把这段说明压缩成三条要点：" .. mod.description)
if not text then return hd2.result.fail(err) end
```

### 3.5 混合编写：脚本调 DLL

`kind: "lua"` 且填了 `assembly` 时，宿主会在**同一个插件进程**里把该程序集按“命令库”加载（不实例化 `IPlugin` 入口），脚本用 `hd2.dll.call` 调用其中实现了 `IPluginCommand` 的类：

```lua
local result, err = hd2.dll.call("hybrid-digest", { text = mod.description })
if result == nil then return hd2.result.fail(err) end

local blocks = { hd2.ui.markdown("## 报告") }
for _, block in ipairs(result.ui.blocks) do   -- DLL 返回的声明式区块可直接并入
  table.insert(blocks, block)
end
return hd2.result.ok(result.message, hd2.ui.update("replace", blocks))
```

DLL 侧就是一个普通的 `IPluginCommand`，与编译型插件写法完全一致：

```csharp
public sealed class DigestCommand : IPluginCommand
{
    public PluginCommandDescriptor Descriptor => new() { Name = "hybrid-digest", DisplayName = "指纹" };

    public Task<PluginResult> ExecuteAsync(PluginCommandContext context, CancellationToken ct = default)
        => Task.FromResult(PluginResult.Ok("完成", PluginUiUpdate.Replace(
            new PluginUiBlock { Type = PluginUiBlockTypes.Facts, Facts = { new() { Label = "长度", Value = "…" } } })));
}
```

分工原则：**脚本负责流程与界面，DLL 负责脚本不擅长的重活**（哈希、二进制解析、原生互操作、CPU 密集计算）。脚本无法拿 DLL 做别的事——它只能按命令名调用，没有反射入口。

### 3.6 执行限制

- 单次命令默认 **30 秒**超时。Lua 状态机无法被安全中断，因此超时后宿主会把这次执行标记为失控，在回执发出后回收整个插件进程（与崩溃同一套处理），管理器侧看到的是明确的超时错误。
- 脚本串行执行：同一个插件进程内不会有两个命令同时进入 Lua 状态机。
- 脚本无法访问网络；需要联网的能力必须由宿主提供（当前只有 `hd2.ai`）。
- 模块加载限定在插件目录内，路径穿越会被拒绝并报错。
- **沙箱不提供 `pcall` / `xpcall`，脚本无法捕获运行时错误**：任何一次被拒绝的调用都会让当前命令以失败结束，无法在脚本内降级处理。需要“尝试失败就换路径”的逻辑时，拆成多个命令，让宿主逐次返回错误，不要在单个命令里假设可以 try/catch。`collectgarbage` 仍在但为桩实现（`count` 返回 nil），`_MOONSHARP` 仅暴露版本与平台元数据，无可调用入口。

### 3.7 只读数据能力与事件钩子（1.6.0）

编译型插件在 `IPluginContext` 与 `PluginCommandContext` 上都能拿到 `ModAccess` / `Deployment` / `Archive`，全部经主程序代理取数，宿主进程不直接访问数据库、配置或游戏目录：

| 接口 | 能力 | 权限 |
|---|---|---|
| `IPluginModAccess` | 列表 / 按 ID / 分类 / 标签、搜索分页 | `mods.read` |
| `IPluginModAccess` | 文件清单（相对路径） | `mods.files.read` |
| `IPluginModAccess` | TOC 资源清单 | `mods.resources.read` |
| `IPluginDeploymentAccess` | 档案列表、激活档案、当前部署记录、部署计划预览（不写文件） | `deployment.read` |
| `IPluginArchiveAccess` | 读模组内文件（默认 256 KiB、上限 1 MiB，路径越界与符号链接拒绝）、哈希、两模组文件比较 | `mods.files.read` |
| `IPluginArchiveAccess` | 兼容性摘要 | `mods.resources.read` |
| `IPluginArchiveAccess` | 资源类型目录 | 无需权限 |

权限细化（1.6.0）：`mods.read` 是模组只读总权限，安装时展开为 `mods.read`、`mods.files.read`、`mods.resources.read`、`deployment.read` 四项，安装后可在插件管理页逐项开关。事件钩子需要 `events.receive`，不会随 `mods.read` 自动授予。旧的 `mods.read` 声明保持兼容，但只会自动授予元数据读取；需要文件、资源或部署能力的插件应在 `requestedPermissions` 中同时声明对应细粒度权限（或保留 `mods.read` 让安装时展开后由用户勾选）。

`PluginModInfo.SourcePath` 自 1.6.0 起恒为空字符串，不再暴露宿主路径；需要读取内容请使用 `IPluginArchiveAccess.ReadFileAsync`。

事件钩子：manifest 声明 `events` 后，宿主事件以通知方式投递给插件（失败或超时只记日志与执行历史，不阻断导入、删除、部署）：

| 事件 | .NET 接口 | Lua 钩子 | 负载 |
|---|---|---|---|
| `mod.imported` | `IModPlugin.OnModImportedAsync` | `on_mod_imported(mod)` | `PluginModInfo` |
| `mod.deleted` | `IModPlugin.OnModDeletedAsync` | `on_mod_deleted(mod)` | `PluginModInfo` |
| `mod.analyze` | `IAnalysisPlugin.AnalyzeModAsync` | `on_analyze(mod)` | `PluginModInfo`；返回的 `PluginAnalysisResult` 摘要记入主程序日志 |
| `deployment.pre` | `IDeploymentPlugin.OnPreDeployAsync` | `on_pre_deploy(ctx)` | `PluginDeploymentContext` |
| `deployment.post` | `IDeploymentPlugin.OnPostDeployAsync` | `on_post_deploy(ctx)` | `PluginDeploymentContext` |

事件在后台队列分发，调用方（导入/删除/部署）立即返回；每个插件 5 秒超时（Lua 钩子 3 秒），超时后宿主进程被回收，下次命令按需重启。`mod.analyze` 在模组导入或更新完成后触发；`deployment.*` 在完整配置部署前后触发。插件正忙（正在执行命令）时事件会被跳过并记日志。事件投递要求插件已授予 `events.receive` 权限，未授权时跳过并记录日志，不会报错打断主流程。

## 4. manifest.json

字段大小写不敏感，枚举可用字符串（`"Sandbox"`）或数字，允许注释与尾逗号。

| 字段 | 必填 | 说明 |
|---|---|---|
| `id` | 是 | 稳定标识，反向域名或 GUID 均可（内部按字符串传递，不再强制 GUID） |
| `name` / `version` / `author` / `description` | 是 / 是 / 否 / 否 | 展示信息；`version` 需为 2–4 段数字 |
| `apiVersion` | 建议 | SDK 契约版本；主版本高于宿主会被拒绝安装 |
| `runtime` | 否 | 目标运行时元数据，如 `net10.0` / `net48`；入口实际按根目录、`net10.0/`、`net48/` 布局选择，纯网页插件可写 `web` |
| `permissionMode` | 否 | 初始权限模式：`Sandbox`（默认）或 `FullAccess`；用户可在安装确认与应用内插件管理页覆盖 |
| `requestedPermissions` | 否 | 权限标识列表，见下表 |
| `commands` | 否 | 命令声明，供界面在宿主启动前展示 |
| `ui` | 否 | 界面贡献：`pages` / `dialogs` / `menus` / `themes`；页面支持声明式区块与 WebView2，见第 5 节 |
| `kind` | 否 | `web`、`dotnet`（缺省）或 `lua`；缺省时按编译型处理，旧清单无需改动 |
| `script` | 脚本型必填 | 入口脚本（如 `main.lua`），必须是 `.lua` 文件 |
| `assembly` / `entryType` | 编译型必填 | 程序集文件名与入口类型全名；脚本型不需要 `entryType`，`assembly` 仅混合插件填 |
| `events` | 否 | 订阅的宿主事件列表（1.6.0）：`mod.imported`、`mod.deleted`、`mod.analyze`、`deployment.pre`、`deployment.post`；未知事件名会在安装校验时报错 |
| `modelPreview` | 否 | 模型预览贡献（1.7.0）：`materialShaderCommand` 指定材质着色器命令名，该命令也必须出现在 `commands` 中，见 6.3 |

权限标识（1.6.0 起按能力细化）：

| 权限 | 分组 | 说明 | 敏感/高风险 |
|---|---|---|---|
| `mods.read` | 模组 | 读取模组列表、详情、分类、标签与搜索结果（总权限，安装时展开为下列三项 + `deployment.read`） | 否 |
| `mods.files.read` | 模组 | 列出并读取模组内文件、计算哈希、比较两模组文件差异 | 否 |
| `mods.resources.read` | 模组 | 读取补丁 TOC 资源清单与持久化的兼容性摘要 | 否 |
| `mods.write` | 模组 | 创建/修改/删除模组（预留，宿主尚未提供） | 是 |
| `deployment.read` | 部署 | 查看档案、当前部署记录与部署计划预览 | 否 |
| `events.receive` | 事件 | 接收 `mod.imported` / `mod.deleted` / `mod.analyze` / `deployment.pre` / `deployment.post` 通知 | 否 |
| `storage.read` | 存储 | 读取插件专用存储 | 否 |
| `storage.write` | 存储 | 写入插件专用存储 | 是 |
| `config.write` | 配置 | 修改插件配置 | 否 |
| `network` | 网络 | 允许插件进程访问外部网络；OS 沙箱据此决定是否放行出站连接（宿主未隔离时无法约束联网） | 是（必须显式勾选） |
| `ai.use` | AI | 通过主程序代理调用 AI | 是（必须显式勾选） |
| `ui.theme` | 界面 | 用设计令牌覆盖主题配色 | 否 |

权限模式：`permissionMode` 与 `requestedPermissions` 只是开发者的**申请**，不决定安装结果——安装对话框一律默认沙盒，清单声明的 `FullAccess` 只显示为警示，必须由用户主动切换才生效；CLI `plugin install` 同样默认沙盒，只有显式带 `--full-access` 才以完全访问安装。用户在安装确认对话框与「设置 → 插件」的权限对话框中都可以把模式在 `Sandbox` / `FullAccess` 之间切换，并逐项开关权限。`FullAccess` 绕过权限列表检查，只有可信插件才应使用；切换到 `FullAccess` 前会二次确认，且不会改写已保存的逐项授权记录，切回 `Sandbox` 后仍按原授权生效。切换模式会停止插件宿主进程，下次执行命令时按新快照重启。开发者应在 `requestedPermissions` 中列出所需的最小权限集合。

> `ai.use` 是敏感权限：**任何模式下都不会随安装自动勾选**，必须在权限对话框中主动勾选。安装对话框支持逐项勾选，只授予勾选项；“仅本次允许”的授权只留在内存，重启后失效。`ui.theme` 用于应用插件主题，属于低风险外观权限，但同样受“只授予勾选项”约束。

### 命令的 placement

```json
{
  "name": "summarize",
  "displayName": "AI 摘要",
  "requiredPermission": "ai.use",
  "placement": "modContextMenu"
}
```

| 取值 | 出现位置 | 调用参数 |
|---|---|---|
| `pluginPage`（默认） | 设置 → 插件，插件卡片上的命令按钮 | 无 |
| `modContextMenu` | 模组卡片右键菜单 | `{ "mod": { "id", "name", "version", "author", "description" }, "text": "..." }` |
| `mainMenu` | 导航栏底部“插件功能”菜单 | 无 |
| `libraryToolbar` | 模组库左侧工具栏 | 无 |

别名 `mod`、`context-menu`、`menu`、`toolbar`、`library` 等会归一化为上述四种之一。未授权（缺少 `requiredPermission`）的命令在菜单中以禁用状态显示，并标注“需要授权”，不会静默消失。

模组上下文只包含展示信息：**不含文件路径，也不含任何密钥**。插件想读文件仍需 `mods.files.read` 与后续的 `IPluginArchiveAccess` / `IPluginModAccess` IPC 通道。

## 5. 界面：页面 / 浮窗 / 菜单 / 主题

插件的界面能力全部写在 manifest 的 `ui` 节点里，**插件程序集不会加载进 UI 进程**：管理器读取声明，用自己的控件或受限 WebView2 宿主渲染，交互结果再以命令调用回传给插件。这样插件可以加页面、加菜单、开浮窗、换主题，但始终接触不到任何 UI 对象或密钥材料。

```json
"ui": {
  "pages": [{
    "id": "ai-tools",
    "title": "AI 工具",
    "icon": "Plugin",
    "description": "把任意文本压缩成要点。",
    "blocks": [
      { "type": "markdown", "text": "支持 **Markdown** 与 `行内代码`。" },
      { "type": "input", "title": "文本", "input": { "id": "text", "multiline": true, "rows": 6 } },
      { "type": "actions", "actions": [
        { "id": "run", "label": "生成摘要", "style": "primary", "command": "summarize", "requiredPermission": "ai.use" }
      ]},
      { "id": "result", "type": "markdown", "text": "_结果会显示在这里。_" }
    ]
  }],
  "dialogs": [{ "id": "quick", "title": "快速摘要", "blocks": [ /* 同上 */ ] }],
  "menus": [
    { "id": "m1", "placement": "mainMenu", "label": "快速摘要…", "dialog": "quick", "requiredPermission": "ai.use" },
    { "id": "m2", "placement": "libraryToolbar", "label": "快速摘要", "dialog": "quick" }
  ],
  "themes": [{ "id": "midnight", "name": "午夜蓝", "tokens": { "accent": "#4C8DFF", "cardCornerRadius": "10" } }]
}
```

### WebView2 页面

需要自定义布局、Canvas、图表或前端框架时，把页面声明为 WebView2。入口必须是插件包内的相对 `.html` / `.htm` 路径；安装校验会拒绝绝对路径、路径穿越和不存在的入口。

```json
"ui": {
  "pages": [{
    "id": "dashboard",
    "title": "仪表盘",
    "icon": "Code",
    "kind": "webView2",
    "entry": "web/index.html",
    "keepAlive": true,
    "fillWindow": true
  }]
}
```

页面由管理器通过 Avalonia `NativeControlHost` + CoreWebView2 内嵌显示，HTML/CSS/JavaScript 不进入插件进程，插件 DLL 也不进入 UI 进程。对 `dotnet` / `lua` / 混合插件，宿主提供 `window.hd2.invoke`；纯 `web` 插件没有命令运行时，只能使用页面本地 JavaScript。

> 平台说明：WebView2 仅在 Windows 目标的构建中存在。非 Windows（Linux）构建下网页型插件页面显示“当前平台不可用”的占位说明，声明式插件页面与插件命令、权限流程照常可用；后续若接入 WebKitGTK 会另行更新本节。

```js
const result = await window.hd2.invoke('dashboard', { name: 'Helldiver' });
console.log(result.message, result.data);
```

调用会按现有 `IPluginService.ExecutePluginCommandAsync` 链路校验命令声明、权限、懒启动插件进程并写执行历史；同一插件的命令在服务层串行执行，避免宿主进程只有一个当前命令时互相取消。参数原样放在命令参数顶层，同时附加 `ui: { pluginId, surfaceId, actionId: "webView.invoke", values }`。命令可返回结构化 JSON：

```csharp
var data = JsonSerializer.SerializeToElement(new { title = "仪表盘", count = 3 });
return PluginResult.Ok("加载完成", ui: null, data: data);
```

Lua 插件使用第三个参数回传数据：

```lua
return hd2.result.ok("加载完成", nil, { title = "仪表盘", count = 3 })
```

`DataJson` 与消息、声明式界面一样经过密钥扫描。WebView2 页面默认 `"fillWindow": true`，填满顶部导航下方的内容区并隐藏管理器页头、页脚和状态栏；需要旧式标题/说明/状态栏时设为 `false`。默认页面切走时会释放 WebView2 控制器；需要连续编辑、保留 DOM/输入/滚动位置时声明 `"keepAlive": true`，管理器会隐藏但保留实例，插件停用、卸载或应用关闭时仍会释放。跨重启状态仍应写入 `IPluginStorage` 或 `IPluginConfiguration`。

安全与运行限制：

- 每个页面使用独立的 `.hd2mimnt.invalid` 虚拟源，只能读取入口所在目录；资源请求逐文件做根目录校验。
- 外链导航、子框架跨源、新窗口、脚本对话框、下载、权限请求、浏览器快捷键与默认上下文菜单均被阻止；HTML 响应带 CSP，远程脚本、样式、图片、字体和网络连接不可用。
- 不注册 .NET Host Object，只接受本虚拟源发来的 JSON 消息；消息上限 256 KiB，命令名上限 128 字符。
- Windows 需要 Microsoft Edge WebView2 Runtime。缺失时页面显示三语错误与“重新加载”按钮，不影响其它插件页面。
- WebView2 是原生子窗口，不能参与 Avalonia 的透明、变换和浮层合成；页面标题与状态栏仍由管理器渲染，网页内容应自行适配深色背景。

完整示例见独立插件模板仓库的 `WebUiDashboard` 示例，构建后安装其输出目录中的 `manifest.json` 即可。

### 区块类型

| `type` | 用途 | 主要字段 |
|---|---|---|
| `markdown` | 富文本，按 Markdown 渲染 | `text` |
| `text` | 纯文本段 | `text` |
| `heading` | 标题 | `text`、`level`（1–4） |
| `divider` | 分隔线 | — |
| `notice` | 提示条 | `title`、`text`、`tone`：`info`/`success`/`warning`/`danger` |
| `facts` | 键值对列表 | `facts: [{ label, value }]` |
| `list` | 条目列表 | `items: [{ text, detail, icon }]` |
| `input` | 输入框 | `input: { id, label, placeholder, value, multiline, rows }` |
| `switch` | 开关行：名称与说明在左，开关在右 | `title`、`text`、`input: { id, value: "true"/"false" }`、`actions` |
| `slider` | 滑条行：名称与说明在左，滑条与数字框在右 | `title`、`text`、`input: { id, value, min, max, step }`、`actions` |
| `actions` | 按钮组 | `actions: [{ id, label, icon, style, command, dialog, requiredPermission, submitInputs }]` |

### 交互与增量更新

按钮点击后，管理器调用 `action.command`，并把输入框内容一起放进参数：

```json
{
  "ui": { "pluginId": "...", "surfaceId": "ai-tools", "actionId": "run", "values": { "text": "用户输入" } }
}
```

`switch` 与 `slider` 的值也作为输入参与回传（开关是 `"true"/"false"`，滑条是数字文本）。
这两类区块带 `actions` 时，管理器会在**值变化时自动执行其中第一个带 `command` 的动作**
（开关立即执行；滑条在停止变化约 0.4 秒后执行），实现"值一改就落盘"：
滑动滑条、拨动开关都会以同样的 JSON 调用插件，不需要插件轮询。

`action.arguments` 里的静态参数会先铺底，`ui` 节点覆盖同名键。插件返回 `PluginResult.Ok(null, uiUpdate)` 即可刷新界面：

```json
{
  "ui": { "pluginId": "...", "surfaceId": "ai-tools", "actionId": "run", "values": { "text": "用户输入" } }
}
```

`action.arguments` 里的静态参数会先铺底，`ui` 节点覆盖同名键。插件返回 `PluginResult.Ok(null, uiUpdate)` 即可刷新界面：

```csharp
return PluginResult.Ok(null, new PluginUiUpdate
{
    Mode = PluginUiUpdateModes.Replace,   // 或 Append
    TargetId = "result",                  // 为空表示整个界面
    Blocks = { new PluginUiBlock { Id = "result", Type = PluginUiBlockTypes.Markdown, Text = md } }
});
```

若同时返回 `Message`，有 `Ui` 时作为状态栏提示；没有 `Ui` 时弹出结果窗口，**按 Markdown 渲染**，并可一键切回原文。

浮窗与页面行为一致：`action.dialog` 指向同插件另一个浮窗 id 即可在浮窗内继续跳转。

### 主题包（设计令牌）

主题只接受白名单令牌，值必须是字面量；未知键或非法值会被忽略并在应用结果中提示。插件无法注入样式代码或资源键。

| 类别 | 令牌 |
|---|---|
| 颜色 | `accent`、`accentStrong`、`surface0`–`surface3`、`border`、`borderStrong`、`textPrimary`、`textSecondary`、`textMuted`、`success`、`warning`、`error`、`hoverSurface`、`selectedSurface` |
| 圆角 | `cardCornerRadius`、`overlayCornerRadius`、`notificationCornerRadius`、`subtleCornerRadius`（0–32） |
| 字号 | `pageTitleFontSize`、`sectionTitleFontSize`、`bodyFontSize`、`captionFontSize` |

应用入口在「设置 → 插件」的插件卡片上，页面右上角可一键「恢复默认主题」。应用需要 `ui.theme` 权限；主题切换不改动任何业务逻辑，也不持久化到插件清单。

## 6. 安全边界（密钥）

这是本 SDK 的硬性规则，不是建议：

1. **插件进程内不存在密钥**。宿主只转发提示词，主程序用自己持有的配置发请求；`PluginAiOptions`、`PluginAiResult`、IPC 报文里都没有密钥字段。
2. **提示词会被扫描**。插件可控文本（AI 提示词、系统提示词、日志、命令结果、错误信息）都会与当前真实密钥精确匹配，同时兜底识别 `sk-*`、`sk-ant-*`、`AKIA*`、`ghp_*`、`Bearer` 等格式。
3. **命中真实密钥立即终止**：宿主进程被强杀，插件被停用，`PluginExecutionHistory` 写入一条 `security-violation` / `Blocked` 记录。AI 请求命中时不会发出，模型返回内容命中时不会交给插件。
4. **疑似格式只脱敏不终止**：避免误伤正常文本，替换为 `***` 并记警告。
5. **频率限制**：每个插件每分钟最多 20 次 AI 调用，单次提示词上限 16000 字符，系统提示词上限 4000 字符；输出上限不超过用户配置。AI 请求只接受在命令或事件处理期间发起（含加载初始化），宿主空闲时后台线程的调用会被拒绝并记审计；宿主没有命令/事件执行且持续空闲 10 分钟后会被回收，下次调用按需重启。

正确的用法是只传业务文本：

```csharp
var result = await context.AI.CompleteAsync(
    prompt: $"把这段模组说明压缩成三条要点：\n{description}",
    options: new PluginAiOptions { SystemPrompt = "你是模组说明编辑。" });
```

不要尝试读取环境变量、配置数据库或 `%APPDATA%` 去找密钥，也不要让模型复述凭据——这类行为会命中上述规则。

**残存风险（已实测，不是理论推断）**：插件与主程序当前以同一 Windows 用户身份运行，进程边界不等于权限边界。以 **0 权限 + `Sandbox` 模式**安装的编译型插件，只要绕过 SDK 直接调用 .NET，就能完成下列动作（实测全部成功）：

| 越界行为 | 实测结果 |
|---|---|
| 读插件目录外的文件 | 可读 `C:\Windows\win.ini` 与应用数据目录下的定位文件 |
| 写插件目录外的文件 | 可写系统临时目录 |
| 启动子进程 | 可执行 `whoami` / `hostname` 并拿到输出 |
| 枚举环境变量 | 只能看到宿主自己的最小环境（系统目录、.NET 运行时、插件私有目录与本次启动的 IPC 变量）；主进程环境里的凭据变量不再继承 |
| 外联 | DNS 解析成功；TCP 直连受本机网络策略影响，不属于沙箱拦截 |

因此 `permissionMode` 与 `requestedPermissions` 约束的是**经 SDK 的调用**（`hd2.storage`、`hd2.ai` 等），而不是进程能力。`ai.use` 的提示词扫描与终止机制只覆盖经过 SDK 的通道；插件若自行读取 DPAPI 密文，同样不受该机制管辖。

`Sandbox` 模式已默认尝试 OS 级沙箱（见 6.2），但受平台支持与降级条件影响：宿主未隔离（`FullAccess`、环境缺少隔离能力或隔离启动失败降级）时仍存在上述越界风险。任何“插件已隔离”的表述都应以 `GetSandboxStatus` 返回的实际状态为准。

验证方式：独立插件模板仓库中的 `SandboxProbe`（脚本层）与 `EscapeProbe`（进程层）分别覆盖这两层边界。本仓库保留 SandboxProbe 测试夹具和 `net48` 插件加载回归，EscapeProbe 测试随示例迁移到模板仓库。

## 6.1 操作审计与调用链

插件的每次操作都会由主程序写入审计日志（`PluginAuditLog`），与只记录命令/事件结果的执行历史（`PluginExecutionHistory`）相互独立：

| 类别（Kind） | 覆盖内容 |
| --- | --- |
| `host` | 宿主启动/加载成功与失败、启用/停用/卸载（`plugin.*`）、被丢弃的上报汇总（`audit.suppressed`）与非存储/配置类别的宿主上报 |
| `command` | 命令执行（成功、失败、未声明、缺少权限、插件停用、纯网页插件拒绝等全部路径） |
| `event` | 宿主事件投递（含缺少 `events.receive` 被拒绝） |
| `ui` | 界面发起的操作：声明式按钮与 WebView2 `window.hd2.invoke` 调用（命令参数带 `ui.actionId` 时归类为界面操作）、`page.open`、`dialog.open` |
| `theme` | 主题应用/被拒绝/恢复默认 |
| `data` | 插件经代理读取模组/部署/档案/资源（`{capability}.{operation}`，文件读取只记字节数） |
| `ai` | AI 调用（提示词/响应预览、token 消耗、安全拦截） |
| `storage` / `config` | 插件数据目录读写与配置读写（由宿主进程经单向 `PluginAuditMessage` 上报） |
| `security` | 安全策略拦截、权限模式切换（`permission.mode`）、授权/撤销（`permission.grant` / `permission.revoke`）、沙箱降级（`sandbox.degraded`）、审计链异常（`audit.chain`） |

**宿主上报的约束**：宿主经 `PluginAuditMessage` 上报时只能使用 `storage` / `config` 两个类别，其它类别一律记为 `host`（动作加 `report.` 前缀），插件不能伪造 `command` / `security` / `ai` 记录；每个宿主每分钟最多接受 300 条上报，超出部分丢弃并在下一分钟合并成一条 `host` / `audit.suppressed`。授权、撤销、启用、停用、卸载同样写入审计（`security` / `permission.grant`、`permission.revoke`；`host` / `plugin.enable`、`plugin.disable`、`plugin.uninstall`）。

**调用链**：一次顶层操作（命令、事件、界面操作、主题、权限模式、宿主启动）生成一个 `TraceId` 作为根节点，其内部子调用（AI、数据、存储、配置、安全拦截等）共享同一 `TraceId` 且 `ParentId` 指向根节点。`PluginService` 在调用宿主前通过 `PluginAuditContext.BeginTrace` 登记追踪标识，`PluginHostManager` 处理宿主消息时读取同一标识，从而把跨进程的调用串成调用链。界面在「设置 → 插件」的插件卡片点击「审计」分页查看记录、调用链、敏感/脱敏标记、详情 JSON 与完整性校验结果，并可按需“加载更多”或手动清理。

**自动脱敏**：所有审计条目在落库前统一经过 `PluginAuditRedactor`：

- 先经 `PluginSecretGuard` 处理真实密钥与 `sk-*`、`Bearer` 等凭据格式；
- JSON 详情中命中敏感键名（`password` / `secret` / `token` / `apiKey` / `authorization` / `cookie` / `credential` 等）的值整体替换为 `***`，其余字符串递归脱敏；
- 文本中的敏感赋值（`password=...`、`token: ...`）、用户主目录路径（`C:\Users\<name>`）、邮箱与高熵 token 按启发式规则替换；
- 摘要上限 600 字符、详情字符串 1200 字符、详情 JSON 16000 字符，超出截断并标记 `…[已截断]`。

`PluginAuditService` 会自动把 AI、存储、配置、安全事件与文件内容读取标记为 `IsSensitive`，发生替换时标记 `IsRedacted`。

**插件无法删改审计日志**：

- 审计仓库 `IPluginAuditRepository` 不提供更新或单条删除方法，唯一的清理入口 `TrimAsync` 与写入入口 `PluginAuditService` 都只在主程序侧注册，插件进程不持有它；
- 每条记录按固定字段计算 SHA-256，并以 `PrevHash` 串成按插件维度的哈希链；`PluginAuditChainHeads` 记录每个插件的记录数、链头哈希与链起点 `BaseHash`，用于发现尾部删除或截断。`VerifyAuditIntegrityAsync` 流式重算剩余链并比对链头，界面会展示校验结果；
- 宿主与主程序之间只有单向的 `PluginAuditMessage` 追加通道（宿主 → 主程序），没有修改或删除审计记录的消息；AI 通道也不暴露审计表或审计接口；
- 已知边界：插件与主程序以同一 Windows 用户身份运行时，恶意插件绕过 SDK 直接改写 SQLite 数据库在技术上仍有可能。哈希链没有密钥，只能发现**未重算哈希**的删改（链头登记被删后再次写入会追加一条 `security` / `audit.chain` 记录留痕）；能整库重写并重算哈希的攻击者不在防护范围内，彻底阻断需要 OS 级沙箱隔离（见 6.2）。

**容量控制、易错点与正确做法**：

- **自动清理**：审计写入每超过 `PluginAuditRepository.AutoRetentionCount`（2000）再累积 200 条时自动裁剪到 2000 条；执行历史在 `AddAsync` 中超过 `PluginExecutionRepository.AutoRetentionCount`（5000）再累积 500 条时裁剪到 5000 条。
- **手动清理**：审计与执行历史弹窗均提供「清理旧记录」（保留最近 100 条）与「清空记录」（需二次点击确认）；服务层 `ClearAuditEntriesAsync` / `ClearExecutionHistoryAsync` 的 `keepLatest <= 0` 表示清空全部。
- **审计链裁剪不可只删行**：裁剪后必须把保留段第一条记录的 `PrevHash` 写入 `PluginAuditChainHeads.BaseHash`，并同步 `EntryCount` 与 `HeadHash`，`VerifyChainAsync` 以 `BaseHash` 为起点校验剩余链，否则正常清理会被误报为篡改；老库须补 `BaseHash` 列（默认 `GENESIS`）并同步 `tests/HD2Mimnt.Tests/Infrastructure/schema-snapshot.txt`。
- **大批量记录不可一次性加载**：审计与历史查询一律按 `PageSize = 100` 首屏拉取、按需“加载更多”，详情 JSON 仅在展开时格式化；完整性校验用流式逐行扫描，不把整链（含详情文本）装入内存。单条详情先截断再脱敏，超长 JSON 不做整树解析；执行记录的 `Command` / `Result` / `Error` 入库前限长 4000 字符。
- **SQLite 分页语法**：`OFFSET` 必须配合 `LIMIT`，无上限时用 `LIMIT -1 OFFSET @Offset`；执行历史按 `StartTime DESC, rowid DESC` 排序以保证同时间记录的分页稳定。参考：[SQLite SELECT - LIMIT / OFFSET](https://www.sqlite.org/lang_select.html#limitoffset)。

## 6.2 OS 级沙箱（跨平台）

`Sandbox` 模式启动插件宿主时按平台启用 OS 级隔离，`FullAccess` 模式不启用。策略模型（`PluginSandboxPolicy`）与状态（`PluginSandboxStatus`）在 Core，启动实现位于 `Application/Services/Plugins/Sandbox/`：

| 平台 | 机制 | 隔离内容 |
| --- | --- | --- |
| Windows 10 1809+ | AppContainer（LowBox）+ Job Object | 每个插件按 id 哈希派生确定性的 AppContainer SID；仅应用目录与插件安装目录授予只读 ACL，插件私有数据目录可写；命名管道单独授予 AppContainer SID 读写权限；`AllowNetwork`（`network` 权限）决定是否附加 `internetClient` 能力；Job Object 设置 `KILL_ON_JOB_CLOSE`、活跃进程数上限 `1 + MaxChildProcesses`（默认 1 即禁止子进程），可按策略限制内存；环境变量使用最小集合（`TEMP` / `LOCALAPPDATA` 指向插件私有目录），不继承主进程环境 |
| Linux | bubblewrap（`bwrap`） | `--unshare-user/pid/ipc/uts/cgroup`，未授权网络时追加 `--unshare-net`；系统目录与应用/插件目录只读挂载，插件私有数据目录与 IPC 目录可写；私有 `/tmp`，`--clearenv` 后仅注入最小环境；IPC 改用 Unix domain socket（`<ipcDirectory>/<pipeName>.sock`，宿主经 `HD2MIMNT_IPC_DIR` 连接） |
| 其它平台 | 无 | 返回未隔离与原因，按普通进程启动 |

- **降级策略**：隔离准备失败（如缺少 `bwrap`）、启动抛错，或隔离宿主在连接管道前退出（例如部分 Windows 版本或安全策略禁止未打包 AppContainer 进程）时，会清理隔离资源后按普通进程重试一次，状态记为未隔离并附带原因（含退出码），不阻断插件使用。Job Object 创建或绑定失败同样按隔离启动失败处理。降级属于安全事件：宿主启动成功后会额外写入一条 `security` / `sandbox.degraded` 审计记录。设置环境变量 `HD2MIMNT_PLUGIN_REQUIRE_SANDBOX=1` 可切换为**严格模式**：沙箱不可用或启动失败时拒绝启动插件，不再降级。
- **资源与环境**：隔离宿主的进程内存上限默认 4096 MB（`HD2MIMNT_PLUGIN_MAX_MEMORY_MB` 以 MB 覆盖，0 表示不限制；Windows 经 Job Object，bubblewrap 经 `--rlimit-as`）。降级启动的宿主不继承主进程环境变量，只注入与 AppContainer 相同的最小集合。
- **子进程配额（`subprocesses` 权限）**：需要随包采集器等额外进程的插件（如大厅浏览器）必须在 manifest 声明 `subprocesses`，并由用户在安装或“设置 → 插件 → 权限”中显式授予；权限页的「最多子进程数」可在 1 ~ 32 间调节，保存在 `Plugins.MaxChildProcesses`（不含宿主自身；仅本次允许按默认 1 放行）。Windows Job Object 的 `ActiveProcessLimit` 统计整个 Job 的活跃进程，因此按 `1 + MaxChildProcesses` 设置；撤销权限会清零配额并停止宿主，下次启动生效。Linux bubblewrap 以 `--unshare-pid` + `--die-with-parent` 隔离并回收子进程，不按该数值限额；`RLIMIT_NPROC` 是 per-UID 限制，不适合作为进程树配额。**未隔离（FullAccess）与降级启动的宿主**也绑定仅带 `KILL_ON_JOB_CLOSE` 的 Job Object（不额外限制子进程数），停用/卸载停止宿主时整树终止宿主与子进程（`PluginSandbox.KillProcessTree`），避免伴随进程残留占用安装目录；卸载先删安装目录再删数据库记录，删除失败时清理目录内残留进程并退避重试，仍失败保留记录返回错误；安装遇到无记录的残留目录会先清理再安装。参考：[JOBOBJECT_BASIC_LIMIT_INFORMATION](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-jobobject_basic_limit_information)、[bwrap(1)](https://man.archlinux.org/man/bwrap.1.en)、[setrlimit(2)](https://www.kernel.org/doc/man-pages/online/pages/man2/setrlimit.2.html)、[Job Objects](https://learn.microsoft.com/windows/win32/procthread/job-objects)。
- **Steam 只读白名单与自定义只读位置（`steam.access` 权限）**：需要加载游戏目录 `steam_api64.dll` 并与 Steam 客户端交互的伴随进程（如大厅浏览器采集器），仅开 `subprocesses` 仍会在 AppContainer 下报「未找到 steam_api64.dll」——因为 AppContainer 默认无权读取游戏目录、Steam 客户端目录与 Valve 注册表键。用户需在权限页显式授予 `steam.access`（高风险、需显式授权），此时主进程的 `SteamAccessResolver` 探测出**最小只读白名单**并交给沙箱：仅放行 `steam.exe`、`steamclient64.dll`、`steamclient.dll`、`steam_api64.dll` 四个具体文件与 `%APPDATA%\Arrowhead\Helldivers2` 用户配置目录，**不会递归放开整个 Steam 安装目录**；Steam 根目录只追加到沙箱 `PATH` 便于加载依赖，Valve 注册表键仅授予 `ReadKey`。环境变量 `HD2_STEAM_API_DLL` / `HD2_GAME_DIR` / `SteamPath` 显式透传给最小环境宿主。权限页另提供「自定义只读位置」手动添加/移除文件与目录（落库 `PluginReadPaths`，按插件持久化，写入 `permission.read_path_add/remove` 安全审计）；路径须为存在的绝对路径，系统目录、应用安装目录、应用数据目录与插件安装目录被拒绝。撤销 `steam.access` 后自定义位置不再参与沙箱策略。参考：[AppContainer Isolation](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation)、[FileSecurity.SetAccessControl](https://learn.microsoft.com/en-us/dotnet/api/system.security.accesscontrol.filesecurity.setaccesscontrol)。
- **宿主握手**：管道与 Unix socket 的服务端只接受首个连接，主程序为每次启动生成随机令牌，经 `HD2MIMNT_IPC_TOKEN` 交给宿主；宿主连上后的第一帧必须是携带该令牌的 `PluginHello`，令牌不符或首帧不是握手直接按启动失败处理，不降级重试。没有这一步时，能访问该管道/Socket 的其它进程可以抢连并冒充宿主。
- **Win32 启动参数易错点**：`CreateProcessW` 启动 AppContainer 时，`STARTF_USESTDHANDLES` 要求 `hStdInput`/`hStdOutput`/`hStdError` 全部有效，`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`（`0x00020002`）只接收**去重后**的可继承句柄；`hStdInput` 留 NULL 且白名单重复写入同一句柄会稳定返回 `ERROR_INVALID_PARAMETER (87)`（`参数错误`）。主程序是 GUI 进程，须显式打开可继承的 `NUL` 作为 stdin，并用 `BuildInheritedHandles` 去重，不能假定 `GetStdHandle` 有效。另：显式传 UTF-16 环境块必须带 `CREATE_UNICODE_ENVIRONMENT`，且包含 `SystemRoot`/`USERPROFILE`/`APPDATA`/`LOCALAPPDATA` 等最小集合，否则可能报 87 或 `ERROR_ENVVAR_NOT_FOUND (203)`。参考：[Launch an AppContainer](https://learn.microsoft.com/windows/win32/secauthz/implementing-an-appcontainer)、[CreateProcessW](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw)、[UpdateProcThreadAttribute](https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)。
- **状态可见**：`IPluginHostManager.GetSandboxStatus` / `IPluginService.GetSandboxStatus` 返回隔离方式、是否隔离与降级原因；插件管理页卡片显示“OS 沙箱：已隔离（AppContainer / bubblewrap）”或“OS 沙箱：未隔离（原因）”；宿主启动审计（`host`）的摘要与详情包含 `sandbox`、`sandboxIsolated`、`sandboxReason`。
- **验证范围**：`PluginSandboxTests` 覆盖策略探测、bubblewrap 参数拼装、Windows 命令行转义、继承句柄白名单去重、进程退出码读取与降级路径；Linux bubblewrap 需在装有 `bwrap` 的 Linux 环境实测。受安全策略限制的会话中未打包 AppContainer 进程仍可能被系统拒绝（如以 `0x5` 退出），此时自动走降级路径并记录原因。

## 6.3 模型预览材质着色器扩展（1.7.0）

模型预览的着色近似需要按游戏着色器族定制时，宿主提供一条**通用的数据驱动扩展点**：插件提交一段 GLSL 片段与「每个材质绑定哪几张预览贴图」，宿主把它拼进预览片元着色器并负责光照与输出。宿主本身只认这份契约，**不包含任何具体着色器族（如外部材质工坊图集）的知识**，因此遵循不同许可证的着色器实现可以作为独立插件分发，由插件自带许可证，不改动主程序的 MIT 许可。

### 清单声明

```json
{
  "id": "com.example.materialshader",
  "name": "示例材质着色器",
  "version": "1.0.0",
  "apiVersion": "1.7.0",
  "commands": [
    { "name": "material-shader", "displayName": "模型预览材质着色器" }
  ],
  "modelPreview": { "materialShaderCommand": "material-shader" }
}
```

- `modelPreview.materialShaderCommand` 指向的命令**必须**同时在 `commands` 中声明，否则该插件被忽略（每次预览调用反而会失败）；
- 纯网页插件（`kind: "web"`）不参与；已禁用、清单与安装时记录的 SHA-256 不一致、或声明了 `requiredPermission` 且未授权的插件不参与；
- 多个插件同时声明时按插件 `id` 的字典序（Ordinal）固定取第一个，其余忽略并在日志中提示；同一时间只启用一个材质着色器提供者。

### 载荷（命令参数 `context.Arguments`）

宿主在每次加载模型预览时调用一次该命令（`LoadAsync` / `LoadFromFolderAsync`），参数是 camelCase JSON：

```json
{
  "modId": "9ab57e10-…",
  "materials": [
    { "materialId": 4660, "inputs": [{ "semanticId": 2888117827, "textureId": 10 }] }
  ],
  "textures": [{ "id": 10, "width": 512, "height": 512 }]
}
```

- `materials` 按 `materialId` 去重，保留首个引用该材质的网格的输入；`inputs` 中的 `textureId == 0` 与重复 `(semanticId, textureId)` 已过滤；最多 2048 个材质；
- `textures` 只包含被上面 `inputs` 引用到的贴图元数据（`id`/`width`/`height`），**不传贴图像素**；
- ID 都是 64 位无符号整数（可能超出 JSON 双精度安全范围，解析时优先用 `UInt64` 读取）；
- 预览里没有任何带 `materialId` 的网格时不会调用命令，直接走内置着色器。

### 响应（`PluginResult.Ok(message, ui: null, data)`）

`data`（`JsonElement`）序列化后由宿主按 `DataJson` 读取，结构：

```json
{
  "source": "void hd2PluginMaterial(in vec2 uv, in vec3 position, in vec3 baseNormal, out vec4 color, out vec3 emissive, out vec3 normal, out float roughness, out float metallic, out float occlusion, out float surfaceAlpha, out bool hasShadingParams) { … }",
  "materials": [{ "materialId": 4660, "textures": [10, 12] }]
}
```

- 属性名不区分大小写（`source`/`materials`/`materialId`/`textures`），ID 可写 JSON 数字或十进制字符串；`source` 上限 65536 字符；
- `materials[].materialId` 不在本次载荷中的条目会被忽略；`textures` 中 `0` 与重复项会被剔除，最多保留 4 张，顺序对应 `uPluginTex0..3`；
- 没有任何有效材质绑定时，插件可以返回成功但不带 `data`（`PluginResult.Ok("无匹配材质")`），宿主按“无贡献”静默回退内置着色器；`source` 缺失/超长、JSON 损坏、命令失败或超时只记警告并回退内置着色器，**不会阻断模型预览**；
- 宿主只为自身已解码的预览贴图创建 GL 纹理；某个引用的贴图 Id 越界或解码失败时，该网格本帧关闭插件着色器（`uPluginShader = 0`），其余网格照常使用插件着色器。

### GLSL 内容约定

- 插件源码原样插入预览片元着色器（`#version 130`）里 `toLinear`/`toSrgb` 之后、`main()` 之前；插件源码里**不能写 `#version`**，也不要重复声明宿主已有的 uniform/变量（如 `vUv`、`vPosition`、`uAlphaPass`、`uOpaqueOverride`、`uUnlit`、`uView`、`uEye`、`uMatcapTextured` 等）；
- 必须实现固定签名的函数（名字、参数顺序与类型必须一致）：

```glsl
void hd2PluginMaterial(
    in vec2 uv, in vec3 position, in vec3 baseNormal,
    out vec4 color, out vec3 emissive, out vec3 normal,
    out float roughness, out float metallic, out float occlusion,
    out float surfaceAlpha, out bool hasShadingParams);
```

| 参数 | 语义 |
|---|---|
| `uv` / `position` / `baseNormal` | 网格 UV、世界坐标位置、变换后的基础法线（与内置路径的 `vUv`/`vPosition`/`vNormal` 相同） |
| `color` | 显示空间（sRGB）基色，与直接采样贴图得到的结果一致；宿主用 `toLinear(color.rgb)` 进线性空间 |
| `emissive` | **线性空间**自发光（自行对发光贴图调用 `toLinear`） |
| `normal` | 着色法线（世界空间，已归一化）；不需要扰动时回传 `baseNormal` |
| `roughness` / `metallic` / `occlusion` | 宿主 PBR 近似参数；`hasShadingParams = false` 时宿主只算漫反射、不叠加高光 |
| `surfaceAlpha` | 不透明度（0..1）；两趟透明度剔除（`uOpaqueOverride` 强制不透明、`uAlphaPass` 不透明/镂空/混合分趟）由宿主统一按它处理，插件无需也不应自行 `discard` |
| `hasShadingParams` | 是否提供有效的 `roughness`/`metallic`/`occlusion`，决定宿主是否叠加高光 |

- 可用的全局 sampler：`uPluginTex0`、`uPluginTex1`、`uPluginTex2`、`uPluginTex3`（纹理单元 5..8），由宿主按响应中的 `textures` 顺序绑定；只有绑定了贴图的网格这些单元才有效；
- 宿主在插件激活时跳过内置的 MatCap 平涂近似，光照、线性/显示色编码与输出仍由宿主完成；
- 插件着色器编译失败（驱动返回错误）时，宿主回收旧程序、用内置着色器重建程序，并在预览中提示「插件预览着色器编译失败，已回退内置预览着色器」；源码相同且程序已编译时不会重复编译；
- 着色器诊断（编译日志）包含在失败提示中；插件运行在独立宿主进程，但 GLSL 编译在 UI 进程的 GL 上下文完成，源码长度已受上限约束，仍应只从可信插件启用。

### 边界与许可

- 本扩展点是主程序内的通用钩子（MIT），只做传输、大小/结构校验与回退，不解释 GLSL 语义；
- 具体着色器实现（含按外部作品源码整理出的图集、通道映射等）若来自 AGPL/其它不兼容许可的工程，必须作为独立插件分发，并随插件附带对应许可证与源码；不能把其代码或按源码复写的实现放回主仓库；
- 主程序只调用插件命令，不替插件承担其许可证义务；插件包内应自行包含 `LICENSE` 与署名说明。

## 7. 版本策略：SDK 不单独拉分支

SDK 是**对外契约**，不是独立产品，因此不拆到单独分支：

- 独立分支会与主程序双向漂移，插件的兼容性只能靠人工记忆；
- 契约版本已由 `PluginSdkInfo.Version` 与 manifest 的 `apiVersion` 表达，宿主按**主版本兼容**校验，破坏性变更提升主版本并明确拒绝旧插件；
- 需要并行维护旧契约时，用发布标签（tag）+ NuGet/本地包引用即可，不需要长期分支；
- 示例插件在独立模板仓库演进，并通过该仓库的构建与测试验证契约。

## 8. 示例插件

示例插件与 .NET 模板维护在独立仓库，入口见本项目 README 的插件开发说明。示例覆盖：

- `HelloWorld`：最小生命周期与命令，构建 `net10.0` / `net48`。
- `AiSummarizer`：AI 权限、页面、浮窗与菜单。
- `ThemeShowcase`：声明式主题令牌。
- `WebUiStatic` / `WebUiDashboard`：纯网页与 WebView2。
- `LuaModCheck` / `LuaHybrid`：Lua 与 DLL 混合。
- `SandboxProbe` / `EscapeProbe`：脚本层与进程层安全探针。

模板仓库通过本仓库发布的 `HD2Mimnt.PluginSDK` NuGet 包构建。安装时选择对应目标输出目录中的 `manifest.json`，不要只复制单个 DLL。也可以直接选择插件压缩包（zip/7z/rar 等）：管理器会解压到应用临时目录、定位 manifest.json 并在安装结束后自动清理临时目录；manifest.json 必须位于压缩包根目录或其唯一一层子目录中，压缩包内出现多个 manifest.json 会被拒绝。

## 9. 调试

- 插件日志会带 `插件 {PluginId}` 前缀写入主程序日志；
- 宿主进程异常或被杀时，当前命令返回明确原因，执行历史同步落库；
- 命令未出现在界面：检查 manifest 的 `commands` 名称是否与 `Descriptor.Name` 完全一致（忽略大小写）；
- 安装后无法启动：检查 `apiVersion` 主版本、程序集是否被替换（安装时记录了 SHA-256）；`web` 插件没有宿主进程，不需要启动。
- WebView2 页面提示 Runtime 缺失：安装 Microsoft Edge WebView2 Runtime 后点击“重新加载”；页面空白时检查 `entry` 是否位于插件包内且资源引用使用相对路径。

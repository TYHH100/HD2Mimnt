# 构建与发布流程

仓库采用双分支模型：`master` 只保存稳定版本，日常开发全部在 `dev` 进行；发布以标签触发 GitHub Actions 自动构建。

## 分支模型

- `master`：稳定版本分支。只接收来自 `dev` 的压缩发布提交与版本标签，不在此直接开发。
- `dev`：日常开发主线。所有功能、修复和测试提交都在此进行，保留完整提交历史。
- `master` 与 `dev` 历史相互独立（`master` 是初始化时压缩出的单提交谱系）；`dev` 上的工作全部确认稳定后，把其内容压缩为 `master` 上的一个发布提交并打标签，然后 `dev` 继续下一轮开发。

## 版本号规范

- 代码中的版本号唯一来源是根目录 `Directory.Build.props` 的 `<Version>`。程序集元数据、状态栏版本徽章与关于页文案都由该值派生，发版时只改这一处并打对应标签；CI 会用标签通过 `-p:Version` 覆盖构建版本。
- 标签格式：`V<主>.<次>.<补>-<阶段>`，阶段关键词如 `alpha`、`beta`、`rc`；正式版去掉后缀，如 `V1.0.0`。
- 压缩合并产生的提交信息与标签使用同一版本号文本（不带 `V` 前缀），如 `0.1.0-alpha`。
- 示例：`V0.1.0-alpha` → `V0.2.0-beta` → `V1.0.0`。

## 发布流程（每次发布）

1. 在 `dev` 上完成开发，本地通过 `dotnet build HD2Mimnt.slnx --no-restore` 与相关测试（UI 测试在本地验证，CI 不跑）。
2. 把 `dev` 的当前内容压缩为 `master` 上的发布提交并打标签。两边历史独立，`git merge --squash` 会报 unrelated histories，用 `read-tree` 直接把 `dev` 的完整内容读入暂存区（不动 `master` 的提交谱系）：


   ```bash
   git checkout master
   git read-tree -u --reset dev
   git commit -m "0.2.0-beta"
   git tag -a V0.2.0-beta --cleanup=verbatim -F release-notes.md   # 标签注释正文就是 Release 更新说明
   git push origin master V0.2.0-beta
   ```
   `release-notes.md` 是临时文件：首行写版本号（可省略），空一行后写更新内容（Markdown 可用）；打完标签即可删除，不要提交进仓库。注意 `git tag` 默认会丢掉以 `#` 开头的行，Markdown 标题需要配合 `--cleanup=verbatim` 才能保留（见[注意事项](#注意事项)）。
3. 推送标签后 GitHub Actions 并行构建两种形态并创建 GitHub Release：`HD2Mimnt-<版本>-win-x64.zip`（依赖框架，需装 .NET Desktop Runtime）与 `HD2Mimnt-<版本>-win-x64-self-contained.zip`（自包含，免装 .NET），两者都含 `.pdb`；Linux 侧产出 `HD2Mimnt-<版本>-linux-x64[-self-contained].tar.gz`；另有 `HD2Mimnt.PluginSDK.<版本>.nupkg`。不再单独发布调试符号包。管理器自更新按平台与当前安装形态选包（Windows `zip`、Linux `tar.gz`）：安装根目录有 `System.Private.CoreLib.dll` 则下自包含包，否则下依赖框架包；形态不匹配时只提示手动下载，不误下另一个包。
4. 回到 `dev` 继续下一轮开发：`git checkout dev`。

## CI 发布工作流

工作流文件：[正式发布 release.yml](../.github/workflows/release.yml)、[开发分支发布 dev-release.yml](../.github/workflows/dev-release.yml)。另有 [linux-build.yml](../.github/workflows/linux-build.yml) 在推送/PR 上验证 `linux-x64` 目标可构建，并运行平台无关测试子集（`Platform!=Windows`，排除 Slow/Performance；D7 观察期 `continue-on-error` 只告警）。`release.yml`/`dev-release.yml` 的 `build-linux` job 同时产出 Linux 双形态发布包，不改变 Windows 发布流程。

- **正式发布**触发：推送 `V*.*.*` 或 `V*.*.*-*` 形式的标签。工作流同时接受小写 `v` 前缀以兼容旧脚本，版本号推导会去掉 `v`/`V`；仓库标签规范仍使用大写 `V`。只创建正式 Release。
- **开发分支发布**：`dev-release.yml` 由手动触发（`workflow_dispatch`），照常构建、校验、上传两种形态的 artifact，并创建 `dev-<版本>` 预发布 Release（`--prerelease`）。`version` 输入去掉 `v`/`V` 前缀，留空则取 `Directory.Build.props` 的 `<Version>`；手动触发没有标签，`GITHUB_REF_NAME` 是分支名，不能当版本号用。`dev-` 标签不匹配正式发布的触发模式，且预发布不会成为 latest，因此正式版自更新不会误取开发包。
- 步骤：`build` job 用 matrix 并行构建两种形态（各自独立 runner，bin/obj 不共享）→ 发布前清空发布目录防止上次残留污染 → 发布（自包含启用 `deps.json` 并调用整理脚本）→ 各自校验布局（五个入口齐全、原生库在根目录、托管程序集都在 `lib/`；框架依赖不生成 deps.json，自包含须带 `includedFrameworks`、5 个 deps.json 的 runtime 路径指向 `lib/`、CoreLib 等引导文件在根目录）→ 各自打包并上传 artifact → `create-release` job 汇合产物创建 Release。任一校验失败流水线即失败。
- Release 更新说明取自标签注释：首行若只是版本号会被去掉，其余正文原样写入 Release；标签没有任何正文时回退到 `--generate-notes` 按提交自动生成。本地可用 `git tag -l -n99 <标签>` 核对。
- 流水线是浅克隆，本地标签可能退化成轻量引用而读不到注解，因此这一步按 GitHub API 读取标签注解对象，取不到才退回本地 `git tag`；注解缺失时仍回退自动生成。
- 更新说明写错时无需重打标签：`gh release edit <标签> --notes-file <文件>` 即可修正已发布的 Release。
- 发布流水线不运行测试；测试（单元、UI、性能、稳定性）在开发阶段于本地执行。
- 两个包都含 `.pdb`，不再单独发布符号包；自包含包还包含 .NET 运行时，解压即可运行，依赖框架包需先装 .NET Desktop Runtime。插件 SDK 以包含 `net10.0` / `net48` 的 NuGet 包发布；插件模板与示例维护在独立仓库，不在本仓库内嵌。
- CI 两种发布均为 win-x64、非单文件，由工作流命令行直接指定 `--self-contained false` / `true`，不经过 `src/HD2Mimnt.UI/Properties/PublishProfiles/Release.pubxml`——本地 VS 发布配置保持框架依赖（开发机已装 .NET Desktop Runtime）。两种形态的包外观一致：五种入口 exe（`HD2Mimnt.UI`、`HD2Mimnt.Agent`、`HD2Mimnt.Cli`、`HD2Mimnt.PluginHost`、`HD2Mimnt.Worker`）及其入口 dll、各自的 `runtimeconfig.json` 留在根目录，其余托管程序集（含自包含的运行时程序集）与 pdb 收进 `lib/`，原生库与内容目录也在根目录。框架依赖由 UI 工程的 `MoveManagedAssembliesToLib` 收拢且不生成 deps.json，靠 `lib/` 解析器兜底；自包含由 CI 加 `-p:GenerateDependencyFile=true` 生成 deps.json，再调用 `scripts/organize-selfcontained-publish.ps1` 收拢托管程序集并把 5 个 deps.json 的 runtime 路径改写为 `lib/` 前缀，宿主按清单定位——只移文件不改写 deps 会报 `hostpolicy.dll not found`（2026-12 实测）。自包含启动引导链（`hostfxr`/`hostpolicy`/`coreclr`/`clrjit`/`System.Private.CoreLib.dll`）必须留在根目录，原生库由脚本从 deps.json 的 native 段动态收集后保留，不硬编码。`runtimeconfig.json` 不能省略：hostfxr 按 `<exe>.runtimeconfig.json` 固定文件名读取；自包含含 `includedFrameworks`、框架依赖含 `framework`，CI 按属性存在性区分（PowerShell 5.1 下 `@($null).Count` 为 1，不能用 `Count -gt 0` 判定）。不要给发布命令加 `-p:PublishSingleFile=true`——单文件只产出一个 exe，四个子进程入口会消失。
- 自包含包无需安装 .NET Desktop Runtime；依赖框架包需装 [.NET Desktop Runtime 10.0 x64](https://dotnet.microsoft.com/download/dotnet/10.0)。两者运行 WebView2 页面都仍依赖系统 WebView2 Runtime。

### Linux 发布包（build-linux）

- 与 Windows 同一套布局约定：托管程序集在 `lib/`，入口无 `.exe` 后缀，根目录保留 `libcoreclr.so`/`libhostfxr.so`/`libhostpolicy.so`/`System.Private.CoreLib.dll` 等引导链与原生库（`libSkiaSharp.so`、`libHarfBuzzSharp.so`、`libe_sqlite3.so`），`Tools/7zip/` 只带 `7zz` 与 `License.linux.txt`，不包含 `WebView2Loader.dll`、`7za.exe` 或任何 `.exe`。
- 发布命令：`dotnet publish src/HD2Mimnt.UI/HD2Mimnt.UI.csproj -c Release -p:HD2RuntimeIdentifier=linux-x64 --self-contained <bool> -p:Version=… -o publish/linux`；自包含启用 `-p:GenerateDependencyFile=true` 后用 `scripts/organize-selfcontained-publish.ps1 -RuntimeIdentifier linux-x64` 收拢并改写 5 份 deps.json。
- 打包步骤把 `packaging/linux/`（`install.sh`、`uninstall.sh`、`hd2mimnt.desktop.in`、`icons/`、`README.md`）复制到包根目录并对安装脚本与五个入口 `chmod +x`，再由 `scripts/generate-app-manifest.ps1 -PublishDir publish/linux -Version $VERSION -RuntimeIdentifier linux-x64 [-SelfContained]` 生成 `app-manifest.json`（记录每个文件的相对路径、大小与 SHA-256），由 `scripts/verify-publish-layout.ps1 -RuntimeIdentifier linux-x64 [-SelfContained] -Version $VERSION -RequireManifest` 校验布局与清单；产物为 `HD2Mimnt-<版本>-linux-x64[-self-contained].tar.gz`。图标与 Windows `app.ico` 同源，安装脚本为当前用户注册应用菜单与 `nxm://` 处理器。Windows job 在布局整理后同样调用这两个脚本生成并校验清单，包内清单供更新服务校验文件集合、保护安装目录内的用户存储根并精准清理旧版本废弃文件。
- 本地验证 Linux 产物时用临时目录执行 publish 与脚本，结束后删除临时目录；不要在仓库根遗留 `publish/linux` 或 `.verify-*` 目录。

## 注意事项

- 紧急修复可直接在 `master` 上进行，打补丁版本标签发布，随后在 `dev` 上普通 `git merge master` 同步（会带来 `master` 的发布提交，不影响 `dev` 自身历史）。
- 发布提交后 `master` 与 `dev` 内容一致；`dev` 保留完整历史，`master` 只有各次发布提交。不要把 `master` 反向合并回 `dev` 的开发线。
- 发布提交的内容等于 `dev` 当前快照与 `master` 上一发布提交的差异；`dev` 上一次发布之后的新增工作就是下次发布的全部内容。
- 建议在 GitHub 仓库设置中对 `master` 启用分支保护（禁止 force push），历史覆盖只允许在初始化时进行一次。
- `release.yml` 与 `dev-release.yml` 的 `build` job（发布参数、布局校验、打包）是同一套逻辑的两份副本；改动其中一处须同步另一处，避免正式包与 dev 包布局约定漂移。
- 标签注释默认按提交信息规则清理：以 `#` 开头的行会被整行丢弃。写发布说明时用 `git tag -a --cleanup=verbatim -F <文件>`；用 `-m "标题" -m "正文"` 时不要用 `#` 标题。
- 发布版本号须符合 SemVer 2.0（`X.Y.Z` 或 `X.Y.Z-预发布标识`），预发布标识只能用字母、数字、连字符和点，**不能含下划线**。例如 `v0.4.2-alpha_Linux-Test` 会让所有 job 在还原阶段以 `MSB4181: The "RestoreTask" task returned false but did not log an error` 静默失败（不规范版本号传给 `-p:Version` 触发，与代码无关），正确写法是 `v0.4.2-alpha.Linux-Test` 或 `v0.4.2-alpha1`。`dev-release.yml` 与 `release.yml` 的 Compute version 步骤已前置校验并直接报错提示。

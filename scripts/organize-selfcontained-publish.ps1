param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,
    [ValidateSet('win-x64', 'linux-x64')]
    [string]$RuntimeIdentifier = 'win-x64'
)

# 自包含发布布局整理：把构建产物整理成与框架依赖包一致的目录结构。
# 根目录只保留五个入口 exe/dll/runtimeconfig、宿主启动引导链、原生库与内容目录；
# 其余托管程序集与 pdb 收进 lib/，并改写各入口 deps.json 的 runtime 路径指向 lib/。
#
# 为什么自包含不能用 LibAssemblyResolver 兜底：
# 入口 dll 依赖的 System.Runtime 等基础库在 ModuleInitializer 执行前就要解析，
# 宿主加载 coreclr 之前还需要根目录的 hostfxr/hostpolicy/coreclr/clrjit/CoreLib，
# 这些文件必须在根目录且靠 deps.json 清单定位，不能只靠运行时的解析回调。
# 保留 deps.json 并让其 runtime 路径带 lib/ 前缀，宿主即可从 lib/ 加载全部托管程序集。
#
# 仅用于自包含分支；框架依赖分支由 UI 工程的 MoveManagedAssembliesToLib 目标收拢，
# 且刻意不生成 deps.json，不要对本脚本处理过的目录再做框架依赖发布。
$ErrorActionPreference = 'Stop'

$entries = 'HD2Mimnt.UI', 'HD2Mimnt.Agent', 'HD2Mimnt.Cli', 'HD2Mimnt.PluginHost', 'HD2Mimnt.Worker'
$isWindowsTarget = $RuntimeIdentifier -eq 'win-x64'
$publishDir = (Resolve-Path -LiteralPath $PublishDir).Path
$libDir = Join-Path $publishDir 'lib'

# 五个入口 dll 必须与各自 exe 同目录（宿主按 exe 名推导入口）。
# 启动引导链在托管代码执行前由宿主/CLR 加载，无法靠 lib/ 解析回调兜底。
$keepRoot = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($name in $entries) { [void]$keepRoot.Add("$name.dll") }
# 引导链与运行时文件必须在根目录：Windows 为 .dll/.exe，Linux 为 lib*.so / createdump（无后缀）。
$bootstrapFiles = if ($isWindowsTarget) {
    'System.Private.CoreLib.dll', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'clrjit.dll', 'createdump.exe'
} else {
    'System.Private.CoreLib.dll', 'libhostfxr.so', 'libhostpolicy.so', 'libcoreclr.so', 'libclrjit.so', 'createdump'
}
foreach ($name in $bootstrapFiles) { [void]$keepRoot.Add($name) }

# 每个入口的 deps.json 必须存在——自包含发布启用 GenerateDependencyFile 后才有。
$depsFiles = @()
foreach ($name in $entries) {
    $depPath = Join-Path $publishDir "$name.deps.json"
    if (-not (Test-Path -LiteralPath $depPath)) {
        throw "自包含发布缺少 deps.json：$name.deps.json（发布时需启用 GenerateDependencyFile）"
    }
    $depsFiles += $depPath
}

# 原生库从 deps.json 的 native 段动态收集并保留在根目录。DllImport 依赖宿主按清单
# 定位原生库，且部分原生库被绝对路径加载；硬编码名单易随依赖升级遗漏。
foreach ($depPath in $depsFiles) {
    $deps = Get-Content -LiteralPath $depPath -Raw | ConvertFrom-Json
    foreach ($targetProp in $deps.targets.PSObject.Properties) {
        $target = $targetProp.Value
        if ($null -eq $target) { continue }
        foreach ($libProp in $target.PSObject.Properties) {
            $value = $libProp.Value
            if ($null -eq $value -or $null -eq $value.native) { continue }
            foreach ($nativeName in $value.native.PSObject.Properties.Name) {
                [void]$keepRoot.Add([System.IO.Path]::GetFileName($nativeName))
            }
        }
    }
}

New-Item -ItemType Directory -Force $libDir | Out-Null

# 根目录顶层托管 dll 与 pdb 收进 lib/；卫星资源目录（zh-CN/ 等）保持原位。
$moved = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
Get-ChildItem -LiteralPath $publishDir -Filter *.dll -File | ForEach-Object {
    if ($keepRoot.Contains($_.Name)) { return }
    Move-Item -LiteralPath $_.FullName -Destination (Join-Path $libDir $_.Name) -Force
    [void]$moved.Add($_.Name)
}
Get-ChildItem -LiteralPath $publishDir -Filter *.pdb -File | ForEach-Object {
    Move-Item -LiteralPath $_.FullName -Destination (Join-Path $libDir $_.Name) -Force
}

# 改写各 deps.json 的 runtime 段：被移入 lib/ 的程序集路径加 lib/ 前缀。
# native 段不动（原生库仍留在根目录）；入口 dll 不在 moved 集合里，保持原样。
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
foreach ($depPath in $depsFiles) {
    $deps = Get-Content -LiteralPath $depPath -Raw | ConvertFrom-Json
    foreach ($targetProp in $deps.targets.PSObject.Properties) {
        $target = $targetProp.Value
        if ($null -eq $target) { continue }
        foreach ($libProp in $target.PSObject.Properties) {
            $value = $libProp.Value
            if ($null -eq $value -or $null -eq $value.runtime) { continue }
            $runtime = $value.runtime
            foreach ($assemblyName in @($runtime.PSObject.Properties.Name)) {
                if (-not $moved.Contains([System.IO.Path]::GetFileName($assemblyName))) { continue }
                $entry = $runtime.$assemblyName
                $runtime.PSObject.Properties.Remove($assemblyName)
                $runtime | Add-Member -MemberType NoteProperty -Name "lib/$assemblyName" -Value $entry
            }
        }
    }
    [System.IO.File]::WriteAllText($depPath, ($deps | ConvertTo-Json -Depth 100), $utf8NoBom)
}

Write-Output "自包含布局整理完成：$(@($moved).Count) 个托管程序集收进 lib/，$($depsFiles.Count) 个 deps.json 已改写"

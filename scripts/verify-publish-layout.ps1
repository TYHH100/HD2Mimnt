param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,
    [ValidateSet('win-x64', 'linux-x64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [switch]$SelfContained,
    [string]$Version = '',
    [switch]$RequireManifest
)

# 发布布局回归防护（release.yml / dev-release.yml 共用）：
# 两种形态都把托管程序集收进 lib/、入口与原生库在根目录、五个入口文件齐全。
# 框架依赖不生成 deps.json；自包含必须有 5 个 deps.json 且 runtime 路径已指向 lib/。
# 若存在 app-manifest.json（构建期生成），逐文件校验清单路径、大小与 SHA-256，并核对文件集合一致；
# -RequireManifest 时缺失清单直接失败。Windows 与 Linux 的入口/原生库/引导链命名不同，按 RuntimeIdentifier 校验。
$ErrorActionPreference = 'Stop'
$isWindowsTarget = $RuntimeIdentifier -eq 'win-x64'
$publishDir = (Resolve-Path -LiteralPath $PublishDir).Path
$entries = 'HD2Mimnt.UI', 'HD2Mimnt.Agent', 'HD2Mimnt.Cli', 'HD2Mimnt.PluginHost', 'HD2Mimnt.Worker'

foreach ($name in $entries) {
    $required = if ($isWindowsTarget) {
        @("$name.exe", "$name.dll", "$name.runtimeconfig.json")
    } else {
        @($name, "$name.dll", "$name.runtimeconfig.json")
    }
    foreach ($file in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $file))) {
            throw "发布目录缺少入口文件：$file"
        }
    }
    $config = Get-Content -LiteralPath (Join-Path $publishDir "$name.runtimeconfig.json") -Raw | ConvertFrom-Json
    $propertyNames = @($config.runtimeOptions.PSObject.Properties.Name)
    $hasIncluded = $propertyNames -contains 'includedFrameworks'
    $hasFramework = $propertyNames -contains 'framework'
    if ($SelfContained -and -not $hasIncluded) { throw "$name.runtimeconfig.json 缺少 includedFrameworks，发布不是自包含" }
    if (-not $SelfContained -and -not $hasFramework) { throw "$name.runtimeconfig.json 缺少 framework，发布不是框架依赖" }
}

$depsFiles = @(Get-ChildItem -Path $publishDir -Filter *.deps.json -File -Recurse -ErrorAction SilentlyContinue)
if ($SelfContained) {
    foreach ($name in $entries) {
        if (@($depsFiles | Where-Object Name -eq "$name.deps.json").Count -ne 1) {
            throw "自包含发布缺少入口 deps.json：$name.deps.json"
        }
        $deps = Get-Content -LiteralPath (Join-Path $publishDir "$name.deps.json") -Raw | ConvertFrom-Json
        $hasLibPath = $false
        foreach ($targetProp in $deps.targets.PSObject.Properties) {
            if ($null -eq $targetProp.Value) { continue }
            foreach ($libProp in $targetProp.Value.PSObject.Properties) {
                if ($null -eq $libProp.Value -or $null -eq $libProp.Value.runtime) { continue }
                if (@($libProp.Value.runtime.PSObject.Properties.Name | Where-Object { $_ -like 'lib/*' }).Count -gt 0) {
                    $hasLibPath = $true
                }
            }
        }
        if (-not $hasLibPath) { throw "$name.deps.json 的 runtime 路径未指向 lib/，布局整理可能未执行" }
    }
} else {
    if ($depsFiles.Count -gt 0) { throw "框架依赖发布不应包含 deps.json：$($depsFiles.Name -join ', ')" }
}

$nativeLibraries = if ($isWindowsTarget) { 'e_sqlite3.dll', 'WebView2Loader.dll' } else { 'libe_sqlite3.so', 'libSkiaSharp.so', 'libHarfBuzzSharp.so' }
foreach ($native in $nativeLibraries) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $native))) { throw "根目录缺少原生库：$native" }
}

$libDir = Join-Path $publishDir 'lib'
if (-not (Test-Path -LiteralPath $libDir)) { throw '两种发布形态都应有 lib/，托管程序集收拢目标可能失效' }
foreach ($required in 'HD2Mimnt.Core.dll', 'HD2Mimnt.Application.dll', 'Avalonia.Base.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $libDir $required))) { throw "lib/ 下缺少托管程序集：$required" }
}

if ($SelfContained) {
    $bootstrap = if ($isWindowsTarget) {
        @('System.Private.CoreLib.dll', 'coreclr.dll', 'hostfxr.dll')
    } else {
        @('System.Private.CoreLib.dll', 'libcoreclr.so', 'libhostfxr.so', 'libhostpolicy.so')
    }
    foreach ($required in $bootstrap) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $required))) { throw "自包含发布根目录缺少启动引导文件：$required" }
    }
} else {
    $runtimeOnly = if ($isWindowsTarget) { @('System.Private.CoreLib.dll', 'coreclr.dll') } else { @('System.Private.CoreLib.dll', 'libcoreclr.so') }
    foreach ($file in $runtimeOnly) {
        if (Test-Path -LiteralPath (Join-Path $publishDir $file)) { throw "框架依赖发布根目录不应带运行时文件：$file" }
    }
}

if ($isWindowsTarget) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir 'Tools/7zip/7za.exe'))) { throw 'Windows 发布缺少 Tools/7zip/7za.exe' }
    if (Test-Path -LiteralPath (Join-Path $publishDir 'Tools/7zip/7zz')) { throw 'Windows 发布不应包含 Linux 7zz' }
} else {
    $exeFiles = @(Get-ChildItem -Path $publishDir -Filter *.exe -File -Recurse -ErrorAction SilentlyContinue)
    if ($exeFiles.Count -gt 0) { throw "Linux 发布不应包含 Windows 可执行文件：$($exeFiles.Name -join ', ')" }
    if (Test-Path -LiteralPath (Join-Path $publishDir 'WebView2Loader.dll')) { throw 'Linux 发布不应包含 WebView2Loader.dll' }
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir 'Tools/7zip/7zz'))) { throw 'Linux 发布缺少 Tools/7zip/7zz' }
    if (Test-Path -LiteralPath (Join-Path $publishDir 'Tools/7zip/7za.exe')) { throw 'Linux 发布不应包含 7za.exe' }

    # 桌面打包文件：安装脚本、桌面入口模板、SVG 与 16/32/48/128/256 PNG 图标。
    foreach ($required in 'install.sh', 'uninstall.sh', 'hd2mimnt.desktop.in', 'icons/hd2mimnt.svg') {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $required))) { throw "Linux 发布缺少打包文件：$required" }
    }
    $desktop = Get-Content -LiteralPath (Join-Path $publishDir 'hd2mimnt.desktop.in') -Raw
    if ($desktop -notmatch 'x-scheme-handler/nxm' -or $desktop -notmatch '@APP_EXEC@') {
        throw 'hd2mimnt.desktop.in 缺少 nxm 协议声明或 Exec 占位符 @APP_EXEC@'
    }
    foreach ($size in 16, 32, 48, 128, 256) {
        $png = "icons/hicolor/${size}x${size}/apps/hd2mimnt.png"
        if (-not (Test-Path -LiteralPath (Join-Path $publishDir $png))) { throw "Linux 发布缺少图标：$png" }
    }
    if (-not $IsWindows) {
        foreach ($script in 'install.sh', 'uninstall.sh') {
            $mode = [System.IO.File]::GetUnixFileMode((Join-Path $publishDir $script))
            if (($mode -band [System.IO.UnixFileMode]::UserExecute) -eq 0) { throw "Linux 发布脚本缺少执行权限：$script" }
        }
    }
}

$manifestName = 'app-manifest.json'
$manifestPath = Join-Path $publishDir $manifestName
if (Test-Path -LiteralPath $manifestPath) {
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 1) { throw "应用清单 schemaVersion 不受支持：$($manifest.schemaVersion)" }
    if ([string]::IsNullOrWhiteSpace([string]$manifest.appVersion)) { throw '应用清单缺少 appVersion' }
    if ($Version -and [string]$manifest.appVersion -ne $Version) {
        throw "应用清单版本与构建版本不一致：$($manifest.appVersion) != $Version"
    }
    if ([string]$manifest.runtimeIdentifier -ne $RuntimeIdentifier) {
        throw "应用清单 RID 与构建目标不一致：$($manifest.runtimeIdentifier) != $RuntimeIdentifier"
    }
    if ([bool]$manifest.selfContained -ne [bool]$SelfContained) {
        throw "应用清单 selfContained 与构建形态不一致：$($manifest.selfContained) != $([bool]$SelfContained)"
    }

    $comparer = if ($isWindowsTarget) { [System.StringComparer]::OrdinalIgnoreCase } else { [System.StringComparer]::Ordinal }
    $listed = [System.Collections.Generic.HashSet[string]]::new($comparer)
    foreach ($entry in @($manifest.files)) {
        $path = [string]$entry.path
        if ([string]::IsNullOrEmpty($path) -or $path.StartsWith('/') -or $path.Contains('\') -or
            $path -match '(^|/)\.\.?(/|$)' -or $path -match '[\x00-\x1f]' -or $path -eq $manifestName) {
            throw "应用清单包含非法路径：$path"
        }
        if (-not $listed.Add($path)) { throw "应用清单路径重复：$path" }
        if ([string]$entry.sha256 -notmatch '^[0-9a-f]{64}$') { throw "应用清单哈希格式非法：$path" }
        if ([long]$entry.size -lt 0) { throw "应用清单文件大小非法：$path" }
        $full = Join-Path $publishDir $path.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { throw "应用清单列出的文件不存在：$path" }
        $file = Get-Item -LiteralPath $full
        if ([long]$entry.size -ne $file.Length) { throw "应用清单文件大小与实际不一致：$path" }
        $actualHash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne [string]$entry.sha256) { throw "应用清单文件哈希与实际不一致：$path" }
    }

    $actual = [System.Collections.Generic.HashSet[string]]::new($comparer)
    foreach ($file in Get-ChildItem -LiteralPath $publishDir -Recurse -File -Force) {
        $rel = [System.IO.Path]::GetRelativePath($publishDir, $file.FullName).Replace('\', '/')
        if ($rel -eq $manifestName) { continue }
        [void]$actual.Add($rel)
    }
    foreach ($rel in $actual) {
        if (-not $listed.Contains($rel)) { throw "发布目录文件未列入应用清单：$rel" }
    }
    foreach ($rel in $listed) {
        if (-not $actual.Contains($rel)) { throw "应用清单列出了发布目录中不存在的文件：$rel" }
    }
} elseif ($RequireManifest) {
    throw "发布目录缺少应用清单：$manifestName"
}

Write-Output "发布布局校验通过：$RuntimeIdentifier（$(if ($SelfContained) { 'self-contained' } else { 'framework-dependent' })）"

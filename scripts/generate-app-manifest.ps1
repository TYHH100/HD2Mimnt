param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [ValidateSet('win-x64', 'linux-x64')]
    [string]$RuntimeIdentifier = 'win-x64',
    [switch]$SelfContained
)

# 生成发布包程序文件清单（app-manifest.json）：在布局整理、打包文件复制与 chmod 全部完成后执行。
# 哈希在构建期对刚产出的文件现场计算，描述的是当前这一次构建产物；清单本身不列入 files（无法包含自身哈希）。
# 更新服务用旧/新清单精准清理废弃程序文件，并用清单校验包内文件集合，防止误删仍属于新版本的文件。
$ErrorActionPreference = 'Stop'
$publishDir = (Resolve-Path -LiteralPath $PublishDir).Path
$root = [System.IO.Path]::GetFullPath($publishDir).TrimEnd(
    [System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
$manifestName = 'app-manifest.json'
$manifestPath = Join-Path $root $manifestName
if (Test-Path -LiteralPath $manifestPath) { Remove-Item -LiteralPath $manifestPath -Force }

$entries = [System.Collections.Generic.List[object]]::new()
foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
    $relative = [System.IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    if ($relative -eq $manifestName) { continue }
    if ([string]::IsNullOrEmpty($relative) -or $relative.StartsWith('/') -or $relative.Contains('\') -or
        $relative -match '(^|/)\.\.?(/|$)' -or $relative -match '[\x00-\x1f]') {
        throw "发布目录包含无法写入清单的非法路径：$relative"
    }
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $entries.Add([pscustomobject][ordered]@{
        path = $relative
        size = [long]$file.Length
        sha256 = $hash
    })
}
$entries.Sort([System.Comparison[object]] { param($left, $right) [string]::CompareOrdinal($left.path, $right.path) })

$manifest = [ordered]@{
    schemaVersion = 1
    appVersion = $Version
    runtimeIdentifier = $RuntimeIdentifier
    selfContained = [bool]$SelfContained
    files = [object[]]$entries.ToArray()
}
$json = $manifest | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText($manifestPath, $json + "`n", [System.Text.UTF8Encoding]::new($false))
Write-Output "已生成应用清单：$manifestPath（$($entries.Count) 个文件）"

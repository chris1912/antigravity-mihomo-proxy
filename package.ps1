# 默认只生成公开发行包；私人搬家需要显式参数，产物名称区分；Codex。
param([switch]$PrivateBackup, [switch]$IncludeMihomo)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($PSScriptRoot)
$name = if ($PrivateBackup) { 'MihomoProxyManager-PRIVATE-Windows-x64' } else { 'MihomoProxyManager-Public-Windows-x64' }
$folder = Join-Path $root ('releases/' + $name)
$archive = $folder + '.zip'
if ((Test-Path -LiteralPath $folder) -or (Test-Path -LiteralPath $archive)) { throw '目标已存在，请另行备份旧发行物后再打包。' }
# 公开包不分发来源未确认的核心；使用者自行获取官方版本。
$files = @('MihomoProxyManager.exe','README.md','LICENSE','SECURITY.md','CONTRIBUTING.md','THIRD_PARTY_NOTICES.md')
if (Test-Path -LiteralPath (Join-Path $root 'MihomoProxyCli.exe')) { $files += 'MihomoProxyCli.exe' }
if ($IncludeMihomo) { throw '核心二进制再分发尚未完成许可证和对应源码审核，请使用不含核心的公开包。' }
foreach ($name in $files) { if (!(Test-Path -LiteralPath (Join-Path $root $name) -PathType Leaf)) { throw ('缺少发行文件：' + $name) } }
$null = New-Item -ItemType Directory -Path $folder
foreach ($name in $files) { Copy-Item -LiteralPath (Join-Path $root $name) -Destination (Join-Path $folder $name) }
if ($PrivateBackup) {
    $target = Join-Path $folder 'runtime/v2'
    $null = New-Item -ItemType Directory -Path $target
    $settings = Get-Content -LiteralPath (Join-Path $root 'runtime/v2/settings.json') -Encoding UTF8 -Raw | ConvertFrom-Json
    foreach ($instance in $settings.instances) {
        $instance.appliedConfigPath = ''
        $instance.needsReconcile = $false
        $instance.launch.executablePath = ''
        foreach ($node in $instance.cachedNodes) { $node.delay = $null; $node.status = '未测试' }
    }
    [IO.File]::WriteAllText((Join-Path $target 'settings.json'),($settings|ConvertTo-Json -Depth 64),[Text.UTF8Encoding]::new($false))
    $pool=Join-Path $root 'runtime/v2/subscription-pool.json'
    if (Test-Path -LiteralPath $pool) { Copy-Item -LiteralPath $pool -Destination $target }
}
Get-ChildItem -LiteralPath $folder -Recurse -File | ForEach-Object {
    $hash=Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256
    '{0}  {1}' -f $hash.Hash,[IO.Path]::GetRelativePath($folder,$_.FullName)
} | Set-Content -LiteralPath (Join-Path $folder 'SHA256SUMS.txt') -Encoding utf8NoBOM
[IO.Compression.ZipFile]::CreateFromDirectory($folder,$archive,[IO.Compression.CompressionLevel]::Optimal,$true)
Write-Output ('已生成：' + $archive)
return

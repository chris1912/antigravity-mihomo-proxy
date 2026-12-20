# 发布到临时目录后替换唯一入口，避免混用历史 app 构建；Codex，2026-11-14。
$ErrorActionPreference = 'Stop'
$exe = (Get-Command dotnet -ErrorAction Stop).Source
$stage = Join-Path $PSScriptRoot '.codex/publish-current'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$arguments = @('publish', (Join-Path $PSScriptRoot 'src/ProxyManager.Desktop/ProxyManager.Desktop.csproj'), '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishTrimmed=false', '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $stage)
& $exe @arguments
$code = $LASTEXITCODE
if ($code -ne 0) { throw "发布失败，退出码 $code" }
Copy-Item -LiteralPath (Join-Path $stage 'ProxyManager.Desktop.exe') -Destination (Join-Path $PSScriptRoot 'MihomoProxyManager.exe') -Force
exit 0
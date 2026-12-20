# 唯一正式程序入口；Codex，2026-11-14。
param([Parameter(ValueFromRemainingArguments=$true)][string[]]$ApplicationArguments)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'MihomoProxyManager.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw '请先运行 publish.ps1，或使用完整便携发行包。' }
& $exe --project-root $PSScriptRoot @ApplicationArguments
$code = $LASTEXITCODE
exit $code
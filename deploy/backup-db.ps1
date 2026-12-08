<#
.SYNOPSIS
    PostgreSQL 16 全量逻辑备份与归档完整性校验脚本（pg_dump -Fc + pg_restore --list）
#>
param(
    [string]$BackupDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "backups"),
    [int]$RetainDays = 14
)

$ErrorActionPreference = 'Stop'
$pgBin = "$env:USERPROFILE\dev-tools\pgsql\bin"
$env:PGPASSWORD = if ($env:PGPASSWORD) { $env:PGPASSWORD } else { "postgres" }

New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null
$ts = Get-Date -Format "yyyyMMdd_HHmmss"
$outFile = Join-Path $BackupDir "newhis_$ts.dump"

Write-Host "[Backup] Dumping database 'newhis' to $outFile ..." -ForegroundColor Cyan
& "$pgBin\pg_dump.exe" -h 127.0.0.1 -p 5432 -U postgres -Fc -f $outFile newhis
if ($LASTEXITCODE -ne 0) { throw "pg_dump failed!" }

Write-Host "[Verify] Checking archive integrity with pg_restore --list ..." -ForegroundColor Cyan
$toc = & "$pgBin\pg_restore.exe" --list $outFile
if ($LASTEXITCODE -ne 0 -or $toc.Count -lt 40) { throw "pg_restore integrity check failed!" }

$sizeKb = [math]::Round((Get-Item $outFile).Length / 1KB, 1)
Write-Host "[OK] Backup verified: $outFile ($sizeKb KB, $($toc.Count) TOC entries)" -ForegroundColor Green

# 清理超过保留天数的旧备份
Get-ChildItem -Path $BackupDir -Filter "newhis_*.dump" |
    Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-$RetainDays) } |
    Remove-Item -Force

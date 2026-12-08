<#
.SYNOPSIS
    一键启动新 HIS 本地开发环境（PostgreSQL 16 + NewHis.Api 5080 + Frontend 5173 + HardwareAgent 18180）
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$pgBin = "$env:USERPROFILE\dev-tools\pgsql\bin"
$pgData = "$env:USERPROFILE\dev-tools\pgdata16"
$pgLog = "$env:USERPROFILE\dev-tools\pg16.log"
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
$nodeDir = "$env:USERPROFILE\dev-tools\node"

Write-Host "[1/4] Checking PostgreSQL 16..." -ForegroundColor Cyan
$pgReady = Test-NetConnection -ComputerName 127.0.0.1 -Port 5432 -InformationLevel Quiet
if (-not $pgReady) {
    & "$pgBin\pg_ctl.exe" -D $pgData -l $pgLog -o "-p 5432" start
    Start-Sleep -Seconds 2
}

Write-Host "[2/4] Starting NewHis.Api on http://localhost:5080 ..." -ForegroundColor Cyan
Start-Process powershell -ArgumentList "-NoExit", "-Command", "`$env:ASPNETCORE_ENVIRONMENT='Development'; & '$dotnet' run --project '$root\backend\NewHis.Api\NewHis.Api.csproj' --urls 'http://localhost:5080'"

Write-Host "[3/4] Starting Vite Frontend on http://127.0.0.1:5173 ..." -ForegroundColor Cyan
Start-Process powershell -ArgumentList "-NoExit", "-Command", "`$env:Path='$nodeDir;' + `$env:Path; Set-Location '$root\frontend'; pnpm.cmd dev --host 127.0.0.1 --port 5173"

Write-Host "[4/4] Starting NewHis.HardwareAgent on http://127.0.0.1:18180 ..." -ForegroundColor Cyan
Start-Process powershell -ArgumentList "-NoExit", "-Command", "& '$dotnet' run --project '$root\hardware-agent\NewHis.HardwareAgent\NewHis.HardwareAgent.csproj'"

Write-Host "All services launched! Open http://127.0.0.1:5173/" -ForegroundColor Green

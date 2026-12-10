$ErrorActionPreference = "Stop"
$base = "http://127.0.0.1:18180"
$token = if ($env:NEWHIS_AGENT_TOKEN) { $env:NEWHIS_AGENT_TOKEN } else { "newhis-local-agent-dev-token" }
$headers = @{ "X-Agent-Token" = $token; "Content-Type" = "application/json" }

Write-Host "=== 1. Agent /status ===" -ForegroundColor Cyan
(Invoke-RestMethod -Uri "$base/status" -Method Get) | ConvertTo-Json -Depth 6

Write-Host "`n=== 2. Testing READ_YB_CARD (医保卡 / 德卡 T6 + HeaSecReadInfo.dll) ===" -ForegroundColor Cyan
$ybBody = @{ requestId = [guid]::NewGuid().ToString(); action = "READ_YB_CARD" } | ConvertTo-Json
(Invoke-RestMethod -Uri "$base/command" -Method Post -Headers $headers -Body $ybBody) | ConvertTo-Json -Depth 6

Write-Host "`n=== 3. Testing READ_ID_CARD (身份证 / 新中新 F200) ===" -ForegroundColor Cyan
$idBody = @{ requestId = [guid]::NewGuid().ToString(); action = "READ_ID_CARD" } | ConvertTo-Json
(Invoke-RestMethod -Uri "$base/command" -Method Post -Headers $headers -Body $idBody) | ConvertTo-Json -Depth 6

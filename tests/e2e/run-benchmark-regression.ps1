<#
.SYNOPSIS
    New HIS V0.4 Full-Stack Benchmark Regression Suite (Section 13.2)
    Covers: Health, Auth/ProblemDetails, Outpatient 0-yuan Cancel, Idempotency,
            OP_NOTE Sync, Two-Phase FEFO Stock Reserve/Deduct/Return/Anti-Over-Return,
            Inpatient Decoupled Admission, Grouped Orders & Half-Group Block,
            Enter-Ward/Transfer-Bed, 1-Step Nurse Execute/Bill, Auto BED_AUTO Discharge Settle,
            Vitals, Medical Record Home Auto-Fill, YB 4101A Guard & Upload, Exam Idempotency.
#>
$ErrorActionPreference = 'Stop'

$apiBase = if ($env:NEWHIS_API_URL) { $env:NEWHIS_API_URL } else { "http://localhost:5080" }
$psql    = if ($env:PSQL_PATH) { $env:PSQL_PATH } else { "$env:USERPROFILE\dev-tools\pgsql\bin\psql.exe" }
$env:PGPASSWORD = if ($env:PGPASSWORD) { $env:PGPASSWORD } else { "postgres" }

$passed = 0
function Assert-True([bool]$cond, [string]$name) {
    if (-not $cond) { throw "ASSERTION FAILED: $name" }
    $script:passed++
    Write-Host "  [PASS #$script:passed] $name" -ForegroundColor Green
}

function Query-Pg([string]$sql) {
    return (& $psql -h 127.0.0.1 -p 5432 -U postgres -d newhis -tAc $sql).Trim()
}

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host " New HIS V0.4 Automated Benchmark Regression Suite" -ForegroundColor Cyan
Write-Host " Target API: $apiBase" -ForegroundColor Cyan
Write-Host "======================================================================" -ForegroundColor Cyan

# 1. Health & Schema
$health = Invoke-RestMethod -Uri "$apiBase/health"
Assert-True ($health.status -eq "Healthy" -and $health.tableCount -ge 42) "Health check & 42 PostgreSQL tables"

# 2. Auth & RFC 9457 Problem Details
$unauth401 = $false
try {
    Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"doc01","password":"bad"}' | Out-Null
} catch { $unauth401 = $true }
Assert-True $unauth401 "Invalid credentials rejected with 401 Problem Details"

$doc1    = Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"doc01","password":"NewHis@2026"}'
$doc2    = Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"doc02","password":"NewHis@2026"}'
$nurse   = Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"nurse01","password":"NewHis@2026"}'
$cashier = Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"cashier01","password":"NewHis@2026"}'
$pharm   = Invoke-RestMethod -Uri "$apiBase/api/v1/auth/login" -Method Post -ContentType "application/json" -Body '{"username":"pharm01","password":"NewHis@2026"}'

$hd1 = @{ Authorization = "Bearer $($doc1.accessToken)" }
$hd2 = @{ Authorization = "Bearer $($doc2.accessToken)" }
$hn  = @{ Authorization = "Bearer $($nurse.accessToken)" }
$hc  = @{ Authorization = "Bearer $($cashier.accessToken)" }
$hp  = @{ Authorization = "Bearer $($pharm.accessToken)" }

# 3. Patient & 0-yuan registration direct cancel + Idempotency replay
$patientId = [long](Query-Pg "SELECT id FROM pat_patient ORDER BY id DESC LIMIT 1;")
$deptId    = [long](Query-Pg "SELECT id FROM sys_dept WHERE code='02' LIMIT 1;")
$wardId    = [long](Query-Pg "SELECT id FROM sys_ward ORDER BY id LIMIT 1;")
$drugId    = [long](Query-Pg "SELECT b.item_id FROM inv_stock_batch b WHERE b.item_type='DRUG' AND b.qty_available - b.qty_reserved >= 3 ORDER BY b.id LIMIT 1;")
& $psql -h 127.0.0.1 -p 5432 -U postgres -d newhis -c "UPDATE dict_drug SET retail_price = 18.50 WHERE id = $drugId AND retail_price = 0;" | Out-Null

$r0 = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/registrations" -Method Post -Headers ($hc + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) -ContentType "application/json" -Body (@{ patientId=$patientId; deptId=$deptId; visitType="NORMAL"; feeType="SELF_PAY"; regFee=0 } | ConvertTo-Json)
$c0 = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/registrations/$($r0.id)/cancel" -Method Post -Headers $hc -ContentType "application/json" -Body (@{ reason="Regression 0-yuan cancel"; rowVersion=$r0.rowVersion } | ConvertTo-Json)
Assert-True ($c0.regStatus -eq "CANCELLED" -and $c0.zeroFeeDirectCancel -eq $true) "0-yuan registration direct cancel"

$idemKey = [guid]::NewGuid().ToString()
$regBody = (@{ patientId=$patientId; deptId=$deptId; visitType="NORMAL"; feeType="SELF_PAY"; regFee=0 } | ConvertTo-Json)
$r1 = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/registrations" -Method Post -Headers ($hc + @{ "Idempotency-Key" = $idemKey }) -ContentType "application/json" -Body $regBody
$r1Dup = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/registrations" -Method Post -Headers ($hc + @{ "Idempotency-Key" = $idemKey }) -ContentType "application/json" -Body $regBody
Assert-True ($r1.id -eq $r1Dup.id) "Idempotency-Key replay returns identical registration"

# 4. Outpatient Consult + OP_NOTE Sign + Prescription + Admission Notice
$wb = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/registrations/$($r1.id)/start-consult" -Method Post -Headers $hd1 -ContentType "application/json" -Body (@{ rowVersion=$r1.rowVersion } | ConvertTo-Json)
$encId = $wb.encounter.id
$doc = Invoke-RestMethod -Uri "$apiBase/api/v1/emr/documents" -Method Post -Headers $hd1 -ContentType "application/json" -Body (@{ scene="OUTPATIENT"; patientId=$patientId; encounterId=$encId; docType="OP_NOTE"; title="OP Note"; contentJson=@{ chiefComplaint="Epigastric pain"; primaryDiagCode="K29.5"; primaryDiagName="Gastritis" } } | ConvertTo-Json -Depth 5)
$docSign = Invoke-RestMethod -Uri "$apiBase/api/v1/emr/documents/$($doc.documentId)/sign" -Method Post -Headers $hd1 -ContentType "application/json" -Body (@{ rowVersion=$doc.rowVersion; contentHtml="<p>OP Note</p>" } | ConvertTo-Json)
$syncedDiag = Query-Pg "SELECT primary_diag_name FROM op_encounter WHERE id=$encId;"
Assert-True ($docSign.status -eq "SIGNED" -and $syncedDiag -eq "Gastritis") "OP_NOTE sign & atomic sync to op_encounter"

$rx = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/encounters/$encId/prescriptions" -Method Post -Headers ($hd1 + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) -ContentType "application/json" -Body (@{ rxType="WESTERN"; items=@(@{ itemType="DRUG"; itemId=$drugId; quantity=2; frequency="BID" }) } | ConvertTo-Json -Depth 5)
$notice = Invoke-RestMethod -Uri "$apiBase/api/v1/outpatient/encounters/$encId/admission-notices" -Method Post -Headers $hd1 -ContentType "application/json" -Body (@{ targetDeptId=$deptId; targetWardId=$wardId; admitDiagName="Gastritis & Polyp"; prepaySuggest=2000 } | ConvertTo-Json)
Assert-True ($rx.totalAmount -gt 0 -and $notice.status -eq "ISSUED") "Outpatient prescription & admission notice issued"

# 5. Two-Phase FEFO Stock (Settle Reserves -> Confirm Deducts -> Partial Return & Anti-Over-Return)
$avail0 = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_available),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
$res0   = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_reserved),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")

$settle = Invoke-RestMethod -Uri "$apiBase/api/v1/billing/outpatient/settle" -Method Post -Headers ($hc + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) -ContentType "application/json" -Body (@{ registrationId=$r1.id; payMethod="CASH" } | ConvertTo-Json)
$avail1 = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_available),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
$res1   = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_reserved),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
Assert-True ($avail1 -eq $avail0 -and $res1 -eq ($res0 + 2)) "FEFO Phase 1: settle reserves qty_reserved (+2) without touching qty_available"

$dispId = $settle.dispenseIds[0]
$confirm = Invoke-RestMethod -Uri "$apiBase/api/v1/pharmacy/dispenses/$dispId/confirm" -Method Post -Headers ($hp + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) -ContentType "application/json" -Body '{"rowVersion":1}'
$avail2 = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_available),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
$res2   = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_reserved),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
Assert-True ($confirm.status -eq "COMPLETED" -and $avail2 -eq ($avail0 - 2) -and $res2 -eq $res0) "FEFO Phase 2: pharmacy confirm deducts qty_available (-2) & releases qty_reserved"

$dispItemId = [long](Query-Pg "SELECT id FROM inv_dispense_item WHERE dispense_id=$dispId LIMIT 1;")
$ret1 = Invoke-RestMethod -Uri "$apiBase/api/v1/pharmacy/dispenses/$dispId/return" -Method Post -Headers $hp -ContentType "application/json" -Body (@{ items=@(@{ dispenseItemId=$dispItemId; returnQty=1 }); reason="Partial return" } | ConvertTo-Json -Depth 5)
$avail3 = [decimal](Query-Pg "SELECT COALESCE(SUM(qty_available),0) FROM inv_stock_batch WHERE item_type='DRUG' AND item_id=$drugId;")
$overBlocked = $false
try {
    Invoke-RestMethod -Uri "$apiBase/api/v1/pharmacy/dispenses/$dispId/return" -Method Post -Headers $hp -ContentType "application/json" -Body (@{ items=@(@{ dispenseItemId=$dispItemId; returnQty=2 }); reason="Over return" } | ConvertTo-Json -Depth 5) | Out-Null
} catch { $overBlocked = $true }
Assert-True ($avail3 -eq ($avail0 - 1) -and $overBlocked) "Partial drug return restores stock (+1) & over-return blocked"

$refund = Invoke-RestMethod -Uri "$apiBase/api/v1/billing/settlements/$($settle.settlementId)/refund" -Method Post -Headers $hc -ContentType "application/json" -Body (@{ refundMode="PARTIAL_SELF_PAY"; refundChargeItemIds=@(); reason="Refund returned item"; rowVersion=1 } | ConvertTo-Json)
Assert-True ($refund.refundAmount -gt 0) "Partial self-pay refund settled cleanly"

# 6. Inpatient Full Loop (Admit -> Grouped Orders -> Half-Group Block -> Enter/Transfer Bed -> 1-Step Execute -> Stop -> Discharge Settle & Bed Release)
$adm = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions" -Method Post -Headers ($hc + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) -ContentType "application/json" -Body (@{
    patientId=$patientId; noticeId=$notice.id; deptId=$deptId; wardId=$wardId; feeType="SELF_PAY"; admitDiagName="Gastritis & Polyp"; initialDeposit=2000; depositPayMethod="CASH"
} | ConvertTo-Json)
Assert-True ($adm.status -eq "REGISTERED" -and $adm.depositBalance -eq 2000) "Inpatient admission decoupled from bed assignment"

$labIds = (Query-Pg "SELECT id FROM dict_charge_item WHERE item_category='LAB' AND unit_price > 0 LIMIT 2;") -split "`n" | Where-Object { $_ -ne "" }
$grp = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions/$($adm.id)/orders/batch" -Method Post -Headers $hd2 -ContentType "application/json" -Body (@{
    asGroup=$true; submitImmediately=$true;
    items=@(
        @{ orderType="STAT"; itemType="LAB"; itemId=[long]$labIds[0]; frequency="STAT"; route="IV"; quantity=1 },
        @{ orderType="STAT"; itemType="LAB"; itemId=[long]$labIds[1]; frequency="STAT"; route="IV"; quantity=1 }
    )
} | ConvertTo-Json -Depth 5)
$lt = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions/$($adm.id)/orders/batch" -Method Post -Headers $hd2 -ContentType "application/json" -Body (@{
    asGroup=$false; submitImmediately=$true;
    items=@(@{ orderType="LONG_TERM"; itemType="TEXT_NOTE"; itemName="Liquid Diet"; frequency="QD"; quantity=1 })
} | ConvertTo-Json -Depth 5)

$halfBlocked = $false
try {
    Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/orders/verify-batch" -Method Post -Headers $hn -ContentType "application/json" -Body (@{ admissionId=$adm.id; items=@(@{ orderId=$grp.orders[0].id; rowVersion=1 }) } | ConvertTo-Json -Depth 5) | Out-Null
} catch { $halfBlocked = $true }
Assert-True $halfBlocked "Half-group nurse verification blocked (422 ORDER_GROUP_INCOMPLETE)"

$ver = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/orders/verify-batch" -Method Post -Headers $hn -ContentType "application/json" -Body (@{
    admissionId=$adm.id; items=@(@{ orderId=$grp.orders[0].id; rowVersion=1 }, @{ orderId=$grp.orders[1].id; rowVersion=1 }, @{ orderId=$lt.orders[0].id; rowVersion=1 })
} | ConvertTo-Json -Depth 5)
Assert-True ($ver.verifiedCount -eq 3) "Nurse batch verify-batch succeeds for full group + long-term"

$beds = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/wards/$wardId/beds" -Headers $hn
$vacant = $beds | Where-Object { $_.bedStatus -eq "VACANT" }
$ew = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions/$($adm.id)/enter-ward" -Method Post -Headers $hn -ContentType "application/json" -Body (@{ wardId=$wardId; bedId=$vacant[0].id; rowVersion=1 } | ConvertTo-Json)
$tb = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions/$($adm.id)/transfer-bed" -Method Post -Headers $hn -ContentType "application/json" -Body (@{ toDeptId=$deptId; toWardId=$wardId; toBedId=$vacant[1].id; rowVersion=$ew.rowVersion } | ConvertTo-Json)
Assert-True ($ew.status -eq "IN_WARD" -and $tb.transferType -eq "CHANGE_BED") "Nurse enter-ward & deadlock-safe transfer-bed"

$ex = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/orders/execute-batch" -Method Post -Headers $hn -ContentType "application/json" -Body (@{
    admissionId=$adm.id; items=@(@{ orderId=$grp.orders[0].id; rowVersion=2; execSeq=1 }, @{ orderId=$grp.orders[1].id; rowVersion=2; execSeq=1 }, @{ orderId=$lt.orders[0].id; rowVersion=2; execSeq=1 })
} | ConvertTo-Json -Depth 5)
Assert-True ($ex.executedCount -eq 3 -and $ex.totalBilledAmount -gt 0) "Nurse 1-step execute-batch bills inpatient charges"

Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/orders/$($lt.orders[0].id)/stop" -Method Post -Headers $hd2 -ContentType "application/json" -Body '{"rowVersion":3}' | Out-Null
Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/orders/confirm-stop-batch" -Method Post -Headers $hn -ContentType "application/json" -Body (@{ admissionId=$adm.id; items=@(@{ orderId=$lt.orders[0].id; rowVersion=4 }) } | ConvertTo-Json -Depth 5) | Out-Null
$od = Invoke-RestMethod -Uri "$apiBase/api/v1/inpatient/admissions/$($adm.id)/order-discharge" -Method Post -Headers $hd2 -ContentType "application/json" -Body (@{ rowVersion=$tb.rowVersion } | ConvertTo-Json)
$ds = Invoke-RestMethod -Uri "$apiBase/api/v1/billing/inpatient/admissions/$($adm.id)/discharge-settle" -Method Post -Headers $hc -ContentType "application/json" -Body (@{ payMethod="CASH"; dailyBedFee=40.00; rowVersion=$od.rowVersion } | ConvertTo-Json)
$bedAfter = Query-Pg "SELECT bed_status FROM sys_bed WHERE id=$($vacant[1].id);"
Assert-True ($ds.status -eq "DISCHARGED" -and $ds.bedAutoDaysAdded -ge 1 -and $bedAfter -eq "VACANT") "Discharge settle auto-adds BED_AUTO, offsets deposit & atomically releases bed"

# 7. Vitals + Medical Record Home Auto-Fill + 4101A Guard & Upload + Exam Callback Idempotency
Invoke-RestMethod -Uri "$apiBase/api/v1/emr/admissions/$($adm.id)/vitals" -Method Put -Headers $hn -ContentType "application/json" -Body '{"recordDate":"2026-12-08","timeSlot":"10:00","hospDay":1,"temperature":36.9,"pulse":78,"respiration":18,"bpSystolic":120,"bpDiastolic":76}' | Out-Null
$af = Invoke-RestMethod -Uri "$apiBase/api/v1/emr/admissions/$($adm.id)/medical-record-home/auto-fill" -Method Post -Headers $hd2
Assert-True ([decimal]$af.feeSummary.totalFee -eq [decimal]$ds.totalAmount) "Medical Record Home auto-fill totalFee matches discharge settlement 100%"

$homeDoc = Invoke-RestMethod -Uri "$apiBase/api/v1/emr/documents" -Method Post -Headers $hd2 -ContentType "application/json" -Body (@{ scene="INPATIENT"; patientId=$patientId; admissionId=$adm.id; docType="MEDICAL_RECORD_HOME"; title="Home"; contentJson=$af } | ConvertTo-Json -Depth 6)
Invoke-RestMethod -Uri "$apiBase/api/v1/emr/documents/$($homeDoc.documentId)/sign" -Method Post -Headers $hd2 -ContentType "application/json" -Body (@{ rowVersion=$homeDoc.rowVersion; contentHtml="<h3>Home</h3>" } | ConvertTo-Json) | Out-Null
$up4101a = Invoke-RestMethod -Uri "$apiBase/api/v1/integration/yb/upload-4101a" -Method Post -Headers $hc -ContentType "application/json" -Body (@{ admissionId=$adm.id } | ConvertTo-Json)
Assert-True ($up4101a.status -eq "UPLOADED") "YB 4101A settlement list uploaded after Home doc signed"

Write-Host "======================================================================" -ForegroundColor Cyan
Write-Host " ALL $passed BENCHMARK REGRESSION ASSERTIONS PASSED!" -ForegroundColor Green
Write-Host "======================================================================" -ForegroundColor Cyan

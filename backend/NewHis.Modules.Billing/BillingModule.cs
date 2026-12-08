using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Idempotency;

namespace NewHis.Modules.Billing;

public sealed record OutpatientPreSettleRequest(long RegistrationId, IReadOnlyList<long>? ChargeItemIds);

public sealed record OutpatientSettleRequest(
    long RegistrationId,
    IReadOnlyList<long>? ChargeItemIds,
    string PayMethod,       // CASH / WECHAT / ALIPAY / POS
    string? FeeType,        // SELF_PAY / YB_LOCAL
    long? PharmacyDeptId);

public sealed record RefundSettlementRequest(
    string RefundMode,      // FULL / PARTIAL_SELF_PAY / YB_CANCEL_AND_RESETTLE
    IReadOnlyList<long>? RefundChargeItemIds,
    string? Reason,
    int RowVersion);

public static class BillingModule
{
    public static IServiceCollection AddBillingModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapBillingEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/billing").WithTags("Billing & Settlement").RequireAuthorization();

        // 1. 查询待收费门诊费用明细
        group.MapGet("/outpatient/pending", async (long? registrationId, long? patientId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT c.id, c.registration_id AS "registrationId", r.reg_no AS "regNo",
                       c.patient_id AS "patientId", p.name AS "patientName", p.mrn,
                       c.source_type AS "sourceType", c.source_id AS "sourceId",
                       c.item_code AS "itemCode", c.item_name AS "itemName",
                       c.mr_fee_category AS "mrFeeCategory",
                       c.quantity, c.unit_price AS "unitPrice", c.amount,
                       c.billed_at AS "billedAt"
                FROM fin_charge_item c
                INNER JOIN op_registration r ON r.id = c.registration_id
                INNER JOIN pat_patient p ON p.id = c.patient_id
                WHERE c.scene = 'OUTPATIENT'
                  AND c.settlement_id IS NULL
                  AND c.quantity > 0
                  AND (@RegId IS NULL OR c.registration_id = @RegId)
                  AND (@PatientId IS NULL OR c.patient_id = @PatientId)
                ORDER BY c.registration_id DESC, c.id ASC;
                """, new { RegId = registrationId, PatientId = patientId }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 2. 门诊收费试算
        group.MapPost("/outpatient/pre-settle", async (OutpatientPreSettleRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var items = (await conn.QueryAsync<PendingChargeRow>(new CommandDefinition("""
                SELECT id AS Id, amount AS Amount, item_code AS ItemCode, item_name AS ItemName, quantity AS Quantity
                FROM fin_charge_item
                WHERE scene = 'OUTPATIENT' AND registration_id = @RegId AND settlement_id IS NULL AND quantity > 0
                  AND (@Ids::bigint[] IS NULL OR id = ANY(@Ids::bigint[]))
                ORDER BY id;
                """, new { RegId = req.RegistrationId, Ids = req.ChargeItemIds?.ToArray() }, cancellationToken: ct))).ToList();

            var total = items.Sum(x => x.Amount);
            return Results.Ok(new
            {
                registrationId = req.RegistrationId,
                itemCount = items.Count,
                totalAmount = total,
                ybFundPay = 0.00m,
                ybAcctPay = 0.00m,
                selfPay = total
            });
        });

        // 3. 门诊正式结算（含两阶段 FEFO 库存预占：只加 qty_reserved，不扣 qty_available！）
        group.MapPost("/outpatient/settle", async (
            OutpatientSettleRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IdempotencyStore idemStore,
            CancellationToken ct) =>
        {
            var actorUserId = GetActorUserId(principal);
            var staffId = GetStaffId(principal);
            var idemKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            Guid? leaseToken = null;
            if (!string.IsNullOrWhiteSpace(idemKey))
            {
                var hash = IdempotencyStore.ComputeRequestHash(JsonSerializer.Serialize(req));
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, "POST /api/v1/billing/outpatient/settle", hash, 60, ct);
                if (acq.IsReplay && acq.CachedBodyJson is not null)
                {
                    return Results.Content(acq.CachedBodyJson, "application/json", statusCode: acq.CachedStatus ?? 200);
                }
                leaseToken = acq.LeaseToken;
            }

            try
            {
                var settled = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
                {
                    // 铁律 1：患者级根锁
                    await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, req.RegistrationId, ct);

                    var reg = await conn.QuerySingleOrDefaultAsync<(long Id, long PatientId, string FeeType)>(new CommandDefinition(
                        "SELECT id, patient_id, fee_type FROM op_registration WHERE id = @Id;",
                        new { Id = req.RegistrationId }, tx, cancellationToken: ct));
                    if (reg.Id == 0)
                    {
                        throw new BusinessException(ErrorCodes.NotFound, "挂号记录不存在", $"未找到挂号 ID={req.RegistrationId}。", 404);
                    }

                    // 铁律 2：按 id ASC 锁定待结算费用行
                    var charges = (await conn.QueryAsync<PendingChargeRow>(new CommandDefinition("""
                        SELECT id AS Id, source_type AS SourceType, source_id AS SourceId,
                               item_code AS ItemCode, item_name AS ItemName,
                               quantity AS Quantity, unit_price AS UnitPrice, amount AS Amount
                        FROM fin_charge_item
                        WHERE scene = 'OUTPATIENT'
                          AND registration_id = @RegId
                          AND settlement_id IS NULL
                          AND quantity > 0
                          AND (@Ids::bigint[] IS NULL OR id = ANY(@Ids::bigint[]))
                        ORDER BY id ASC
                        FOR UPDATE;
                        """, new { RegId = req.RegistrationId, Ids = req.ChargeItemIds?.ToArray() }, tx, cancellationToken: ct))).ToList();

                    if (charges.Count == 0)
                    {
                        throw new BusinessException(ErrorCodes.ValidationFailed, "无待收费项目", "当前没有可结算的待收费明细。", 422);
                    }

                    var totalAmount = charges.Sum(c => c.Amount);
                    var feeType = string.IsNullOrWhiteSpace(req.FeeType) ? reg.FeeType : req.FeeType.Trim().ToUpperInvariant();
                    var settleNo = $"JS{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";

                    var settlementId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO fin_settlement
                            (settle_no, settle_type, scene, patient_id, registration_id, fee_type, total_amount, yb_fund_pay, yb_acct_pay, self_pay, status, settled_by)
                        VALUES
                            (@SettleNo, 'CHARGE', 'OUTPATIENT', @PatientId, @RegId, @FeeType, @Total, 0, 0, @Total, 'SETTLED', @SettledBy)
                        RETURNING id;
                        """, new
                    {
                        SettleNo = settleNo,
                        reg.PatientId,
                        RegId = req.RegistrationId,
                        FeeType = feeType,
                        Total = totalAmount,
                        SettledBy = staffId
                    }, tx, cancellationToken: ct));

                    var payMethod = string.IsNullOrWhiteSpace(req.PayMethod) ? "CASH" : req.PayMethod.Trim().ToUpperInvariant();
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_payment (settlement_id, pay_method, amount)
                        VALUES (@SettlementId, @PayMethod, @Amount);
                        """, new { SettlementId = settlementId, PayMethod = payMethod, Amount = totalAmount }, tx, cancellationToken: ct));

                    var invoiceNo = $"FP{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_invoice (invoice_no, settlement_id, invoice_amount, status, printed_count, issued_by)
                        VALUES (@InvoiceNo, @SettlementId, @Amount, 'ISSUED', 1, @IssuedBy);
                        """, new { InvoiceNo = invoiceNo, SettlementId = settlementId, Amount = totalAmount, IssuedBy = staffId }, tx, cancellationToken: ct));

                    var chargeIds = charges.Select(c => c.Id).ToArray();
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_charge_item SET settlement_id = @SettlementId WHERE id = ANY(@Ids);",
                        new { SettlementId = settlementId, Ids = chargeIds }, tx, cancellationToken: ct));

                    // 查找关联的药品处方明细，执行阶段一 FEFO 两步预占并生成 PENDING 发药单
                    var rxItemIds = charges.Where(c => c.SourceType == "OP_RX").Select(c => c.SourceId).ToArray();
                    var createdDispenseIds = new List<long>();

                    if (rxItemIds.Length > 0)
                    {
                        var rxItems = (await conn.QueryAsync<RxItemForDispenseRow>(new CommandDefinition("""
                            SELECT pi.id AS RxItemId, pi.prescription_id AS PrescriptionId,
                                   pi.item_type AS ItemType, pi.item_id AS ItemId,
                                   pi.quantity AS Quantity, pi.unit_price AS UnitPrice
                            FROM op_prescription_item pi
                            WHERE pi.id = ANY(@Ids)
                            ORDER BY pi.prescription_id, pi.id;
                            """, new { Ids = rxItemIds }, tx, cancellationToken: ct))).ToList();

                        var rxIds = rxItems.Select(x => x.PrescriptionId).Distinct().ToArray();
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE op_prescription SET status = 'PAID', row_version = row_version + 1 WHERE id = ANY(@Ids);",
                            new { Ids = rxIds }, tx, cancellationToken: ct));

                        var drugRxItems = rxItems.Where(x => x.ItemType == "DRUG").ToList();
                        if (drugRxItems.Count > 0)
                        {
                            var pharmacyDeptId = req.PharmacyDeptId
                                ?? await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                                    "SELECT id FROM sys_dept WHERE code = '20' OR name LIKE '%西药房%' LIMIT 1;", transaction: tx, cancellationToken: ct));

                            var drugIds = drugRxItems.Select(x => x.ItemId).Distinct().OrderBy(x => x).ToArray();

                            // V0.4 铁律：不加数量过滤、不加 LIMIT，按 id ASC 全锁候选批次，杜绝 PostgreSQL EvalPlanQual 误报缺货
                            var candidateBatches = (await conn.QueryAsync<StockBatchRow>(new CommandDefinition("""
                                SELECT id AS Id, item_id AS ItemId, batch_no AS BatchNo,
                                       expiry_date AS ExpiryDate, qty_available AS QtyAvailable, qty_reserved AS QtyReserved
                                FROM inv_stock_batch
                                WHERE warehouse_dept_id = @DeptId
                                  AND item_type = 'DRUG'
                                  AND item_id = ANY(@DrugIds)
                                ORDER BY id ASC
                                FOR UPDATE;
                                """, new { DeptId = pharmacyDeptId, DrugIds = drugIds }, tx, cancellationToken: ct))).ToList();

                            // 在内存按 (expiry_date ASC, id ASC) FEFO 分配预占
                            foreach (var grp in drugRxItems.GroupBy(x => x.PrescriptionId))
                            {
                                var dispNo = $"FY{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                                var dispenseId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                                    INSERT INTO inv_dispense
                                        (dispense_no, scene, pharmacy_dept_id, patient_id, source_type, source_id, settlement_id, direction, status)
                                    VALUES
                                        (@DispNo, 'OUTPATIENT', @DeptId, @PatientId, 'OP_RX', @RxId, @SettlementId, 'DISPENSE', 'PENDING')
                                    RETURNING id;
                                    """, new
                                {
                                    DispNo = dispNo,
                                    DeptId = pharmacyDeptId,
                                    reg.PatientId,
                                    RxId = grp.Key,
                                    SettlementId = settlementId
                                }, tx, cancellationToken: ct));
                                createdDispenseIds.Add(dispenseId);

                                foreach (var line in grp)
                                {
                                    var remaining = line.Quantity;
                                    var batches = candidateBatches
                                        .Where(b => b.ItemId == line.ItemId)
                                        .OrderBy(b => b.ExpiryDate)
                                        .ThenBy(b => b.Id)
                                        .ToList();

                                    foreach (var b in batches)
                                    {
                                        var free = b.QtyAvailable - b.QtyReserved;
                                        if (free <= 0) continue;
                                        var alloc = Math.Min(remaining, free);
                                        b.QtyReserved += alloc;
                                        remaining -= alloc;

                                        await conn.ExecuteAsync(new CommandDefinition("""
                                            UPDATE inv_stock_batch
                                            SET qty_reserved = qty_reserved + @Alloc, row_version = row_version + 1
                                            WHERE id = @BatchId;
                                            """, new { Alloc = alloc, BatchId = b.Id }, tx, cancellationToken: ct));

                                        await conn.ExecuteAsync(new CommandDefinition("""
                                            INSERT INTO inv_dispense_item (dispense_id, batch_id, item_type, item_id, quantity, unit_price)
                                            VALUES (@DispenseId, @BatchId, 'DRUG', @ItemId, @Qty, @UnitPrice);
                                            """, new
                                        {
                                            DispenseId = dispenseId,
                                            BatchId = b.Id,
                                            line.ItemId,
                                            Qty = alloc,
                                            line.UnitPrice
                                        }, tx, cancellationToken: ct));

                                        if (remaining <= 0) break;
                                    }

                                    if (remaining > 0)
                                    {
                                        throw new BusinessException(
                                            ErrorCodes.StockInsufficient,
                                            "药品库存不足",
                                            $"药品 ID={line.ItemId} 可用未预占库存不足（尚缺 {remaining}），无法完成收费预占。",
                                            422);
                                    }
                                }
                            }
                        }
                    }

                    return new
                    {
                        settlementId,
                        settleNo,
                        invoiceNo,
                        totalAmount,
                        selfPay = totalAmount,
                        payMethod,
                        status = "SETTLED",
                        dispenseIds = createdDispenseIds
                    };
                }, ct);

                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 200, JsonSerializer.Serialize(settled), ct);
                }
                return Results.Ok(settled);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.FailAsync(actorUserId, idemKey, leaseToken.Value, ct);
                }
                throw;
            }
        });

        // 4. 查询已结算单列表
        group.MapGet("/settlements", async (long? registrationId, DateTime? date, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var targetDate = (date ?? DateTime.Today).Date;
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT s.id, s.settle_no AS "settleNo", s.settle_type AS "settleType", s.scene,
                       s.patient_id AS "patientId", p.name AS "patientName", p.mrn,
                       s.registration_id AS "registrationId", s.fee_type AS "feeType",
                       s.total_amount AS "totalAmount", s.yb_fund_pay AS "ybFundPay",
                       s.yb_acct_pay AS "ybAcctPay", s.self_pay AS "selfPay",
                       s.status, s.settled_at AS "settledAt", s.row_version AS "rowVersion"
                FROM fin_settlement s
                INNER JOIN pat_patient p ON p.id = s.patient_id
                WHERE (@RegId IS NOT NULL AND s.registration_id = @RegId)
                   OR (@RegId IS NULL AND s.settled_at::date = @Date)
                ORDER BY s.id DESC
                LIMIT 100;
                """, new { RegId = registrationId, Date = targetDate }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 5. 门诊退费（自费支持全退/部分红冲；未发药自动取消发药单并释放 qty_reserved；医保部分退强制校验）
        group.MapPost("/settlements/{settlementId:long}/refund", async (
            long settlementId,
            RefundSettlementRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var orig = await conn.QuerySingleOrDefaultAsync<SettlementRow>(new CommandDefinition("""
                    SELECT id AS Id, settle_no AS SettleNo, scene AS Scene, patient_id AS PatientId,
                           registration_id AS RegistrationId, fee_type AS FeeType,
                           total_amount AS TotalAmount, status AS Status, row_version AS RowVersion
                    FROM fin_settlement WHERE id = @Id;
                    """, new { Id = settlementId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "结算单不存在", $"未找到结算单 ID={settlementId}。", 404);

                if (orig.RegistrationId.HasValue)
                {
                    await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, orig.RegistrationId.Value, ct);
                }

                orig = await conn.QuerySingleAsync<SettlementRow>(new CommandDefinition("""
                    SELECT id AS Id, settle_no AS SettleNo, scene AS Scene, patient_id AS PatientId,
                           registration_id AS RegistrationId, fee_type AS FeeType,
                           total_amount AS TotalAmount, status AS Status, row_version AS RowVersion
                    FROM fin_settlement WHERE id = @Id FOR UPDATE;
                    """, new { Id = settlementId }, tx, cancellationToken: ct));

                if (orig.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "结算单状态已变更，请刷新重试。", 409);
                }
                if (orig.Status != "SETTLED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可退费", $"结算单当前状态为 {orig.Status}。", 422);
                }

                var mode = req.RefundMode.Trim().ToUpperInvariant();
                if (mode == "PARTIAL_SELF_PAY" && orig.FeeType != "SELF_PAY")
                {
                    throw new BusinessException(
                        ErrorCodes.YbPartialRefundRequiresResettle,
                        "医保结算不支持直接部分红冲",
                        "国家医保结算单发生部分退费时，必须走 YB_CANCEL_AND_RESETTLE 两段式全退重结流程。",
                        422);
                }

                var charges = (await conn.QueryAsync<ChargeForRefundRow>(new CommandDefinition("""
                    SELECT id AS Id, source_type AS SourceType, source_id AS SourceId,
                           item_code AS ItemCode, item_name AS ItemName, mr_fee_category AS MrFeeCategory,
                           quantity AS Quantity, refunded_qty AS RefundedQty, unit_price AS UnitPrice, amount AS Amount
                    FROM fin_charge_item
                    WHERE settlement_id = @SettleId AND quantity > 0
                    ORDER BY id ASC
                    FOR UPDATE;
                    """, new { SettleId = settlementId }, tx, cancellationToken: ct))).ToList();

                var targetCharges = mode == "FULL"
                    ? charges.Where(c => c.RefundedQty < c.Quantity).ToList()
                    : charges.Where(c => req.RefundChargeItemIds != null && req.RefundChargeItemIds.Contains(c.Id) && c.RefundedQty < c.Quantity).ToList();

                // 检查关联发药单（遵循全局锁序：inv_dispense -> inv_stock_batch）
                var dispenses = (await conn.QueryAsync<DispenseStateRow>(new CommandDefinition("""
                    SELECT id AS Id, status AS Status
                    FROM inv_dispense
                    WHERE settlement_id = @SettleId AND direction = 'DISPENSE'
                    ORDER BY id ASC
                    FOR UPDATE;
                    """, new { SettleId = settlementId }, tx, cancellationToken: ct))).ToList();

                foreach (var disp in dispenses)
                {
                    if (disp.Status == "PENDING")
                    {
                        var dispItems = (await conn.QueryAsync<(long BatchId, decimal Quantity)>(new CommandDefinition("""
                            SELECT batch_id, quantity FROM inv_dispense_item WHERE dispense_id = @DispId ORDER BY batch_id ASC;
                            """, new { DispId = disp.Id }, tx, cancellationToken: ct))).ToList();

                        var batchIds = dispItems.Select(x => x.BatchId).Distinct().OrderBy(x => x).ToArray();
                        if (batchIds.Length > 0)
                        {
                            await conn.ExecuteAsync(new CommandDefinition(
                                "SELECT id FROM inv_stock_batch WHERE id = ANY(@Ids) ORDER BY id ASC FOR UPDATE;",
                                new { Ids = batchIds }, tx, cancellationToken: ct));

                            foreach (var di in dispItems)
                            {
                                await conn.ExecuteAsync(new CommandDefinition(
                                    "UPDATE inv_stock_batch SET qty_reserved = qty_reserved - @Qty, row_version = row_version + 1 WHERE id = @BatchId;",
                                    new { Qty = di.Quantity, BatchId = di.BatchId }, tx, cancellationToken: ct));
                            }
                        }

                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE inv_dispense SET status = 'CANCELLED', row_version = row_version + 1 WHERE id = @DispId;",
                            new { DispId = disp.Id }, tx, cancellationToken: ct));
                    }
                    else if (disp.Status == "COMPLETED")
                    {
                        var unreturned = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                            "SELECT COALESCE(SUM(quantity - returned_qty), 0) FROM inv_dispense_item WHERE dispense_id = @DispId;",
                            new { DispId = disp.Id }, tx, cancellationToken: ct));
                        if (mode == "FULL" && unreturned > 0)
                        {
                            throw new BusinessException(
                                ErrorCodes.OrderInvalidTransition,
                                "请先完成药房退药",
                                $"关联发药单 ID={disp.Id} 已发药，仍有 {unreturned} 数量未退药，请先在药房办理退药入库。",
                                422);
                        }
                    }
                }

                // 汇总本次待退金额（包含已通过退药生成的负费用行或新红冲行）
                decimal refundAmount = 0m;
                var refundSettleNo = $"TF{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                var refundSettleType = mode == "FULL" ? "FULL_REFUND" : "PARTIAL_REFUND";

                // 查找是否已有退药写入但尚未结算的负费用行
                var pendingReturnNegatives = (await conn.QueryAsync<ChargeForRefundRow>(new CommandDefinition("""
                    SELECT id AS Id, amount AS Amount, quantity AS Quantity
                    FROM fin_charge_item
                    WHERE registration_id = @RegId AND settlement_id IS NULL AND quantity < 0 AND return_dispense_item_id IS NOT NULL
                    ORDER BY id ASC
                    FOR UPDATE;
                    """, new { RegId = orig.RegistrationId }, tx, cancellationToken: ct))).ToList();

                refundAmount += Math.Abs(pendingReturnNegatives.Sum(x => x.Amount));

                foreach (var c in targetCharges)
                {
                    var remainQty = c.Quantity - c.RefundedQty;
                    var remainAmt = Math.Round(remainQty * c.UnitPrice, 2, MidpointRounding.AwayFromZero);
                    refundAmount += remainAmt;
                }

                if (refundAmount <= 0)
                {
                    throw new BusinessException(ErrorCodes.ValidationFailed, "无可退金额", "所选费用明细已全部退费。", 422);
                }

                var refundSettleId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO fin_settlement
                        (settle_no, settle_type, scene, patient_id, registration_id, fee_type, total_amount, yb_fund_pay, yb_acct_pay, self_pay, status, orig_settle_id, settled_by)
                    VALUES
                        (@SettleNo, @SettleType, @Scene, @PatientId, @RegId, @FeeType, @NegTotal, 0, 0, @NegTotal, 'SETTLED', @OrigId, @SettledBy)
                    RETURNING id;
                    """, new
                {
                    SettleNo = refundSettleNo,
                    SettleType = refundSettleType,
                    orig.Scene,
                    orig.PatientId,
                    RegId = orig.RegistrationId,
                    orig.FeeType,
                    NegTotal = -refundAmount,
                    OrigId = orig.Id,
                    SettledBy = staffId
                }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO fin_payment (settlement_id, pay_method, amount)
                    VALUES (@SettleId, 'CASH', @NegAmount);
                    """, new { SettleId = refundSettleId, NegAmount = -refundAmount }, tx, cancellationToken: ct));

                if (pendingReturnNegatives.Count > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_charge_item SET settlement_id = @RefundSettleId WHERE id = ANY(@Ids);",
                        new { RefundSettleId = refundSettleId, Ids = pendingReturnNegatives.Select(x => x.Id).ToArray() }, tx, cancellationToken: ct));
                }

                foreach (var c in targetCharges)
                {
                    var remainQty = c.Quantity - c.RefundedQty;
                    var remainAmt = Math.Round(remainQty * c.UnitPrice, 2, MidpointRounding.AwayFromZero);

                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_charge_item SET refunded_qty = refunded_qty + @Qty WHERE id = @Id;",
                        new { Qty = remainQty, c.Id }, tx, cancellationToken: ct));

                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_charge_item
                            (scene, patient_id, registration_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, settlement_id, orig_charge_id, billed_by)
                        VALUES
                            (@Scene, @PatientId, @RegId, @SourceType, @SourceId, CURRENT_DATE, @ItemCode, @ItemName, @MrCat, @NegQty, @UnitPrice, @NegAmt, @RefundSettleId, @OrigChargeId, @BilledBy);
                        """, new
                    {
                        orig.Scene,
                        orig.PatientId,
                        RegId = orig.RegistrationId,
                        c.SourceType,
                        c.SourceId,
                        c.ItemCode,
                        c.ItemName,
                        MrCat = c.MrFeeCategory,
                        NegQty = -remainQty,
                        c.UnitPrice,
                        NegAmt = -remainAmt,
                        RefundSettleId = refundSettleId,
                        OrigChargeId = c.Id,
                        BilledBy = staffId
                    }, tx, cancellationToken: ct));
                }

                if (mode == "FULL")
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_settlement SET status = 'REFUNDED', row_version = row_version + 1 WHERE id = @Id;",
                        new { orig.Id }, tx, cancellationToken: ct));
                }

                return new
                {
                    refundMode = mode,
                    origSettlementId = orig.Id,
                    refundSettlementId = refundSettleId,
                    refundSettleNo,
                    refundAmount
                };
            }, ct);

            return Results.Ok(res);
        });

        // 6. 收费员日结汇总
        group.MapGet("/daily-summary", async (DateTime? date, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var targetDate = (date ?? DateTime.Today).Date;
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var summary = await conn.QuerySingleAsync<DailySummaryDto>(new CommandDefinition("""
                SELECT
                    COUNT(*) FILTER (WHERE settle_type = 'CHARGE' AND status IN ('SETTLED', 'REFUNDED'))::int AS ChargeCount,
                    COALESCE(SUM(total_amount) FILTER (WHERE settle_type = 'CHARGE' AND status IN ('SETTLED', 'REFUNDED')), 0) AS GrossChargeAmount,
                    COUNT(*) FILTER (WHERE settle_type IN ('FULL_REFUND', 'PARTIAL_REFUND') AND status = 'SETTLED')::int AS RefundCount,
                    COALESCE(SUM(ABS(total_amount)) FILTER (WHERE settle_type IN ('FULL_REFUND', 'PARTIAL_REFUND') AND status = 'SETTLED'), 0) AS RefundAmount,
                    COALESCE(SUM(total_amount) FILTER (WHERE status IN ('SETTLED', 'REFUNDED')), 0) AS NetAmount
                FROM fin_settlement
                WHERE settled_at::date = @Date;
                """, new { Date = targetDate }, cancellationToken: ct));

            var byPayMethod = await conn.QueryAsync(new CommandDefinition("""
                SELECT p.pay_method AS "payMethod", COALESCE(SUM(p.amount), 0) AS "netAmount", COUNT(*)::int AS "txCount"
                FROM fin_payment p
                INNER JOIN fin_settlement s ON s.id = p.settlement_id
                WHERE s.settled_at::date = @Date AND s.status IN ('SETTLED', 'REFUNDED')
                GROUP BY p.pay_method
                ORDER BY p.pay_method;
                """, new { Date = targetDate }, cancellationToken: ct));

            return Results.Ok(new { date = targetDate.ToString("yyyy-MM-dd"), summary, byPayMethod });
        });

        group.MapInpatientBillingEndpoints();

        return api;
    }

    private static long GetActorUserId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("sub") ?? p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class PendingChargeRow
    {
        public long Id { get; init; }
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public string ItemCode { get; init; } = "";
        public string ItemName { get; init; } = "";
        public decimal Quantity { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal Amount { get; init; }
    }

    private sealed class RxItemForDispenseRow
    {
        public long RxItemId { get; init; }
        public long PrescriptionId { get; init; }
        public string ItemType { get; init; } = "";
        public long ItemId { get; init; }
        public decimal Quantity { get; init; }
        public decimal UnitPrice { get; init; }
    }

    private sealed class StockBatchRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public string BatchNo { get; init; } = "";
        public DateTime ExpiryDate { get; init; }
        public decimal QtyAvailable { get; init; }
        public decimal QtyReserved { get; set; }
    }

    private sealed class SettlementRow
    {
        public long Id { get; init; }
        public string SettleNo { get; init; } = "";
        public string Scene { get; init; } = "";
        public long PatientId { get; init; }
        public long? RegistrationId { get; init; }
        public string FeeType { get; init; } = "";
        public decimal TotalAmount { get; init; }
        public string Status { get; init; } = "";
        public int RowVersion { get; init; }
    }

    private sealed class ChargeForRefundRow
    {
        public long Id { get; init; }
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public string ItemCode { get; init; } = "";
        public string ItemName { get; init; } = "";
        public string MrFeeCategory { get; init; } = "";
        public decimal Quantity { get; init; }
        public decimal RefundedQty { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal Amount { get; init; }
    }

    private sealed class DispenseStateRow
    {
        public long Id { get; init; }
        public string Status { get; init; } = "";
    }

    private sealed class DailySummaryDto
    {
        public int ChargeCount { get; init; }
        public decimal GrossChargeAmount { get; init; }
        public int RefundCount { get; init; }
        public decimal RefundAmount { get; init; }
        public decimal NetAmount { get; init; }
    }
}

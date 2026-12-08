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

namespace NewHis.Modules.Pharmacy;

public sealed record ConfirmDispenseRequest(int RowVersion);

public sealed record ReturnDispenseItemInput(long DispenseItemId, decimal ReturnQty);
public sealed record ReturnDispenseRequest(IReadOnlyList<ReturnDispenseItemInput> Items, string? Reason);

public static class PharmacyModule
{
    public static IServiceCollection AddPharmacyModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapPharmacyEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/pharmacy").WithTags("Pharmacy & Inventory").RequireAuthorization();

        // 1. 药房发药队列（默认仅展示 PENDING，屏蔽 RESERVED_PENDING_PAY；支持查看 COMPLETED 以便办理退药）
        group.MapGet("/dispense-queue", async (string? status, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var st = string.IsNullOrWhiteSpace(status) ? "PENDING" : status.Trim().ToUpperInvariant();
            if (st == "RESERVED_PENDING_PAY")
            {
                return Results.Ok(Array.Empty<object>());
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var headers = (await conn.QueryAsync<DispenseHeaderRow>(new CommandDefinition("""
                SELECT d.id AS Id, d.dispense_no AS DispenseNo, d.scene AS Scene,
                       d.pharmacy_dept_id AS PharmacyDeptId, dp.name AS PharmacyDeptName,
                       d.patient_id AS PatientId, p.name AS PatientName, p.mrn AS Mrn,
                       d.source_type AS SourceType, d.source_id AS SourceId,
                       d.settlement_id AS SettlementId, d.status AS Status,
                       d.created_at AS CreatedAt, d.operated_at AS OperatedAt, d.row_version AS RowVersion
                FROM inv_dispense d
                INNER JOIN pat_patient p ON p.id = d.patient_id
                INNER JOIN sys_dept dp ON dp.id = d.pharmacy_dept_id
                WHERE d.direction = 'DISPENSE' AND d.status = @Status
                ORDER BY d.id DESC
                LIMIT 100;
                """, new { Status = st }, cancellationToken: ct))).ToList();

            var dispIds = headers.Select(h => h.Id).ToArray();
            var items = dispIds.Length == 0
                ? new List<DispenseItemRow>()
                : (await conn.QueryAsync<DispenseItemRow>(new CommandDefinition("""
                    SELECT di.id AS Id, di.dispense_id AS DispenseId, di.batch_id AS BatchId,
                           b.batch_no AS BatchNo, b.expiry_date AS ExpiryDate,
                           di.item_id AS ItemId, dr.drug_code AS DrugCode, dr.name AS DrugName, dr.base_unit AS Unit,
                           di.quantity AS Quantity, di.returned_qty AS ReturnedQty, di.unit_price AS UnitPrice
                    FROM inv_dispense_item di
                    INNER JOIN inv_stock_batch b ON b.id = di.batch_id
                    LEFT JOIN dict_drug dr ON dr.id = di.item_id
                    WHERE di.dispense_id = ANY(@Ids)
                    ORDER BY di.id ASC;
                    """, new { Ids = dispIds }, cancellationToken: ct))).ToList();

            var byDisp = items.GroupBy(i => i.DispenseId).ToDictionary(g => g.Key, g => g.ToList());
            return Results.Ok(headers.Select(h => new
            {
                h.Id, h.DispenseNo, h.Scene, h.PharmacyDeptId, h.PharmacyDeptName,
                h.PatientId, h.PatientName, h.Mrn, h.SourceType, h.SourceId,
                h.SettlementId, h.Status, h.CreatedAt, h.OperatedAt, h.RowVersion,
                items = byDisp.GetValueOrDefault(h.Id) ?? new List<DispenseItemRow>()
            }));
        });

        // 2. 确认发药（全系统唯一实扣 inv_stock_batch.qty_available 的入口！）
        group.MapPost("/dispenses/{dispenseId:long}/confirm", async (
            long dispenseId,
            ConfirmDispenseRequest req,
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
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, $"POST /api/v1/pharmacy/dispenses/{dispenseId}/confirm", hash, 60, ct);
                if (acq.IsReplay && acq.CachedBodyJson is not null)
                {
                    return Results.Content(acq.CachedBodyJson, "application/json", statusCode: acq.CachedStatus ?? 200);
                }
                leaseToken = acq.LeaseToken;
            }

            try
            {
                var result = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
                {
                    var disp = await conn.QuerySingleOrDefaultAsync<DispenseLockRow>(new CommandDefinition("""
                        SELECT id AS Id, dispense_no AS DispenseNo, pharmacy_dept_id AS PharmacyDeptId,
                               source_type AS SourceType, source_id AS SourceId, status AS Status, row_version AS RowVersion
                        FROM inv_dispense WHERE id = @Id FOR UPDATE;
                        """, new { Id = dispenseId }, tx, cancellationToken: ct))
                        ?? throw new BusinessException(ErrorCodes.NotFound, "发药单不存在", $"未找到发药单 ID={dispenseId}。", 404);

                    if (disp.RowVersion != req.RowVersion)
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "发药单状态已变更，请刷新队列。", 409);
                    }
                    if (disp.Status != "PENDING")
                    {
                        throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可确认发药", $"发药单当前状态为 {disp.Status}。", 422);
                    }

                    var lines = (await conn.QueryAsync<(long Id, long BatchId, decimal Quantity)>(new CommandDefinition("""
                        SELECT id, batch_id, quantity FROM inv_dispense_item WHERE dispense_id = @DispId ORDER BY batch_id ASC, id ASC;
                        """, new { DispId = dispenseId }, tx, cancellationToken: ct))).ToList();

                    // 按 batch_id ASC 一次性锁定所有涉及批次
                    var batchIds = lines.Select(l => l.BatchId).Distinct().OrderBy(x => x).ToArray();
                    await conn.ExecuteAsync(new CommandDefinition(
                        "SELECT id FROM inv_stock_batch WHERE id = ANY(@Ids) ORDER BY id ASC FOR UPDATE;",
                        new { Ids = batchIds }, tx, cancellationToken: ct));

                    foreach (var line in lines)
                    {
                        var qtyAfter = await conn.ExecuteScalarAsync<decimal?>(new CommandDefinition("""
                            UPDATE inv_stock_batch
                            SET qty_available = qty_available - @Qty,
                                qty_reserved = qty_reserved - @Qty,
                                row_version = row_version + 1
                            WHERE id = @BatchId AND qty_available >= @Qty AND qty_reserved >= @Qty
                            RETURNING qty_available;
                            """, new { Qty = line.Quantity, BatchId = line.BatchId }, tx, cancellationToken: ct));

                        if (!qtyAfter.HasValue)
                        {
                            throw new BusinessException(ErrorCodes.StockInsufficient, "批次核销失败", $"批次 ID={line.BatchId} 可用或预占库存异常，无法发药。", 422);
                        }

                        await conn.ExecuteAsync(new CommandDefinition("""
                            INSERT INTO inv_stock_ledger
                                (batch_id, warehouse_dept_id, change_type, qty_delta, qty_after, ref_type, ref_id, operated_by)
                            VALUES
                                (@BatchId, @DeptId, 'DISPENSE_OUT', @NegQty, @QtyAfter, 'DISPENSE', @DispId, @OpBy);
                            """, new
                        {
                            BatchId = line.BatchId,
                            DeptId = disp.PharmacyDeptId,
                            NegQty = -line.Quantity,
                            QtyAfter = qtyAfter.Value,
                            DispId = dispenseId,
                            OpBy = staffId
                        }, tx, cancellationToken: ct));
                    }

                    var nextVer = disp.RowVersion + 1;
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE inv_dispense
                        SET status = 'COMPLETED', operated_by = @OpBy, operated_at = NOW(), row_version = @NextVer
                        WHERE id = @Id;
                        """, new { Id = dispenseId, OpBy = staffId, NextVer = nextVer }, tx, cancellationToken: ct));

                    if (disp.SourceType == "OP_RX")
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE op_prescription SET status = 'DISPENSED', row_version = row_version + 1 WHERE id = @RxId;",
                            new { RxId = disp.SourceId }, tx, cancellationToken: ct));
                    }

                    return new { dispenseId, dispenseNo = disp.DispenseNo, status = "COMPLETED", lineCount = lines.Count, rowVersion = nextVer };
                }, ct);

                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 200, JsonSerializer.Serialize(result), ct);
                }
                return Results.Ok(result);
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

        // 3. 药房退药入库（支持同发药行多次部分退药，四步同事务原子落地防超退）
        group.MapPost("/dispenses/{dispenseId:long}/return", async (
            long dispenseId,
            ReturnDispenseRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Items is null || req.Items.Count == 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "退药明细为空", "请指定至少一条退药明细。", 400);
            }

            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var origDisp = await conn.QuerySingleOrDefaultAsync<DispenseForReturnRow>(new CommandDefinition("""
                    SELECT id AS Id, dispense_no AS DispenseNo, scene AS Scene,
                           pharmacy_dept_id AS PharmacyDeptId, patient_id AS PatientId,
                           source_type AS SourceType, source_id AS SourceId,
                           settlement_id AS SettlementId, status AS Status
                    FROM inv_dispense WHERE id = @Id FOR UPDATE;
                    """, new { Id = dispenseId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "发药单不存在", $"未找到发药单 ID={dispenseId}。", 404);

                if (origDisp.Status != "COMPLETED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可退药", $"仅已发药（COMPLETED）单据可退药，当前状态：{origDisp.Status}。", 422);
                }

                var retDispNo = $"TY{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                var retDispId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO inv_dispense
                        (dispense_no, scene, pharmacy_dept_id, patient_id, source_type, source_id, settlement_id, orig_dispense_id, direction, status, operated_by, operated_at)
                    VALUES
                        (@DispNo, @Scene, @DeptId, @PatientId, @SourceType, @SourceId, @SettlementId, @OrigId, 'RETURN', 'COMPLETED', @OpBy, NOW())
                    RETURNING id;
                    """, new
                {
                    DispNo = retDispNo,
                    origDisp.Scene,
                    DeptId = origDisp.PharmacyDeptId,
                    origDisp.PatientId,
                    origDisp.SourceType,
                    origDisp.SourceId,
                    origDisp.SettlementId,
                    OrigId = origDisp.Id,
                    OpBy = staffId
                }, tx, cancellationToken: ct));

                decimal totalReturnAmount = 0m;
                foreach (var it in req.Items)
                {
                    if (it.ReturnQty <= 0)
                    {
                        throw new BusinessException(ErrorCodes.ValidationFailed, "退药数量非法", "退药数量必须大于 0。", 400);
                    }

                    // 步骤 1：原子校验并累加 inv_dispense_item.returned_qty（0 行即拒绝防超退）
                    var origLine = await conn.QuerySingleOrDefaultAsync<OrigDispLineRow>(new CommandDefinition("""
                        UPDATE inv_dispense_item
                        SET returned_qty = returned_qty + @Qty
                        WHERE id = @Id AND dispense_id = @DispId AND returned_qty + @Qty <= quantity
                        RETURNING id AS Id, batch_id AS BatchId, item_type AS ItemType, item_id AS ItemId, unit_price AS UnitPrice;
                        """, new { Id = it.DispenseItemId, DispId = dispenseId, Qty = it.ReturnQty }, tx, cancellationToken: ct))
                        ?? throw new BusinessException(ErrorCodes.ValidationFailed, "退药数量超限", $"发药明细 ID={it.DispenseItemId} 累计退药数量超过原发药数量。", 422);

                    var retItemId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO inv_dispense_item (dispense_id, batch_id, item_type, item_id, orig_dispense_item_id, quantity, unit_price)
                        VALUES (@RetDispId, @BatchId, @ItemType, @ItemId, @OrigLineId, @Qty, @UnitPrice)
                        RETURNING id;
                        """, new
                    {
                        RetDispId = retDispId,
                        origLine.BatchId,
                        origLine.ItemType,
                        origLine.ItemId,
                        OrigLineId = origLine.Id,
                        Qty = it.ReturnQty,
                        origLine.UnitPrice
                    }, tx, cancellationToken: ct));

                    // 步骤 2：锁定原批次并写入 RETURN_IN 库存流水
                    var qtyAfter = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition("""
                        UPDATE inv_stock_batch
                        SET qty_available = qty_available + @Qty, row_version = row_version + 1
                        WHERE id = @BatchId
                        RETURNING qty_available;
                        """, new { Qty = it.ReturnQty, origLine.BatchId }, tx, cancellationToken: ct));

                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO inv_stock_ledger
                            (batch_id, warehouse_dept_id, change_type, qty_delta, qty_after, ref_type, ref_id, operated_by)
                        VALUES
                            (@BatchId, @DeptId, 'RETURN_IN', @Qty, @QtyAfter, 'DISPENSE', @RetDispId, @OpBy);
                        """, new
                    {
                        origLine.BatchId,
                        DeptId = origDisp.PharmacyDeptId,
                        Qty = it.ReturnQty,
                        QtyAfter = qtyAfter,
                        RetDispId = retDispId,
                        OpBy = staffId
                    }, tx, cancellationToken: ct));

                    // 步骤 3 & 4：更新原正费用行 refunded_qty 并写入带 return_dispense_item_id 的负数费用行
                    var origCharge = await conn.QuerySingleOrDefaultAsync<OrigChargeRow>(new CommandDefinition("""
                        SELECT c.id AS Id, c.registration_id AS RegistrationId, c.admission_id AS AdmissionId,
                               c.source_type AS SourceType, c.source_id AS SourceId,
                               c.item_code AS ItemCode, c.item_name AS ItemName,
                               c.mr_fee_category AS MrFeeCategory, c.unit_price AS UnitPrice
                        FROM fin_charge_item c
                        INNER JOIN dict_drug dr ON dr.drug_code = c.item_code
                        WHERE c.settlement_id = @SettleId
                          AND dr.id = @ItemId
                          AND c.quantity > 0
                          AND c.refunded_qty + @Qty <= c.quantity
                        ORDER BY c.id ASC
                        LIMIT 1
                        FOR UPDATE;
                        """, new { SettleId = origDisp.SettlementId, origLine.ItemId, Qty = it.ReturnQty }, tx, cancellationToken: ct));

                    if (origCharge is not null)
                    {
                        var retAmt = Math.Round(it.ReturnQty * origCharge.UnitPrice, 2, MidpointRounding.AwayFromZero);
                        totalReturnAmount += retAmt;

                        await conn.ExecuteAsync(new CommandDefinition(
                            "UPDATE fin_charge_item SET refunded_qty = refunded_qty + @Qty WHERE id = @Id;",
                            new { Qty = it.ReturnQty, origCharge.Id }, tx, cancellationToken: ct));

                        await conn.ExecuteAsync(new CommandDefinition("""
                            INSERT INTO fin_charge_item
                                (scene, patient_id, registration_id, admission_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, orig_charge_id, return_dispense_item_id, billed_by)
                            VALUES
                                (@Scene, @PatientId, @RegId, @AdmId, @SourceType, @SourceId, CURRENT_DATE, @ItemCode, @ItemName, @MrCat, @NegQty, @UnitPrice, @NegAmt, @OrigChargeId, @RetItemId, @BilledBy);
                            """, new
                        {
                            origDisp.Scene,
                            origDisp.PatientId,
                            RegId = origCharge.RegistrationId,
                            AdmId = origCharge.AdmissionId,
                            origCharge.SourceType,
                            origCharge.SourceId,
                            origCharge.ItemCode,
                            origCharge.ItemName,
                            MrCat = origCharge.MrFeeCategory,
                            NegQty = -it.ReturnQty,
                            origCharge.UnitPrice,
                            NegAmt = -retAmt,
                            OrigChargeId = origCharge.Id,
                            RetItemId = retItemId,
                            BilledBy = staffId
                        }, tx, cancellationToken: ct));
                    }
                }

                return new { returnDispenseId = retDispId, returnDispenseNo = retDispNo, totalReturnAmount };
            }, ct);

            return Results.Ok(res);
        });

        group.MapInventoryEndpoints();

        return api;
    }

    private static long GetActorUserId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("sub") ?? p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class DispenseHeaderRow
    {
        public long Id { get; init; }
        public string DispenseNo { get; init; } = "";
        public string Scene { get; init; } = "";
        public long PharmacyDeptId { get; init; }
        public string PharmacyDeptName { get; init; } = "";
        public long PatientId { get; init; }
        public string PatientName { get; init; } = "";
        public string Mrn { get; init; } = "";
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public long? SettlementId { get; init; }
        public string Status { get; init; } = "";
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? OperatedAt { get; init; }
        public int RowVersion { get; init; }
    }

    private sealed class DispenseItemRow
    {
        public long Id { get; init; }
        public long DispenseId { get; init; }
        public long BatchId { get; init; }
        public string BatchNo { get; init; } = "";
        public DateTime ExpiryDate { get; init; }
        public long ItemId { get; init; }
        public string? DrugCode { get; init; }
        public string? DrugName { get; init; }
        public string? Unit { get; init; }
        public decimal Quantity { get; init; }
        public decimal ReturnedQty { get; init; }
        public decimal UnitPrice { get; init; }
    }

    private sealed class DispenseLockRow
    {
        public long Id { get; init; }
        public string DispenseNo { get; init; } = "";
        public long PharmacyDeptId { get; init; }
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public string Status { get; init; } = "";
        public int RowVersion { get; init; }
    }

    private sealed class DispenseForReturnRow
    {
        public long Id { get; init; }
        public string DispenseNo { get; init; } = "";
        public string Scene { get; init; } = "";
        public long PharmacyDeptId { get; init; }
        public long PatientId { get; init; }
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public long? SettlementId { get; init; }
        public string Status { get; init; } = "";
    }

    private sealed class OrigDispLineRow
    {
        public long Id { get; init; }
        public long BatchId { get; init; }
        public string ItemType { get; init; } = "";
        public long ItemId { get; init; }
        public decimal UnitPrice { get; init; }
    }

    private sealed class OrigChargeRow
    {
        public long Id { get; init; }
        public long? RegistrationId { get; init; }
        public long? AdmissionId { get; init; }
        public string SourceType { get; init; } = "";
        public long SourceId { get; init; }
        public string ItemCode { get; init; } = "";
        public string ItemName { get; init; } = "";
        public string MrFeeCategory { get; init; } = "";
        public decimal UnitPrice { get; init; }
    }
}

using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;

namespace NewHis.Modules.Orders;

public sealed record CreateIpOrderItemInput(
    string OrderType,       // LONG_TERM / STAT / DISCHARGE_MED
    string ItemType,        // DRUG / HERBAL / LAB / EXAM / TREATMENT / NURSING / DIET / TEXT_NOTE
    long? ItemId,
    string? ItemName,       // TEXT_NOTE 必填；其余自动从字典带出
    string? Dosage,
    decimal? SingleDoseQty,
    int? HerbalDoses,
    string? DecoctionMethod,
    string? Frequency,
    string? Route,
    decimal Quantity,
    long? ExecDeptId,
    string? Remark);

public sealed record BatchCreateOrdersRequest(
    bool AsGroup,           // true 时由后端序列 ip_order_group_seq 分配统一 group_no
    bool SubmitImmediately, // 默认 true 直接 SUBMITTED
    IReadOnlyList<CreateIpOrderItemInput> Items);

public sealed record OrderActionItem(long OrderId, int RowVersion, int ExecSeq = 1);
public sealed record BatchVerifyOrdersRequest(long AdmissionId, IReadOnlyList<OrderActionItem> Items);
public sealed record BatchExecuteOrdersRequest(long AdmissionId, DateTime? ExecDate, IReadOnlyList<OrderActionItem> Items);
public sealed record BatchConfirmStopRequest(long AdmissionId, IReadOnlyList<OrderActionItem> Items);
public sealed record SingleOrderActionRequest(int RowVersion, string? Reason);

public static class OrdersModule
{
    public static IServiceCollection AddOrdersModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapOrdersEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/inpatient").WithTags("Inpatient Orders & Nurse Execution").RequireAuthorization();

        // 1. 查询患者住院医嘱（附带透明化 allowedActions / disabledReasons）
        group.MapGet("/admissions/{admissionId:long}/orders", async (
            long admissionId,
            string? orderType,
            string? status,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var admStatus = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM ip_admission WHERE id = @Id;", new { Id = admissionId }, cancellationToken: ct))
                ?? throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);

            var rows = (await conn.QueryAsync<IpOrderRow>(new CommandDefinition("""
                SELECT o.id AS Id, o.order_no AS OrderNo, o.admission_id AS AdmissionId,
                       o.group_no AS GroupNo, o.order_type AS OrderType, o.item_type AS ItemType,
                       o.item_id AS ItemId, o.item_code AS ItemCode, o.item_name AS ItemName,
                       o.dosage AS Dosage, o.frequency AS Frequency, o.route AS Route,
                       o.quantity AS Quantity, o.unit AS Unit, o.unit_price AS UnitPrice,
                       o.remark AS Remark, o.status AS Status,
                       o.ordered_at AS OrderedAt, s1.name AS OrderedByName,
                       o.verified_at AS VerifiedAt, s2.name AS VerifiedByName,
                       o.stopped_at AS StoppedAt, o.stop_verified_at AS StopVerifiedAt,
                       o.row_version AS RowVersion
                FROM ip_order o
                LEFT JOIN sys_staff s1 ON s1.id = o.ordered_by
                LEFT JOIN sys_staff s2 ON s2.id = o.verified_by
                WHERE o.admission_id = @AdmId
                  AND (@OrderType IS NULL OR o.order_type = @OrderType)
                  AND (@Status IS NULL OR o.status = @Status)
                ORDER BY o.id DESC;
                """, new
            {
                AdmId = admissionId,
                OrderType = string.IsNullOrWhiteSpace(orderType) ? null : orderType.Trim().ToUpperInvariant(),
                Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant()
            }, cancellationToken: ct))).ToList();

            return Results.Ok(rows.Select(r =>
            {
                var (allowed, disabled) = ComputeOrderActions(r.Status, r.OrderType, admStatus);
                return new
                {
                    r.Id, r.OrderNo, r.AdmissionId, r.GroupNo, r.OrderType, r.ItemType,
                    r.ItemId, r.ItemCode, r.ItemName, r.Dosage, r.Frequency, r.Route,
                    r.Quantity, r.Unit, r.UnitPrice, r.Remark, r.Status,
                    r.OrderedAt, r.OrderedByName, r.VerifiedAt, r.VerifiedByName,
                    r.StoppedAt, r.StopVerifiedAt, r.RowVersion,
                    allowedActions = allowed,
                    disabledReasons = disabled
                };
            }));
        });

        // 2. 医生批量开立医嘱（严禁指定执行护士；成组由后端序列统一分配 group_no）
        group.MapPost("/admissions/{admissionId:long}/orders/batch", async (
            long admissionId,
            BatchCreateOrdersRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Items is null || req.Items.Count == 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "医嘱列表为空", "请至少录入一条医嘱。", 400);
            }

            var staffId = GetStaffId(principal);
            var created = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, long PatientId, string Status)>(new CommandDefinition(
                    "SELECT id, patient_id, status FROM ip_admission WHERE id = @Id;",
                    new { Id = admissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);
                }
                if (adm.Status is "DISCHARGED" or "CANCELLED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可开立医嘱", $"患者住院状态为 {adm.Status}。", 422);
                }

                int? groupNo = null;
                if (req.AsGroup && req.Items.Count > 1)
                {
                    // 成组一致性校验：同组频次、给药途径与执行科室必须一致
                    var first = req.Items[0];
                    if (req.Items.Any(i => i.Frequency != first.Frequency || i.Route != first.Route || i.ExecDeptId != first.ExecDeptId))
                    {
                        throw new BusinessException(ErrorCodes.ValidationFailed, "成组医嘱属性不一致", "同组医嘱的频次、给药途径与执行科室必须完全一致。", 400);
                    }
                    groupNo = (int)await conn.ExecuteScalarAsync<long>(
                        new CommandDefinition("SELECT nextval('ip_order_group_seq');", transaction: tx, cancellationToken: ct));
                }

                var initStatus = req.SubmitImmediately ? "SUBMITTED" : "DRAFT";
                var results = new List<object>();

                foreach (var it in req.Items)
                {
                    var orderType = it.OrderType.Trim().ToUpperInvariant();
                    var itemType = it.ItemType.Trim().ToUpperInvariant();
                    var orderNo = $"ORD{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(100, 999)}";

                    string? itemCode = null, unit = null;
                    string itemName = it.ItemName?.Trim() ?? "";
                    decimal unitPrice = 0m;
                    long? execDeptId = it.ExecDeptId;

                    if (itemType == "TEXT_NOTE")
                    {
                        if (string.IsNullOrWhiteSpace(itemName))
                        {
                            throw new BusinessException(ErrorCodes.ValidationFailed, "文字嘱托内容为空", "文字嘱托必须填写内容。", 400);
                        }
                    }
                    else if (itemType is "DRUG" or "HERBAL")
                    {
                        var drug = await conn.QuerySingleOrDefaultAsync<(string Code, string Name, string Unit, decimal Price)>(new CommandDefinition(
                            "SELECT drug_code, name, base_unit, retail_price FROM dict_drug WHERE id = @Id;",
                            new { Id = it.ItemId }, tx, cancellationToken: ct));
                        if (string.IsNullOrEmpty(drug.Code))
                        {
                            throw new BusinessException(ErrorCodes.NotFound, "药品不存在", $"未找到药品 ID={it.ItemId}。", 404);
                        }
                        itemCode = drug.Code;
                        itemName = drug.Name;
                        unit = drug.Unit;
                        unitPrice = drug.Price;
                    }
                    else
                    {
                        var ci = await conn.QuerySingleOrDefaultAsync<(string Code, string Name, string Unit, decimal Price, long? ExecDeptId)>(new CommandDefinition(
                            "SELECT item_code, name, unit, unit_price, default_exec_dept_id FROM dict_charge_item WHERE id = @Id;",
                            new { Id = it.ItemId }, tx, cancellationToken: ct));
                        if (string.IsNullOrEmpty(ci.Code))
                        {
                            throw new BusinessException(ErrorCodes.NotFound, "诊疗项目不存在", $"未找到诊疗项目 ID={it.ItemId}。", 404);
                        }
                        itemCode = ci.Code;
                        itemName = ci.Name;
                        unit = ci.Unit;
                        unitPrice = ci.Price;
                        execDeptId ??= ci.ExecDeptId;
                    }

                    var qty = it.Quantity > 0 ? it.Quantity : 1m;
                    if (itemType == "HERBAL" && it.SingleDoseQty.HasValue && it.HerbalDoses.HasValue && it.HerbalDoses.Value > 0)
                    {
                        qty = it.SingleDoseQty.Value * it.HerbalDoses.Value;
                    }

                    var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO ip_order
                            (order_no, admission_id, patient_id, group_no, order_type, item_type, item_id, item_code, item_name,
                             dosage, single_dose_qty, herbal_doses, decoction_method, frequency, route, quantity, unit, unit_price, exec_dept_id, remark, status, ordered_by)
                        VALUES
                            (@OrderNo, @AdmId, @PatientId, @GroupNo, @OrderType, @ItemType, @ItemId, @ItemCode, @ItemName,
                             @Dosage, @SingleDoseQty, @HerbalDoses, @DecoctionMethod, @Frequency, @Route, @Qty, @Unit, @UnitPrice, @ExecDeptId, @Remark, @Status, @OrderedBy)
                        RETURNING id;
                        """, new
                    {
                        OrderNo = orderNo,
                        AdmId = admissionId,
                        adm.PatientId,
                        GroupNo = groupNo,
                        OrderType = orderType,
                        ItemType = itemType,
                        it.ItemId,
                        ItemCode = itemCode,
                        ItemName = itemName,
                        it.Dosage,
                        it.SingleDoseQty,
                        it.HerbalDoses,
                        it.DecoctionMethod,
                        it.Frequency,
                        it.Route,
                        Qty = qty,
                        Unit = unit,
                        UnitPrice = unitPrice,
                        ExecDeptId = execDeptId,
                        it.Remark,
                        Status = initStatus,
                        OrderedBy = staffId
                    }, tx, cancellationToken: ct));

                    results.Add(new { id, orderNo, groupNo, orderType, itemType, itemName, status = initStatus, rowVersion = 1 });
                }

                return new { admissionId, groupNo, createdCount = results.Count, orders = results };
            }, ct);

            return Results.Created($"/api/v1/inpatient/admissions/{admissionId}/orders", created);
        });

        // 3. 护士站批量医嘱审核（SUBMITTED -> VERIFIED，自动记录当前登录护士，强制成组完整性校验）
        group.MapPost("/orders/verify-batch", async (
            BatchVerifyOrdersRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Items is null || req.Items.Count == 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "未选择医嘱", "请至少勾选一条待审核医嘱。", 400);
            }

            var nurseId = GetStaffId(principal);
            var nurseName = principal.FindFirstValue("display_name") ?? "护士";
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, req.AdmissionId, ct);

                var orderIds = req.Items.Select(i => i.OrderId).Distinct().OrderBy(x => x).ToArray();
                var orders = (await conn.QueryAsync<OrderLockRow>(new CommandDefinition("""
                    SELECT id AS Id, order_no AS OrderNo, group_no AS GroupNo, order_type AS OrderType,
                           item_type AS ItemType, item_id AS ItemId, item_code AS ItemCode, item_name AS ItemName,
                           quantity AS Quantity, unit_price AS UnitPrice, status AS Status, row_version AS RowVersion
                    FROM ip_order
                    WHERE admission_id = @AdmId AND id = ANY(@Ids)
                    ORDER BY id ASC
                    FOR UPDATE;
                    """, new { AdmId = req.AdmissionId, Ids = orderIds }, tx, cancellationToken: ct))).ToList();

                if (orders.Count != orderIds.Length)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "部分医嘱不存在", "所选医嘱中包含不存在或不属于当前患者的记录。", 404);
                }

                // 强制成组完整性校验（防半组审核）
                await EnsureGroupCompletenessAsync(conn, tx, req.AdmissionId, orders, new[] { "SUBMITTED" }, ct);

                var verMap = req.Items.ToDictionary(i => i.OrderId, i => i.RowVersion);
                foreach (var o in orders)
                {
                    if (o.RowVersion != verMap[o.Id])
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", $"医嘱 {o.OrderNo} 已被修改，请刷新。", 409);
                    }
                    if (o.Status != "SUBMITTED")
                    {
                        throw new BusinessException(ErrorCodes.OrderInvalidTransition, "医嘱状态不可审核", $"医嘱 {o.OrderNo} 当前状态为 {o.Status}。", 422);
                    }
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_order
                    SET status = 'VERIFIED', verified_by = @NurseId, verified_at = NOW(), row_version = row_version + 1
                    WHERE id = ANY(@Ids);
                    """, new { NurseId = nurseId, Ids = orderIds }, tx, cancellationToken: ct));

                return new { verifiedCount = orders.Count, verifiedBy = nurseName, verifiedAt = DateTimeOffset.Now };
            }, ct);

            return Results.Ok(res);
        });

        // 4. 护士站批量医嘱执行并计费（一步完成执行记录 + 费用入账 + 药品 FEFO 预占）
        group.MapPost("/orders/execute-batch", async (
            BatchExecuteOrdersRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Items is null || req.Items.Count == 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "未选择医嘱", "请至少勾选一条已审核医嘱。", 400);
            }

            var nurseId = GetStaffId(principal);
            var nurseName = principal.FindFirstValue("display_name") ?? "护士";
            var execDate = (req.ExecDate ?? DateTime.Today).Date;
            var execBatchId = Guid.NewGuid();

            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, req.AdmissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, long PatientId, string Status)>(new CommandDefinition(
                    "SELECT id, patient_id, status FROM ip_admission WHERE id = @Id;",
                    new { Id = req.AdmissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={req.AdmissionId}。", 404);
                }
                if (adm.Status != "IN_WARD")
                {
                    throw new BusinessException(ErrorCodes.AdmissionNotInWard, "患者未入区分床", "患者尚未完成护士站入区分床，暂不可执行住院医嘱。", 422);
                }

                var orderIds = req.Items.Select(i => i.OrderId).Distinct().OrderBy(x => x).ToArray();
                var orders = (await conn.QueryAsync<OrderLockRow>(new CommandDefinition("""
                    SELECT id AS Id, order_no AS OrderNo, group_no AS GroupNo, order_type AS OrderType,
                           item_type AS ItemType, item_id AS ItemId, item_code AS ItemCode, item_name AS ItemName,
                           quantity AS Quantity, unit_price AS UnitPrice, status AS Status, row_version AS RowVersion
                    FROM ip_order
                    WHERE admission_id = @AdmId AND id = ANY(@Ids)
                    ORDER BY id ASC
                    FOR UPDATE;
                    """, new { AdmId = req.AdmissionId, Ids = orderIds }, tx, cancellationToken: ct))).ToList();

                await EnsureGroupCompletenessAsync(conn, tx, req.AdmissionId, orders, new[] { "VERIFIED", "EXECUTING" }, ct);

                var reqMap = req.Items.ToDictionary(i => i.OrderId);
                decimal totalBilled = 0m;
                foreach (var o in orders)
                {
                    if (o.RowVersion != reqMap[o.Id].RowVersion)
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", $"医嘱 {o.OrderNo} 版本已变，请刷新。", 409);
                    }
                    var validStatus = o.OrderType == "LONG_TERM"
                        ? o.Status is "VERIFIED" or "EXECUTING"
                        : o.Status == "VERIFIED";
                    if (!validStatus)
                    {
                        throw new BusinessException(ErrorCodes.OrderInvalidTransition, "医嘱不可执行", $"医嘱 {o.OrderNo} 当前状态为 {o.Status}。", 422);
                    }
                    if (o.ItemType != "TEXT_NOTE")
                    {
                        totalBilled += Math.Round(o.Quantity * o.UnitPrice, 2, MidpointRounding.AwayFromZero);
                    }
                }

                // 校验预交金余额 + 欠费额度（防读偏斜，已在 ip_admission FOR UPDATE 锁内）
                var overdraftStr = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT config_value FROM sys_config WHERE config_key = 'IP_DEPOSIT_OVERDRAFT_LIMIT';", transaction: tx, cancellationToken: ct));
                var overdraftLimit = decimal.TryParse(overdraftStr, out var lim) ? lim : 500m;
                var depositBal = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT COALESCE((SELECT balance_after FROM fin_deposit_ledger WHERE admission_id = @Id ORDER BY id DESC LIMIT 1), 0);",
                    new { Id = req.AdmissionId }, tx, cancellationToken: ct));
                var existingFees = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT COALESCE(SUM(amount), 0) FROM fin_charge_item WHERE admission_id = @Id AND settlement_id IS NULL;",
                    new { Id = req.AdmissionId }, tx, cancellationToken: ct));

                if (depositBal + overdraftLimit < existingFees + totalBilled)
                {
                    throw new BusinessException(
                        ErrorCodes.DepositInsufficient,
                        "住院预交金不足",
                        $"预交金 ¥{depositBal:F2} + 欠费额度 ¥{overdraftLimit:F2} 不足以覆盖累计费用 ¥{existingFees + totalBilled:F2}，请先补交预交金。",
                        422);
                }

                // 药品医嘱准备 FEFO 候选批次（按 id ASC 全锁）
                var drugOrders = orders.Where(o => o.ItemType is "DRUG" or "HERBAL" && o.ItemId.HasValue).ToList();
                var pharmacyDeptId = drugOrders.Count > 0
                    ? await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT id FROM sys_dept WHERE code = '20' OR name LIKE '%西药房%' LIMIT 1;", transaction: tx, cancellationToken: ct))
                    : 0L;

                List<BatchStockRow> candidateBatches = new();
                if (drugOrders.Count > 0)
                {
                    var drugIds = drugOrders.Select(d => d.ItemId!.Value).Distinct().OrderBy(x => x).ToArray();
                    candidateBatches = (await conn.QueryAsync<BatchStockRow>(new CommandDefinition("""
                        SELECT id AS Id, item_id AS ItemId, expiry_date AS ExpiryDate,
                               qty_available AS QtyAvailable, qty_reserved AS QtyReserved
                        FROM inv_stock_batch
                        WHERE warehouse_dept_id = @DeptId AND item_type = 'DRUG' AND item_id = ANY(@DrugIds)
                        ORDER BY id ASC
                        FOR UPDATE;
                        """, new { DeptId = pharmacyDeptId, DrugIds = drugIds }, tx, cancellationToken: ct))).ToList();
                }

                var results = new List<object>();
                foreach (var o in orders)
                {
                    var execSeq = Math.Max(1, reqMap[o.Id].ExecSeq);
                    var amount = o.ItemType == "TEXT_NOTE" ? 0m : Math.Round(o.Quantity * o.UnitPrice, 2, MidpointRounding.AwayFromZero);

                    var execId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO ip_order_execution
                            (order_id, admission_id, group_no, exec_batch_id, exec_date, exec_seq, exec_status, exec_qty, exec_amount, executed_by)
                        VALUES
                            (@OrderId, @AdmId, @GroupNo, @BatchId, @ExecDate, @ExecSeq, 'EXECUTED', @Qty, @Amount, @NurseId)
                        RETURNING id;
                        """, new
                    {
                        OrderId = o.Id,
                        AdmId = req.AdmissionId,
                        o.GroupNo,
                        BatchId = execBatchId,
                        ExecDate = execDate,
                        ExecSeq = execSeq,
                        Qty = o.Quantity,
                        Amount = amount,
                        NurseId = nurseId
                    }, tx, cancellationToken: ct));

                    var nextStatus = o.OrderType == "LONG_TERM" ? "EXECUTING" : "EXECUTED";
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE ip_order SET status = @NextStatus, row_version = row_version + 1 WHERE id = @Id;",
                        new { NextStatus = nextStatus, o.Id }, tx, cancellationToken: ct));

                    if (o.ItemType != "TEXT_NOTE")
                    {
                        var mrCat = await LookupMrCategoryAsync(conn, tx, o.ItemType, o.ItemId, ct);
                        await conn.ExecuteAsync(new CommandDefinition("""
                            INSERT INTO fin_charge_item
                                (scene, patient_id, admission_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, billed_by)
                            VALUES
                                ('INPATIENT', @PatientId, @AdmId, 'IP_EXECUTION', @ExecId, @ChargeDate, @ItemCode, @ItemName, @MrCat, @Qty, @UnitPrice, @Amount, @BilledBy);
                            """, new
                        {
                            adm.PatientId,
                            AdmId = req.AdmissionId,
                            ExecId = execId,
                            ChargeDate = execDate,
                            ItemCode = o.ItemCode ?? "",
                            o.ItemName,
                            MrCat = mrCat,
                            Qty = o.Quantity,
                            o.UnitPrice,
                            Amount = amount,
                            BilledBy = nurseId
                        }, tx, cancellationToken: ct));
                    }

                    // 药品医嘱：阶段一 FEFO 预占 + 生成住院 PENDING 发药单
                    if (o.ItemType is "DRUG" or "HERBAL" && o.ItemId.HasValue)
                    {
                        var dispNo = $"ZYFY{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                        var dispId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                            INSERT INTO inv_dispense
                                (dispense_no, scene, pharmacy_dept_id, patient_id, source_type, source_id, direction, status)
                            VALUES
                                (@DispNo, 'INPATIENT', @DeptId, @PatientId, 'IP_EXEC', @ExecId, 'DISPENSE', 'PENDING')
                            RETURNING id;
                            """, new { DispNo = dispNo, DeptId = pharmacyDeptId, adm.PatientId, ExecId = execId }, tx, cancellationToken: ct));

                        var remaining = o.Quantity;
                        foreach (var b in candidateBatches.Where(x => x.ItemId == o.ItemId.Value).OrderBy(x => x.ExpiryDate).ThenBy(x => x.Id))
                        {
                            var free = b.QtyAvailable - b.QtyReserved;
                            if (free <= 0) continue;
                            var alloc = Math.Min(remaining, free);
                            b.QtyReserved += alloc;
                            remaining -= alloc;

                            await conn.ExecuteAsync(new CommandDefinition(
                                "UPDATE inv_stock_batch SET qty_reserved = qty_reserved + @Alloc, row_version = row_version + 1 WHERE id = @BatchId;",
                                new { Alloc = alloc, BatchId = b.Id }, tx, cancellationToken: ct));

                            await conn.ExecuteAsync(new CommandDefinition("""
                                INSERT INTO inv_dispense_item (dispense_id, batch_id, item_type, item_id, quantity, unit_price)
                                VALUES (@DispId, @BatchId, 'DRUG', @ItemId, @Qty, @UnitPrice);
                                """, new { DispId = dispId, BatchId = b.Id, ItemId = o.ItemId.Value, Qty = alloc, o.UnitPrice }, tx, cancellationToken: ct));

                            if (remaining <= 0) break;
                        }
                        if (remaining > 0)
                        {
                            throw new BusinessException(ErrorCodes.StockInsufficient, "住院药品库存不足", $"药品 {o.ItemName} 可用库存不足（尚缺 {remaining}）。", 422);
                        }
                    }

                    results.Add(new { orderId = o.Id, orderNo = o.OrderNo, executionId = execId, status = nextStatus, amount });
                }

                return new
                {
                    executedCount = results.Count,
                    totalBilledAmount = totalBilled,
                    executedBy = nurseName,
                    executedAt = DateTimeOffset.Now,
                    results
                };
            }, ct);

            return Results.Ok(res);
        });

        // 5. 医生停嘱/撤回（支持 EXECUTING 与 VERIFIED 未执行医嘱，自动扩组）
        group.MapPost("/orders/{orderId:long}/stop", async (
            long orderId,
            SingleOrderActionRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var target = await conn.QuerySingleOrDefaultAsync<(long Id, long AdmissionId, int? GroupNo, string Status, int RowVersion)>(new CommandDefinition(
                    "SELECT id, admission_id, group_no, status, row_version FROM ip_order WHERE id = @Id;",
                    new { Id = orderId }, tx, cancellationToken: ct));
                if (target.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "医嘱不存在", $"未找到医嘱 ID={orderId}。", 404);
                }

                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, target.AdmissionId, ct);

                var groupOrders = target.GroupNo.HasValue
                    ? (await conn.QueryAsync<(long Id, string Status, int RowVersion)>(new CommandDefinition(
                        "SELECT id, status, row_version FROM ip_order WHERE admission_id = @AdmId AND group_no = @G ORDER BY id ASC FOR UPDATE;",
                        new { AdmId = target.AdmissionId, G = target.GroupNo.Value }, tx, cancellationToken: ct))).ToList()
                    : (await conn.QueryAsync<(long Id, string Status, int RowVersion)>(new CommandDefinition(
                        "SELECT id, status, row_version FROM ip_order WHERE id = @Id FOR UPDATE;",
                        new { Id = orderId }, tx, cancellationToken: ct))).ToList();

                if (groupOrders.Any(o => o.Status is not ("EXECUTING" or "VERIFIED")))
                {
                    throw new BusinessException(ErrorCodes.OrderGroupIncomplete, "医嘱状态不可停嘱", "同组医嘱须全部处于 VERIFIED 或 EXECUTING 状态方可下达停嘱。", 422);
                }

                var ids = groupOrders.Select(o => o.Id).ToArray();
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_order
                    SET status = 'STOP_REQUESTED', stopped_by = @StaffId, stopped_at = NOW(), row_version = row_version + 1
                    WHERE id = ANY(@Ids);
                    """, new { StaffId = staffId, Ids = ids }, tx, cancellationToken: ct));

                return new { stoppedCount = ids.Length, orderIds = ids, status = "STOP_REQUESTED" };
            }, ct);
            return Results.Ok(res);
        });

        // 6. 护士批量确认停嘱（STOP_REQUESTED -> STOPPED，强制成组完整性校验）
        group.MapPost("/orders/confirm-stop-batch", async (
            BatchConfirmStopRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var nurseId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, req.AdmissionId, ct);

                var ids = req.Items.Select(i => i.OrderId).Distinct().OrderBy(x => x).ToArray();
                var orders = (await conn.QueryAsync<OrderLockRow>(new CommandDefinition("""
                    SELECT id AS Id, order_no AS OrderNo, group_no AS GroupNo, status AS Status, row_version AS RowVersion
                    FROM ip_order WHERE admission_id = @AdmId AND id = ANY(@Ids) ORDER BY id ASC FOR UPDATE;
                    """, new { AdmId = req.AdmissionId, Ids = ids }, tx, cancellationToken: ct))).ToList();

                await EnsureGroupCompletenessAsync(conn, tx, req.AdmissionId, orders, new[] { "STOP_REQUESTED" }, ct);

                if (orders.Any(o => o.Status != "STOP_REQUESTED"))
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可确认停嘱", "所选医嘱必须全部处于 STOP_REQUESTED 状态。", 422);
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_order
                    SET status = 'STOPPED', stop_verified_by = @NurseId, stop_verified_at = NOW(), row_version = row_version + 1
                    WHERE id = ANY(@Ids);
                    """, new { NurseId = nurseId, Ids = ids }, tx, cancellationToken: ct));

                return new { confirmedCount = ids.Length, status = "STOPPED" };
            }, ct);
            return Results.Ok(res);
        });

        // 7. 医生作废未审核医嘱（DRAFT / SUBMITTED -> VOIDED，自动扩组）
        group.MapPost("/orders/{orderId:long}/void", async (
            long orderId,
            SingleOrderActionRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var target = await conn.QuerySingleOrDefaultAsync<(long Id, long AdmissionId, int? GroupNo)>(new CommandDefinition(
                    "SELECT id, admission_id, group_no FROM ip_order WHERE id = @Id;", new { Id = orderId }, tx, cancellationToken: ct));
                if (target.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "医嘱不存在", $"未找到医嘱 ID={orderId}。", 404);
                }
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, target.AdmissionId, ct);

                var groupOrders = target.GroupNo.HasValue
                    ? (await conn.QueryAsync<(long Id, string Status)>(new CommandDefinition(
                        "SELECT id, status FROM ip_order WHERE admission_id = @AdmId AND group_no = @G ORDER BY id ASC FOR UPDATE;",
                        new { AdmId = target.AdmissionId, G = target.GroupNo.Value }, tx, cancellationToken: ct))).ToList()
                    : (await conn.QueryAsync<(long Id, string Status)>(new CommandDefinition(
                        "SELECT id, status FROM ip_order WHERE id = @Id FOR UPDATE;", new { Id = orderId }, tx, cancellationToken: ct))).ToList();

                if (groupOrders.Any(o => o.Status is not ("DRAFT" or "SUBMITTED")))
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可作废", "仅未审核医嘱（DRAFT/SUBMITTED）可直接作废。", 422);
                }

                var ids = groupOrders.Select(o => o.Id).ToArray();
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_order
                    SET status = 'VOIDED', voided_by = @StaffId, voided_at = NOW(), void_reason = @Reason, row_version = row_version + 1
                    WHERE id = ANY(@Ids);
                    """, new { StaffId = staffId, Reason = req.Reason ?? "医生作废", Ids = ids }, tx, cancellationToken: ct));

                return new { voidedCount = ids.Length, status = "VOIDED" };
            }, ct);
            return Results.Ok(res);
        });

        // 8. 撤销执行并自动生成负向红冲费用（成组按 group_no + exec_date + exec_seq 整组撤销，释放 PENDING 发药单预占）
        group.MapPost("/executions/{executionId:long}/reverse", async (
            long executionId,
            SingleOrderActionRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var target = await conn.QuerySingleOrDefaultAsync<(long Id, long AdmissionId, int? GroupNo, DateTime ExecDate, int ExecSeq)>(new CommandDefinition(
                    "SELECT id, admission_id, group_no, exec_date, exec_seq FROM ip_order_execution WHERE id = @Id;",
                    new { Id = executionId }, tx, cancellationToken: ct));
                if (target.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "执行记录不存在", $"未找到执行 ID={executionId}。", 404);
                }

                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, target.AdmissionId, ct);

                var execIds = target.GroupNo.HasValue
                    ? (await conn.QueryAsync<long>(new CommandDefinition("""
                        SELECT id FROM ip_order_execution
                        WHERE admission_id = @AdmId AND group_no = @G AND exec_date = @D AND exec_seq = @Seq AND exec_status = 'EXECUTED'
                        ORDER BY id ASC FOR UPDATE;
                        """, new { AdmId = target.AdmissionId, G = target.GroupNo.Value, D = target.ExecDate, Seq = target.ExecSeq }, tx, cancellationToken: ct))).ToArray()
                    : (await conn.QueryAsync<long>(new CommandDefinition(
                        "SELECT id FROM ip_order_execution WHERE id = @Id AND exec_status = 'EXECUTED' FOR UPDATE;",
                        new { Id = executionId }, tx, cancellationToken: ct))).ToArray();

                if (execIds.Length == 0)
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可撤销", "执行记录已撤销或不存在。", 422);
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_order_execution
                    SET exec_status = 'REVERSED', reversed_by = @StaffId, reversed_at = NOW(), reverse_reason = @Reason, row_version = row_version + 1
                    WHERE id = ANY(@Ids);
                    """, new { StaffId = staffId, Reason = req.Reason ?? "护士撤销执行", Ids = execIds }, tx, cancellationToken: ct));

                // 红冲关联的未结算正费用行
                var origCharges = (await conn.QueryAsync<OrigIpChargeRow>(new CommandDefinition("""
                    SELECT id AS Id, patient_id AS PatientId, source_id AS SourceId,
                           item_code AS ItemCode, item_name AS ItemName, mr_fee_category AS MrFeeCategory,
                           quantity AS Quantity, refunded_qty AS RefundedQty, unit_price AS UnitPrice
                    FROM fin_charge_item
                    WHERE source_type = 'IP_EXECUTION' AND source_id = ANY(@ExecIds) AND quantity > 0 AND refunded_qty < quantity
                    ORDER BY id ASC FOR UPDATE;
                    """, new { ExecIds = execIds }, tx, cancellationToken: ct))).ToList();

                decimal reversedAmt = 0m;
                foreach (var c in origCharges)
                {
                    var qty = c.Quantity - c.RefundedQty;
                    var amt = Math.Round(qty * c.UnitPrice, 2, MidpointRounding.AwayFromZero);
                    reversedAmt += amt;

                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_charge_item SET refunded_qty = refunded_qty + @Qty WHERE id = @Id;",
                        new { Qty = qty, c.Id }, tx, cancellationToken: ct));

                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_charge_item
                            (scene, patient_id, admission_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, orig_charge_id, billed_by)
                        VALUES
                            ('INPATIENT', @PatientId, @AdmId, 'IP_EXECUTION', @SourceId, CURRENT_DATE, @ItemCode, @ItemName, @MrCat, @NegQty, @UnitPrice, @NegAmt, @OrigId, @BilledBy);
                        """, new
                    {
                        c.PatientId,
                        AdmId = target.AdmissionId,
                        c.SourceId,
                        c.ItemCode,
                        c.ItemName,
                        MrCat = c.MrFeeCategory,
                        NegQty = -qty,
                        c.UnitPrice,
                        NegAmt = -amt,
                        OrigId = c.Id,
                        BilledBy = staffId
                    }, tx, cancellationToken: ct));
                }

                // 若关联发药单仍为 PENDING，同步取消并释放 qty_reserved
                var pendingDisps = (await conn.QueryAsync<long>(new CommandDefinition("""
                    SELECT id FROM inv_dispense
                    WHERE source_type = 'IP_EXEC' AND source_id = ANY(@ExecIds) AND status = 'PENDING'
                    ORDER BY id ASC FOR UPDATE;
                    """, new { ExecIds = execIds }, tx, cancellationToken: ct))).ToArray();

                if (pendingDisps.Length > 0)
                {
                    var items = (await conn.QueryAsync<(long BatchId, decimal Qty)>(new CommandDefinition(
                        "SELECT batch_id, quantity FROM inv_dispense_item WHERE dispense_id = ANY(@Ids) ORDER BY batch_id ASC;",
                        new { Ids = pendingDisps }, tx, cancellationToken: ct))).ToList();
                    var batchIds = items.Select(i => i.BatchId).Distinct().OrderBy(x => x).ToArray();
                    if (batchIds.Length > 0)
                    {
                        await conn.ExecuteAsync(new CommandDefinition(
                            "SELECT id FROM inv_stock_batch WHERE id = ANY(@Ids) ORDER BY id ASC FOR UPDATE;",
                            new { Ids = batchIds }, tx, cancellationToken: ct));
                        foreach (var it in items)
                        {
                            await conn.ExecuteAsync(new CommandDefinition(
                                "UPDATE inv_stock_batch SET qty_reserved = qty_reserved - @Qty, row_version = row_version + 1 WHERE id = @BatchId;",
                                new { it.Qty, it.BatchId }, tx, cancellationToken: ct));
                        }
                    }
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE inv_dispense SET status = 'CANCELLED', row_version = row_version + 1 WHERE id = ANY(@Ids);",
                        new { Ids = pendingDisps }, tx, cancellationToken: ct));
                }

                return new { reversedCount = execIds.Length, reversedAmount = reversedAmt };
            }, ct);
            return Results.Ok(res);
        });

        return api;
    }

    private static async Task EnsureGroupCompletenessAsync(
        Npgsql.NpgsqlConnection conn,
        Npgsql.NpgsqlTransaction tx,
        long admissionId,
        List<OrderLockRow> selectedOrders,
        string[] validPreStatuses,
        CancellationToken ct)
    {
        var groupNos = selectedOrders.Where(o => o.GroupNo.HasValue).Select(o => o.GroupNo!.Value).Distinct().ToArray();
        if (groupNos.Length == 0) return;

        var selectedIds = selectedOrders.Select(o => o.Id).ToHashSet();
        var requiredIds = (await conn.QueryAsync<long>(new CommandDefinition("""
            SELECT id FROM ip_order
            WHERE admission_id = @AdmId AND group_no = ANY(@GroupNos) AND status = ANY(@Statuses);
            """, new { AdmId = admissionId, GroupNos = groupNos, Statuses = validPreStatuses }, tx, cancellationToken: ct))).ToList();

        if (requiredIds.Any(id => !selectedIds.Contains(id)))
        {
            throw new BusinessException(
                ErrorCodes.OrderGroupIncomplete,
                "成组医嘱禁止半组操作",
                "检测到成组医嘱未全部勾选，请整组提交全部同组有效医嘱。",
                422);
        }
    }

    private static async Task<string> LookupMrCategoryAsync(
        Npgsql.NpgsqlConnection conn,
        Npgsql.NpgsqlTransaction tx,
        string itemType,
        long? itemId,
        CancellationToken ct)
    {
        if (!itemId.HasValue) return "OTHER";
        if (itemType is "DRUG" or "HERBAL")
        {
            return await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT mr_fee_category FROM dict_drug WHERE id = @Id;", new { Id = itemId.Value }, tx, cancellationToken: ct)) ?? "WESTERN_MED";
        }
        return await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT mr_fee_category FROM dict_charge_item WHERE id = @Id;", new { Id = itemId.Value }, tx, cancellationToken: ct)) ?? "GENERAL_SERVICE";
    }

    private static (string[] Allowed, Dictionary<string, string> Disabled) ComputeOrderActions(string status, string orderType, string admStatus)
    {
        var allowed = new List<string>();
        var disabled = new Dictionary<string, string>();

        if (status is "DRAFT" or "SUBMITTED")
        {
            allowed.Add("VOID");
            if (status == "SUBMITTED") allowed.Add("VERIFY");
            disabled["EXECUTE"] = "医嘱尚未通过护士站审核，审核后可执行";
        }
        else if (status == "VERIFIED")
        {
            allowed.Add("STOP");
            if (admStatus == "IN_WARD")
            {
                allowed.Add("EXECUTE");
            }
            else
            {
                disabled["EXECUTE"] = "患者未完成护士站入区分床，暂不可执行住院医嘱";
            }
        }
        else if (status == "EXECUTING")
        {
            allowed.Add("STOP");
            if (orderType == "LONG_TERM" && admStatus == "IN_WARD")
            {
                allowed.Add("EXECUTE");
            }
        }
        else if (status == "STOP_REQUESTED")
        {
            allowed.Add("CONFIRM_STOP");
            disabled["EXECUTE"] = "医生已下达停嘱，等待护士确认停嘱";
        }

        return (allowed.ToArray(), disabled);
    }

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class IpOrderRow
    {
        public long Id { get; init; }
        public string OrderNo { get; init; } = "";
        public long AdmissionId { get; init; }
        public int? GroupNo { get; init; }
        public string OrderType { get; init; } = "";
        public string ItemType { get; init; } = "";
        public long? ItemId { get; init; }
        public string? ItemCode { get; init; }
        public string ItemName { get; init; } = "";
        public string? Dosage { get; init; }
        public string? Frequency { get; init; }
        public string? Route { get; init; }
        public decimal Quantity { get; init; }
        public string? Unit { get; init; }
        public decimal UnitPrice { get; init; }
        public string? Remark { get; init; }
        public string Status { get; init; } = "";
        public DateTimeOffset OrderedAt { get; init; }
        public string? OrderedByName { get; init; }
        public DateTimeOffset? VerifiedAt { get; init; }
        public string? VerifiedByName { get; init; }
        public DateTimeOffset? StoppedAt { get; init; }
        public DateTimeOffset? StopVerifiedAt { get; init; }
        public int RowVersion { get; init; }
    }

    private sealed class OrderLockRow
    {
        public long Id { get; init; }
        public string OrderNo { get; init; } = "";
        public int? GroupNo { get; init; }
        public string OrderType { get; init; } = "";
        public string ItemType { get; init; } = "";
        public long? ItemId { get; init; }
        public string? ItemCode { get; init; }
        public string ItemName { get; init; } = "";
        public decimal Quantity { get; init; }
        public decimal UnitPrice { get; init; }
        public string Status { get; init; } = "";
        public int RowVersion { get; init; }
    }

    private sealed class BatchStockRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public DateTime ExpiryDate { get; init; }
        public decimal QtyAvailable { get; init; }
        public decimal QtyReserved { get; set; }
    }

    private sealed class OrigIpChargeRow
    {
        public long Id { get; init; }
        public long PatientId { get; init; }
        public long SourceId { get; init; }
        public string ItemCode { get; init; } = "";
        public string ItemName { get; init; } = "";
        public string MrFeeCategory { get; init; } = "";
        public decimal Quantity { get; init; }
        public decimal RefundedQty { get; init; }
        public decimal UnitPrice { get; init; }
    }
}

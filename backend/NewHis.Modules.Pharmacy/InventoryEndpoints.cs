using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Security;

namespace NewHis.Modules.Pharmacy;

public sealed record PurchaseInRequest(
    long? WarehouseDeptId,
    long DrugId,
    string BatchNo,
    DateTime ExpiryDate,
    decimal CostPrice,
    decimal Quantity);

public sealed record StockAdjustRequest(
    long BatchId,
    decimal ActualQtyAvailable,
    string? Reason,
    int RowVersion);

public static class InventoryEndpoints
{
    public static RouteGroupBuilder MapInventoryEndpoints(this RouteGroupBuilder group)
    {
        var inv = group.MapGroup("/inventory").WithTags("Pharmacy & Inventory");

        // 1. 库存与效期预警 KPI 总览
        inv.MapGet("/summary", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var summary = await conn.QuerySingleAsync<InventorySummaryDto>(new CommandDefinition("""
                SELECT
                    COUNT(*)::int AS TotalBatches,
                    COALESCE(SUM(qty_available), 0) AS TotalQty,
                    COALESCE(SUM(qty_available * cost_price), 0) AS TotalCostValue,
                    COUNT(*) FILTER (WHERE (qty_available - qty_reserved) <= 10)::int AS LowStockCount,
                    COUNT(*) FILTER (WHERE expiry_date >= CURRENT_DATE AND expiry_date <= CURRENT_DATE + INTERVAL '30 days' AND qty_available > 0)::int AS NearExpiryCount,
                    COUNT(*) FILTER (WHERE expiry_date < CURRENT_DATE AND qty_available > 0)::int AS ExpiredCount
                FROM inv_stock_batch;
                """, cancellationToken: ct));
            return Results.Ok(summary);
        });

        // 2. 批次库存列表（支持拼音/名称/批号搜索与预警筛选）
        inv.MapGet("/batches", async (
            string? q,
            string? filter,
            long? warehouseDeptId,
            int? page,
            int? pageSize,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var p = Math.Max(1, page ?? 1);
            var ps = Math.Clamp(pageSize ?? 20, 1, 100);
            var offset = (p - 1) * ps;
            var kw = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
            var f = string.IsNullOrWhiteSpace(filter) ? "ALL" : filter.Trim().ToUpperInvariant();

            var filterClause = f switch
            {
                "LOW_STOCK" => "AND (b.qty_available - b.qty_reserved) <= 10",
                "NEAR_EXPIRY" => "AND b.expiry_date >= CURRENT_DATE AND b.expiry_date <= CURRENT_DATE + INTERVAL '30 days' AND b.qty_available > 0",
                "EXPIRED" => "AND b.expiry_date < CURRENT_DATE AND b.qty_available > 0",
                _ => ""
            };

            var whereSql = $"""
                WHERE (@DeptId IS NULL OR b.warehouse_dept_id = @DeptId)
                  AND (@Kw IS NULL OR d.name ILIKE '%' || @Kw || '%' OR d.pinyin_code ILIKE '%' || @Kw || '%'
                       OR d.drug_code ILIKE '%' || @Kw || '%' OR b.batch_no ILIKE '%' || @Kw || '%')
                  {filterClause}
                """;

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
                SELECT COUNT(*)::int
                FROM inv_stock_batch b
                LEFT JOIN dict_drug d ON d.id = b.item_id AND b.item_type = 'DRUG'
                {whereSql};
                """, new { DeptId = warehouseDeptId, Kw = kw }, cancellationToken: ct));

            var items = await conn.QueryAsync(new CommandDefinition($"""
                SELECT b.id, b.warehouse_dept_id AS "warehouseDeptId", dp.name AS "warehouseDeptName",
                       b.item_type AS "itemType", b.item_id AS "itemId",
                       d.drug_code AS "drugCode", d.name AS "drugName", d.spec, d.base_unit AS "unit",
                       b.batch_no AS "batchNo", b.expiry_date AS "expiryDate",
                       (b.expiry_date - CURRENT_DATE) AS "daysToExpiry",
                       b.cost_price AS "costPrice", b.qty_available AS "qtyAvailable",
                       b.qty_reserved AS "qtyReserved",
                       (b.qty_available - b.qty_reserved) AS "freeQty",
                       b.row_version AS "rowVersion"
                FROM inv_stock_batch b
                INNER JOIN sys_dept dp ON dp.id = b.warehouse_dept_id
                LEFT JOIN dict_drug d ON d.id = b.item_id AND b.item_type = 'DRUG'
                {whereSql}
                ORDER BY b.expiry_date ASC, b.id ASC
                LIMIT @Limit OFFSET @Offset;
                """, new { DeptId = warehouseDeptId, Kw = kw, Limit = ps, Offset = offset }, cancellationToken: ct));

            return Results.Ok(new { total, page = p, pageSize = ps, items });
        });

        // 3. 药品采购入库（新增或累加批次 + 写 PURCHASE_IN 不可变流水）
        inv.MapPost("/purchase-in", async (
            PurchaseInRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Quantity <= 0 || req.CostPrice < 0 || string.IsNullOrWhiteSpace(req.BatchNo))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "入库参数无效", "批号不能为空，入库数量须大于 0 且进价不可为负。", 400);
            }

            var staffId = long.TryParse(principal.FindFirstValue("staff_id"), out var sid) ? sid : 1;
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var deptId = req.WarehouseDeptId
                    ?? await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT id FROM sys_dept WHERE code = '20' OR name LIKE '%西药房%' LIMIT 1;", transaction: tx, cancellationToken: ct));

                var drugExists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS(SELECT 1 FROM dict_drug WHERE id = @Id);", new { Id = req.DrugId }, tx, cancellationToken: ct));
                if (!drugExists)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "药品不存在", $"未找到药品 ID={req.DrugId}。", 404);
                }

                var row = await conn.QuerySingleAsync<(long Id, decimal QtyAfter)>(new CommandDefinition("""
                    INSERT INTO inv_stock_batch
                        (warehouse_dept_id, item_type, item_id, batch_no, expiry_date, cost_price, qty_available, qty_reserved)
                    VALUES
                        (@DeptId, 'DRUG', @DrugId, @BatchNo, @Expiry, @Cost, @Qty, 0)
                    ON CONFLICT (warehouse_dept_id, item_type, item_id, batch_no) DO UPDATE
                    SET qty_available = inv_stock_batch.qty_available + EXCLUDED.qty_available,
                        expiry_date = EXCLUDED.expiry_date,
                        cost_price = EXCLUDED.cost_price,
                        row_version = inv_stock_batch.row_version + 1
                    RETURNING id, qty_available;
                    """, new
                {
                    DeptId = deptId,
                    req.DrugId,
                    BatchNo = req.BatchNo.Trim(),
                    Expiry = req.ExpiryDate.Date,
                    Cost = req.CostPrice,
                    Qty = req.Quantity
                }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO inv_stock_ledger
                        (batch_id, warehouse_dept_id, change_type, qty_delta, qty_after, ref_type, operated_by)
                    VALUES
                        (@BatchId, @DeptId, 'PURCHASE_IN', @Delta, @QtyAfter, 'PURCHASE', @OpBy);
                    """, new { BatchId = row.Id, DeptId = deptId, Delta = req.Quantity, row.QtyAfter, OpBy = staffId }, tx, cancellationToken: ct));

                return new { batchId = row.Id, batchNo = req.BatchNo.Trim(), qtyAfter = row.QtyAfter };
            }, ct);

            return Results.Created($"/api/v1/pharmacy/inventory/batches/{res.batchId}", res);
        }).RequireAnyPermission("pharmacy:dispense", "dict:manage");

        // 4. 库存盘点调整（严禁调低于已预占 qty_reserved，写 ADJUST 不可变流水）
        inv.MapPost("/adjust", async (
            StockAdjustRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.ActualQtyAvailable < 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "盘点数量非法", "盘点后库存不可为负数。", 400);
            }

            var staffId = long.TryParse(principal.FindFirstValue("staff_id"), out var sid) ? sid : 1;
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var batch = await conn.QuerySingleOrDefaultAsync<(long Id, long DeptId, decimal QtyAvail, decimal QtyRes, int RowVersion)>(new CommandDefinition("""
                    SELECT id, warehouse_dept_id, qty_available, qty_reserved, row_version
                    FROM inv_stock_batch WHERE id = @Id FOR UPDATE;
                    """, new { Id = req.BatchId }, tx, cancellationToken: ct));

                if (batch.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "批次不存在", $"未找到库存批次 ID={req.BatchId}。", 404);
                }
                if (batch.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "该批次库存刚刚发生变动，请刷新后重新盘点。", 409);
                }
                if (req.ActualQtyAvailable < batch.QtyRes)
                {
                    throw new BusinessException(
                        ErrorCodes.StockInsufficient,
                        "盘点数量低于当前预占库存",
                        $"该批次当前存在 {batch.QtyRes} 笔已收费待发药预占库存，盘点实存不可低于 {batch.QtyRes}。",
                        422);
                }

                var delta = req.ActualQtyAvailable - batch.QtyAvail;
                if (delta == 0)
                {
                    return new { batchId = batch.Id, delta = 0m, qtyAfter = batch.QtyAvail, rowVersion = batch.RowVersion };
                }

                var nextVer = batch.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE inv_stock_batch
                    SET qty_available = @NewQty, row_version = @NextVer
                    WHERE id = @Id;
                    """, new { Id = batch.Id, NewQty = req.ActualQtyAvailable, NextVer = nextVer }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO inv_stock_ledger
                        (batch_id, warehouse_dept_id, change_type, qty_delta, qty_after, ref_type, operated_by)
                    VALUES
                        (@BatchId, @DeptId, 'ADJUST', @Delta, @QtyAfter, 'STOCKTAKE', @OpBy);
                    """, new { BatchId = batch.Id, batch.DeptId, Delta = delta, QtyAfter = req.ActualQtyAvailable, OpBy = staffId }, tx, cancellationToken: ct));

                return new { batchId = batch.Id, delta, qtyAfter = req.ActualQtyAvailable, rowVersion = nextVer };
            }, ct);

            return Results.Ok(res);
        }).RequireAnyPermission("pharmacy:dispense", "dict:manage");

        // 5. 不可变进销存流水查询
        inv.MapGet("/ledger", async (long? batchId, string? changeType, int? pageSize, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var limit = Math.Clamp(pageSize ?? 50, 1, 200);
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT l.id, l.batch_id AS "batchId", b.batch_no AS "batchNo",
                       d.drug_code AS "drugCode", d.name AS "drugName", d.base_unit AS "unit",
                       dp.name AS "warehouseDeptName", l.change_type AS "changeType",
                       l.qty_delta AS "qtyDelta", l.qty_after AS "qtyAfter",
                       l.ref_type AS "refType", l.ref_id AS "refId",
                       s.name AS "operatedByName", l.operated_at AS "operatedAt"
                FROM inv_stock_ledger l
                INNER JOIN inv_stock_batch b ON b.id = l.batch_id
                INNER JOIN sys_dept dp ON dp.id = l.warehouse_dept_id
                LEFT JOIN dict_drug d ON d.id = b.item_id AND b.item_type = 'DRUG'
                LEFT JOIN sys_staff s ON s.id = l.operated_by
                WHERE (@BatchId IS NULL OR l.batch_id = @BatchId)
                  AND (@ChangeType IS NULL OR l.change_type = @ChangeType)
                ORDER BY l.id DESC
                LIMIT @Limit;
                """, new
            {
                BatchId = batchId,
                ChangeType = string.IsNullOrWhiteSpace(changeType) ? null : changeType.Trim().ToUpperInvariant(),
                Limit = limit
            }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        return group;
    }

    private sealed class InventorySummaryDto
    {
        public int TotalBatches { get; init; }
        public decimal TotalQty { get; init; }
        public decimal TotalCostValue { get; init; }
        public int LowStockCount { get; init; }
        public int NearExpiryCount { get; init; }
        public int ExpiredCount { get; init; }
    }
}

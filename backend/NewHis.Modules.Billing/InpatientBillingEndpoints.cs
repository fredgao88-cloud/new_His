using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;

namespace NewHis.Modules.Billing;

public sealed record DischargeSettleRequest(
    string PayMethod,       // CASH / WECHAT / ALIPAY / POS（多退少补差额支付方式）
    decimal? DailyBedFee,   // 默认 40.00（当 sys_bed 未绑定床位费字典时兜底）
    int RowVersion);

public static class InpatientBillingEndpoints
{
    public static RouteGroupBuilder MapInpatientBillingEndpoints(this RouteGroupBuilder group)
    {
        // 1. 住院一日清单与总费用汇总
        group.MapGet("/inpatient/admissions/{admissionId:long}/fee-summary", async (
            long admissionId,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var adm = await conn.QuerySingleOrDefaultAsync<(long Id, string AdmNo, string Status, long PatientId, DateTimeOffset? EnteredWardAt)>(new CommandDefinition(
                "SELECT id, adm_no, status, patient_id, entered_ward_at FROM ip_admission WHERE id = @Id;",
                new { Id = admissionId }, cancellationToken: ct));
            if (adm.Id == 0)
            {
                throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);
            }

            var depositBal = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                "SELECT COALESCE((SELECT balance_after FROM fin_deposit_ledger WHERE admission_id = @Id ORDER BY id DESC LIMIT 1), 0);",
                new { Id = admissionId }, cancellationToken: ct));

            var items = (await conn.QueryAsync<IpFeeItemRow>(new CommandDefinition("""
                SELECT id AS Id, charge_date AS ChargeDate, source_type AS SourceType,
                       item_code AS ItemCode, item_name AS ItemName, mr_fee_category AS MrFeeCategory,
                       quantity AS Quantity, unit_price AS UnitPrice, amount AS Amount,
                       settlement_id AS SettlementId, billed_at AS BilledAt
                FROM fin_charge_item
                WHERE admission_id = @Id
                ORDER BY charge_date DESC, id DESC;
                """, new { Id = admissionId }, cancellationToken: ct))).ToList();

            var totalFee = items.Sum(i => i.Amount);
            var byCategory = items
                .GroupBy(i => i.MrFeeCategory)
                .Select(g => new { mrFeeCategory = g.Key, amount = g.Sum(x => x.Amount) })
                .OrderByDescending(x => x.amount)
                .ToList();

            return Results.Ok(new
            {
                admissionId,
                admNo = adm.AdmNo,
                status = adm.Status,
                depositBalance = depositBal,
                totalFee,
                netPayable = totalFee - depositBal, // >0 需补交，<0 应退还
                byCategory,
                items
            });
        });

        // 2. 住院出院结算（DISCHARGE_ORDERED -> DISCHARGED）：
        //    自动补算缺失 BED_AUTO 床位费 + 预交金冲抵（多退少补）+ 同事务释放 sys_bed
        group.MapPost("/inpatient/admissions/{admissionId:long}/discharge-settle", async (
            long admissionId,
            DischargeSettleRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = long.TryParse(principal.FindFirstValue("staff_id"), out var sid) ? sid : 1;

            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                // 铁律 1：患者级根锁
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<AdmSettleRow>(new CommandDefinition("""
                    SELECT id AS Id, adm_no AS AdmNo, patient_id AS PatientId, bed_id AS BedId,
                           fee_type AS FeeType, status AS Status, entered_ward_at AS EnteredWardAt, row_version AS RowVersion
                    FROM ip_admission WHERE id = @Id;
                    """, new { Id = admissionId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);

                if (adm.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "住院状态已变更，请刷新。", 409);
                }
                if (adm.Status != "DISCHARGE_ORDERED")
                {
                    throw new BusinessException(
                        ErrorCodes.OrderInvalidTransition,
                        "不可办理出院结算",
                        $"患者当前状态为 {adm.Status}，需先由医生开立出院通知（DISCHARGE_ORDERED）。",
                        422);
                }

                // 锁定床位（遵守全局锁序：患者锁后锁 sys_bed）
                if (adm.BedId.HasValue)
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "SELECT id FROM sys_bed WHERE id = @BedId FOR UPDATE;",
                        new { BedId = adm.BedId.Value }, tx, cancellationToken: ct));
                }

                // 1) 自动补算从 entered_ward_at 到 TODAY 缺失的 BED_AUTO 床位费（受 uq_bed_auto_day 防重保护）
                var bedAutoInserted = 0;
                if (adm.EnteredWardAt.HasValue)
                {
                    var startDay = adm.EnteredWardAt.Value.ToLocalTime().Date;
                    var endDay = DateTime.Today;
                    var bedFee = req.DailyBedFee ?? 40.00m;

                    for (var d = startDay; d <= endDay; d = d.AddDays(1))
                    {
                        var inserted = await conn.ExecuteAsync(new CommandDefinition("""
                            INSERT INTO fin_charge_item
                                (scene, patient_id, admission_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, billed_by)
                            VALUES
                                ('INPATIENT', @PatientId, @AdmId, 'BED_AUTO', @BedId, @ChargeDate, 'BED_AUTO_DAILY', '普通住院床位费（自动补算）', 'BED', 1, @Price, @Price, @BilledBy)
                            ON CONFLICT DO NOTHING;
                            """, new
                        {
                            adm.PatientId,
                            AdmId = admissionId,
                            BedId = adm.BedId ?? 0L,
                            ChargeDate = d,
                            Price = bedFee,
                            BilledBy = staffId
                        }, tx, cancellationToken: ct));
                        bedAutoInserted += inserted;
                    }
                }

                // 2) 汇总所有未结算住院费用
                var unsettledIds = (await conn.QueryAsync<long>(new CommandDefinition("""
                    SELECT id FROM fin_charge_item
                    WHERE admission_id = @AdmId AND settlement_id IS NULL
                    ORDER BY id ASC FOR UPDATE;
                    """, new { AdmId = admissionId }, tx, cancellationToken: ct))).ToArray();

                var totalAmount = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT COALESCE(SUM(amount), 0) FROM fin_charge_item WHERE admission_id = @AdmId AND settlement_id IS NULL;",
                    new { AdmId = admissionId }, tx, cancellationToken: ct));

                // 3) 预交金冲抵（多退少补）
                var depositBal = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT COALESCE((SELECT balance_after FROM fin_deposit_ledger WHERE admission_id = @Id ORDER BY id DESC LIMIT 1), 0);",
                    new { Id = admissionId }, tx, cancellationToken: ct));

                var depositOffset = Math.Min(depositBal, Math.Max(0m, totalAmount));
                var remainingDepositToRefund = depositBal - depositOffset; // 预交金多余部分退还患者
                var extraPayNeeded = Math.Max(0m, totalAmount - depositOffset); // 患者需补交差额

                var settleNo = $"CYJS{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                var settlementId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO fin_settlement
                        (settle_no, settle_type, scene, patient_id, admission_id, fee_type, total_amount, yb_fund_pay, yb_acct_pay, self_pay, status, settled_by)
                    VALUES
                        (@SettleNo, 'CHARGE', 'INPATIENT', @PatientId, @AdmId, @FeeType, @Total, 0, 0, @Total, 'SETTLED', @SettledBy)
                    RETURNING id;
                    """, new
                {
                    SettleNo = settleNo,
                    adm.PatientId,
                    AdmId = admissionId,
                    adm.FeeType,
                    Total = totalAmount,
                    SettledBy = staffId
                }, tx, cancellationToken: ct));

                var payMethod = string.IsNullOrWhiteSpace(req.PayMethod) ? "CASH" : req.PayMethod.Trim().ToUpperInvariant();

                if (depositBal > 0)
                {
                    var receiptNo = $"YJJS{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_deposit_ledger
                            (admission_id, patient_id, trans_type, pay_method, amount, balance_after, receipt_no, operated_by)
                        VALUES
                            (@AdmId, @PatientId, 'SETTLE_OFFSET', 'DEPOSIT_OFFSET', @NegBal, 0, @ReceiptNo, @OpBy);
                        """, new { AdmId = admissionId, adm.PatientId, NegBal = -depositBal, ReceiptNo = receiptNo, OpBy = staffId }, tx, cancellationToken: ct));
                }

                if (depositOffset > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_payment (settlement_id, pay_method, amount)
                        VALUES (@SettleId, 'DEPOSIT_OFFSET', @Amt);
                        """, new { SettleId = settlementId, Amt = depositOffset }, tx, cancellationToken: ct));
                }
                if (extraPayNeeded > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO fin_payment (settlement_id, pay_method, amount)
                        VALUES (@SettleId, @PayMethod, @Amt);
                        """, new { SettleId = settlementId, PayMethod = payMethod, Amt = extraPayNeeded }, tx, cancellationToken: ct));
                }

                var invoiceNo = $"ZYFP{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO fin_invoice (invoice_no, settlement_id, invoice_amount, status, printed_count, issued_by)
                    VALUES (@InvoiceNo, @SettleId, @Amt, 'ISSUED', 1, @IssuedBy);
                    """, new { InvoiceNo = invoiceNo, SettleId = settlementId, Amt = totalAmount, IssuedBy = staffId }, tx, cancellationToken: ct));

                if (unsettledIds.Length > 0)
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE fin_charge_item SET settlement_id = @SettleId WHERE id = ANY(@Ids);",
                        new { SettleId = settlementId, Ids = unsettledIds }, tx, cancellationToken: ct));
                }

                // 4) 同事务更新住院状态为 DISCHARGED 并原子释放病床
                var nextVer = adm.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_admission
                    SET status = 'DISCHARGED', discharged_at = NOW(), row_version = @NextVer
                    WHERE id = @AdmId;
                    """, new { AdmId = admissionId, NextVer = nextVer }, tx, cancellationToken: ct));

                if (adm.BedId.HasValue)
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE sys_bed
                        SET bed_status = 'VACANT', current_adm_id = NULL, row_version = row_version + 1
                        WHERE id = @BedId;
                        """, new { BedId = adm.BedId.Value }, tx, cancellationToken: ct));
                }

                return new
                {
                    admissionId,
                    admNo = adm.AdmNo,
                    settlementId,
                    settleNo,
                    invoiceNo,
                    bedAutoDaysAdded = bedAutoInserted,
                    totalAmount,
                    depositUsed = depositOffset,
                    depositRefunded = remainingDepositToRefund,
                    extraPaid = extraPayNeeded,
                    status = "DISCHARGED",
                    bedReleased = adm.BedId.HasValue,
                    rowVersion = nextVer
                };
            }, ct);

            return Results.Ok(res);
        });

        return group;
    }

    private sealed class IpFeeItemRow
    {
        public long Id { get; init; }
        public DateTime ChargeDate { get; init; }
        public string SourceType { get; init; } = "";
        public string ItemCode { get; init; } = "";
        public string ItemName { get; init; } = "";
        public string MrFeeCategory { get; init; } = "";
        public decimal Quantity { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal Amount { get; init; }
        public long? SettlementId { get; init; }
        public DateTimeOffset BilledAt { get; init; }
    }

    private sealed class AdmSettleRow
    {
        public long Id { get; init; }
        public string AdmNo { get; init; } = "";
        public long PatientId { get; init; }
        public long? BedId { get; init; }
        public string FeeType { get; init; } = "";
        public string Status { get; init; } = "";
        public DateTimeOffset? EnteredWardAt { get; init; }
        public int RowVersion { get; init; }
    }
}

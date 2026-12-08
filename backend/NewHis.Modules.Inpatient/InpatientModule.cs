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
using Npgsql;

namespace NewHis.Modules.Inpatient;

public sealed record CreateAdmissionRequest(
    long PatientId,
    long? NoticeId,
    long DeptId,
    long WardId,
    string? FeeType,
    string AdmitDiagName,
    decimal? InitialDeposit,
    string? DepositPayMethod);

public sealed record DepositRequest(
    string TransType,       // DEPOSIT / REFUND
    string PayMethod,       // CASH / WECHAT / ALIPAY / POS
    decimal Amount);

public sealed record EnterWardRequest(
    long WardId,
    long BedId,
    long? AttendingDoctorId,
    int RowVersion);

public sealed record TransferBedRequest(
    long ToDeptId,
    long ToWardId,
    long ToBedId,
    int RowVersion);

public sealed record RowVersionOnlyRequest(int RowVersion);

public static class InpatientModule
{
    public static IServiceCollection AddInpatientModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapInpatientEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/inpatient").WithTags("Inpatient Admission & Ward").RequireAuthorization();

        // 1. 待办入院住院证列表
        group.MapGet("/admission-notices", async (string? status, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            var st = string.IsNullOrWhiteSpace(status) ? "ISSUED" : status.Trim().ToUpperInvariant();
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT n.id, n.notice_no AS "noticeNo", n.patient_id AS "patientId",
                       p.name AS "patientName", p.mrn, p.gender,
                       n.target_dept_id AS "targetDeptId", d.name AS "targetDeptName",
                       n.target_ward_id AS "targetWardId", w.name AS "targetWardName",
                       n.fee_type AS "feeType", n.admit_diag_name AS "admitDiagName",
                       n.prepay_suggest AS "prepaySuggest", n.status, n.issued_at AS "issuedAt"
                FROM ip_admission_notice n
                INNER JOIN pat_patient p ON p.id = n.patient_id
                INNER JOIN sys_dept d ON d.id = n.target_dept_id
                INNER JOIN sys_ward w ON w.id = n.target_ward_id
                WHERE n.status = @Status
                ORDER BY n.id DESC
                LIMIT 100;
                """, new { Status = st }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 2. 住院患者列表（含预交金余额、费用总额与 allowedActions）
        group.MapGet("/admissions", async (long? wardId, string? status, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = (await conn.QueryAsync<AdmissionListRow>(new CommandDefinition("""
                SELECT a.id AS Id, a.adm_no AS AdmNo, a.patient_id AS PatientId,
                       p.name AS PatientName, p.mrn AS Mrn, p.gender AS Gender,
                       a.dept_id AS DeptId, d.name AS DeptName,
                       a.ward_id AS WardId, w.name AS WardName,
                       a.bed_id AS BedId, b.bed_no AS BedNo,
                       a.attending_doctor_id AS AttendingDoctorId, s.name AS AttendingDoctorName,
                       a.fee_type AS FeeType, a.admit_diag_name AS AdmitDiagName,
                       a.status AS Status, a.admitted_at AS AdmittedAt,
                       a.entered_ward_at AS EnteredWardAt, a.discharged_at AS DischargedAt,
                       a.row_version AS RowVersion,
                       COALESCE((SELECT balance_after FROM fin_deposit_ledger dl WHERE dl.admission_id = a.id ORDER BY dl.id DESC LIMIT 1), 0) AS DepositBalance,
                       COALESCE((SELECT SUM(amount) FROM fin_charge_item ci WHERE ci.admission_id = a.id), 0) AS TotalFee
                FROM ip_admission a
                INNER JOIN pat_patient p ON p.id = a.patient_id
                INNER JOIN sys_dept d ON d.id = a.dept_id
                INNER JOIN sys_ward w ON w.id = a.ward_id
                LEFT JOIN sys_bed b ON b.id = a.bed_id
                LEFT JOIN sys_staff s ON s.id = a.attending_doctor_id
                WHERE (@WardId IS NULL OR a.ward_id = @WardId)
                  AND (@Status IS NULL OR a.status = @Status)
                ORDER BY a.id DESC
                LIMIT 100;
                """, new { WardId = wardId, Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant() }, cancellationToken: ct))).ToList();

            return Results.Ok(rows.Select(r =>
            {
                var (allowed, disabled) = ComputeAdmissionActions(r.Status);
                return new
                {
                    r.Id, r.AdmNo, r.PatientId, r.PatientName, r.Mrn, r.Gender,
                    r.DeptId, r.DeptName, r.WardId, r.WardName, r.BedId, r.BedNo,
                    r.AttendingDoctorId, r.AttendingDoctorName, r.FeeType, r.AdmitDiagName,
                    r.Status, r.AdmittedAt, r.EnteredWardAt, r.DischargedAt, r.RowVersion,
                    r.DepositBalance, r.TotalFee,
                    allowedActions = allowed,
                    disabledReasons = disabled
                };
            }));
        });

        // 3. 办理入院登记（与护士入区分床解耦，不强制选床！）
        group.MapPost("/admissions", async (
            CreateAdmissionRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IdempotencyStore idemStore,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.AdmitDiagName))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "入院诊断不能为空。", 400);
            }

            var actorUserId = GetActorUserId(principal);
            var staffId = GetStaffId(principal);
            var idemKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            Guid? leaseToken = null;
            if (!string.IsNullOrWhiteSpace(idemKey))
            {
                var hash = IdempotencyStore.ComputeRequestHash(JsonSerializer.Serialize(req));
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, "POST /api/v1/inpatient/admissions", hash, 60, ct);
                if (acq.IsReplay && acq.CachedBodyJson is not null)
                {
                    return Results.Content(acq.CachedBodyJson, "application/json", statusCode: acq.CachedStatus ?? 201);
                }
                leaseToken = acq.LeaseToken;
            }

            try
            {
                var created = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
                {
                    var admNo = $"ZY{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                    var feeType = string.IsNullOrWhiteSpace(req.FeeType) ? "SELF_PAY" : req.FeeType.Trim().ToUpperInvariant();

                    long admId;
                    try
                    {
                        admId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                            INSERT INTO ip_admission
                                (adm_no, patient_id, notice_id, dept_id, ward_id, fee_type, admit_diag_name, status, created_by)
                            VALUES
                                (@AdmNo, @PatientId, @NoticeId, @DeptId, @WardId, @FeeType, @DiagName, 'REGISTERED', @CreatedBy)
                            RETURNING id;
                            """, new
                        {
                            AdmNo = admNo,
                            req.PatientId,
                            req.NoticeId,
                            req.DeptId,
                            req.WardId,
                            FeeType = feeType,
                            DiagName = req.AdmitDiagName.Trim(),
                            CreatedBy = staffId
                        }, tx, cancellationToken: ct));
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.ConstraintName == "uq_ip_adm_notice")
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "住院证已办理入院", "该入院通知单已关联有效住院记录，不可重复办理。", 409);
                    }

                    if (req.NoticeId.HasValue)
                    {
                        await conn.ExecuteAsync(new CommandDefinition("""
                            UPDATE ip_admission_notice
                            SET status = 'ADMITTED', admitted_adm_id = @AdmId, row_version = row_version + 1
                            WHERE id = @NoticeId;
                            """, new { AdmId = admId, NoticeId = req.NoticeId.Value }, tx, cancellationToken: ct));
                    }

                    decimal depositBal = 0m;
                    if (req.InitialDeposit.HasValue && req.InitialDeposit.Value > 0)
                    {
                        depositBal = req.InitialDeposit.Value;
                        var receiptNo = $"YJ{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                        await conn.ExecuteAsync(new CommandDefinition("""
                            INSERT INTO fin_deposit_ledger
                                (admission_id, patient_id, trans_type, pay_method, amount, balance_after, receipt_no, operated_by)
                            VALUES
                                (@AdmId, @PatientId, 'DEPOSIT', @PayMethod, @Amount, @Balance, @ReceiptNo, @OpBy);
                            """, new
                        {
                            AdmId = admId,
                            req.PatientId,
                            PayMethod = string.IsNullOrWhiteSpace(req.DepositPayMethod) ? "CASH" : req.DepositPayMethod.Trim().ToUpperInvariant(),
                            Amount = depositBal,
                            Balance = depositBal,
                            ReceiptNo = receiptNo,
                            OpBy = staffId
                        }, tx, cancellationToken: ct));
                    }

                    return new
                    {
                        id = admId,
                        admNo,
                        patientId = req.PatientId,
                        status = "REGISTERED",
                        depositBalance = depositBal,
                        rowVersion = 1
                    };
                }, ct);

                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 201, JsonSerializer.Serialize(created), ct);
                }
                return Results.Created($"/api/v1/inpatient/admissions/{created.id}", created);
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

        // 4. 住院预交金缴纳或退还（先锁 ip_admission 串行化余额计算）
        group.MapPost("/admissions/{admissionId:long}/deposits", async (
            long admissionId,
            DepositRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (req.Amount <= 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "金额非法", "预交金交易金额必须大于 0。", 400);
            }

            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, long PatientId, string Status)>(new CommandDefinition(
                    "SELECT id, patient_id, status FROM ip_admission WHERE id = @Id;", new { Id = admissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);
                }

                var curBal = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                    "SELECT COALESCE((SELECT balance_after FROM fin_deposit_ledger WHERE admission_id = @Id ORDER BY id DESC LIMIT 1), 0);",
                    new { Id = admissionId }, tx, cancellationToken: ct));

                var transType = req.TransType.Trim().ToUpperInvariant();
                var delta = transType == "REFUND" ? -req.Amount : req.Amount;
                var newBal = curBal + delta;
                if (newBal < 0)
                {
                    throw new BusinessException(ErrorCodes.DepositInsufficient, "预交金余额不足", $"当前预交金余额 ¥{curBal:F2}，不足以退还 ¥{req.Amount:F2}。", 422);
                }

                var receiptNo = $"YJ{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO fin_deposit_ledger
                        (admission_id, patient_id, trans_type, pay_method, amount, balance_after, receipt_no, operated_by)
                    VALUES
                        (@AdmId, @PatientId, @TransType, @PayMethod, @Amount, @BalanceAfter, @ReceiptNo, @OpBy);
                    """, new
                {
                    AdmId = admissionId,
                    adm.PatientId,
                    TransType = transType,
                    PayMethod = string.IsNullOrWhiteSpace(req.PayMethod) ? "CASH" : req.PayMethod.Trim().ToUpperInvariant(),
                    Amount = delta,
                    BalanceAfter = newBal,
                    ReceiptNo = receiptNo,
                    OpBy = staffId
                }, tx, cancellationToken: ct));

                return new { admissionId, transType, amount = delta, balanceAfter = newBal, receiptNo };
            }, ct);

            return Results.Ok(res);
        });

        // 5. 病区床位图查询
        group.MapGet("/wards/{wardId:long}/beds", async (long wardId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT b.id, b.ward_id AS "wardId", b.bed_no AS "bedNo", b.bed_status AS "bedStatus",
                       b.current_adm_id AS "currentAdmId", b.row_version AS "rowVersion",
                       a.adm_no AS "admNo", p.name AS "patientName", p.mrn
                FROM sys_bed b
                LEFT JOIN ip_admission a ON a.id = b.current_adm_id
                LEFT JOIN pat_patient p ON p.id = a.patient_id
                WHERE b.ward_id = @WardId AND b.is_active = TRUE
                ORDER BY b.bed_no;
                """, new { WardId = wardId }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 6. 护士站入区分床（REGISTERED -> IN_WARD，锁定床位 + 写 ip_bed_transfer）
        group.MapPost("/admissions/{admissionId:long}/enter-ward", async (
            long admissionId,
            EnterWardRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, string AdmNo, long DeptId, string Status, int RowVersion)>(new CommandDefinition(
                    "SELECT id, adm_no, dept_id, status, row_version FROM ip_admission WHERE id = @Id;",
                    new { Id = admissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);
                }
                if (adm.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "住院记录已变更，请刷新。", 409);
                }
                if (adm.Status != "REGISTERED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可重复入区", $"当前住院状态为 {adm.Status}。", 422);
                }

                // 全局锁序：患者锁后锁 sys_bed
                var bed = await conn.QuerySingleOrDefaultAsync<(long Id, string BedNo, string BedStatus, long? CurrentAdmId)>(new CommandDefinition(
                    "SELECT id, bed_no, bed_status, current_adm_id FROM sys_bed WHERE id = @BedId AND ward_id = @WardId FOR UPDATE;",
                    new { req.BedId, req.WardId }, tx, cancellationToken: ct));
                if (bed.Id == 0)
                {
                    throw new BusinessException(ErrorCodes.NotFound, "床位不存在", $"未找到目标床位 ID={req.BedId}。", 404);
                }
                if (bed.BedStatus != "VACANT" || bed.CurrentAdmId.HasValue)
                {
                    throw new BusinessException(ErrorCodes.BedAlreadyOccupied, "床位已被占用", $"床位 {bed.BedNo} 已被其他患者占用，请刷新床位图重选。", 409);
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE sys_bed SET bed_status = 'OCCUPIED', current_adm_id = @AdmId, row_version = row_version + 1
                    WHERE id = @BedId;
                    """, new { AdmId = admissionId, req.BedId }, tx, cancellationToken: ct));

                var nextVer = adm.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_admission
                    SET ward_id = @WardId,
                        bed_id = @BedId,
                        attending_doctor_id = COALESCE(@DocId, attending_doctor_id),
                        status = 'IN_WARD',
                        entered_ward_at = NOW(),
                        entered_ward_by = @NurseId,
                        row_version = @NextVer
                    WHERE id = @AdmId;
                    """, new { AdmId = admissionId, req.WardId, req.BedId, DocId = req.AttendingDoctorId, NurseId = staffId, NextVer = nextVer }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ip_bed_transfer (admission_id, to_dept_id, to_ward_id, to_bed_id, transfer_type, operated_by)
                    VALUES (@AdmId, @DeptId, @WardId, @BedId, 'ENTER_WARD', @OpBy);
                    """, new { AdmId = admissionId, adm.DeptId, req.WardId, req.BedId, OpBy = staffId }, tx, cancellationToken: ct));

                return new
                {
                    admissionId,
                    admNo = adm.AdmNo,
                    status = "IN_WARD",
                    bedNo = bed.BedNo,
                    enteredWardAt = DateTimeOffset.Now,
                    rowVersion = nextVer
                };
            }, ct);

            return Results.Ok(res);
        });

        // 7. 患者换床/转科（按 sys_bed.id ASC 一次性加锁，彻底杜绝 AB-BA 死锁）
        group.MapPost("/admissions/{admissionId:long}/transfer-bed", async (
            long admissionId,
            TransferBedRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, long DeptId, long WardId, long? BedId, string Status, int RowVersion)>(new CommandDefinition(
                    "SELECT id, dept_id, ward_id, bed_id, status, row_version FROM ip_admission WHERE id = @Id;",
                    new { Id = admissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0 || adm.Status != "IN_WARD" || !adm.BedId.HasValue)
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可换床", "仅在院已分床患者支持换床/转科。", 422);
                }
                if (adm.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "住院状态已变更，请刷新。", 409);
                }

                var bedIds = new[] { adm.BedId.Value, req.ToBedId }.Distinct().OrderBy(x => x).ToArray();
                var lockedBeds = (await conn.QueryAsync<(long Id, string BedNo, string BedStatus, long? CurrentAdmId)>(new CommandDefinition(
                    "SELECT id, bed_no, bed_status, current_adm_id FROM sys_bed WHERE id = ANY(@Ids) ORDER BY id ASC FOR UPDATE;",
                    new { Ids = bedIds }, tx, cancellationToken: ct))).ToDictionary(b => b.Id);

                if (!lockedBeds.TryGetValue(req.ToBedId, out var targetBed) || targetBed.BedStatus != "VACANT")
                {
                    throw new BusinessException(ErrorCodes.BedAlreadyOccupied, "目标床位不可用", "目标床位已被占用或不存在。", 409);
                }

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE sys_bed SET bed_status = 'VACANT', current_adm_id = NULL, row_version = row_version + 1 WHERE id = @OldBedId;",
                    new { OldBedId = adm.BedId.Value }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE sys_bed SET bed_status = 'OCCUPIED', current_adm_id = @AdmId, row_version = row_version + 1 WHERE id = @NewBedId;",
                    new { AdmId = admissionId, NewBedId = req.ToBedId }, tx, cancellationToken: ct));

                var nextVer = adm.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_admission
                    SET dept_id = @ToDeptId, ward_id = @ToWardId, bed_id = @ToBedId, row_version = @NextVer
                    WHERE id = @AdmId;
                    """, new { AdmId = admissionId, req.ToDeptId, req.ToWardId, req.ToBedId, NextVer = nextVer }, tx, cancellationToken: ct));

                var transferType = adm.DeptId != req.ToDeptId ? "CHANGE_DEPT" : "CHANGE_BED";
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ip_bed_transfer (admission_id, from_dept_id, to_dept_id, from_ward_id, to_ward_id, from_bed_id, to_bed_id, transfer_type, operated_by)
                    VALUES (@AdmId, @FromDept, @ToDept, @FromWard, @ToWard, @FromBed, @ToBed, @Type, @OpBy);
                    """, new
                {
                    AdmId = admissionId,
                    FromDept = adm.DeptId,
                    ToDept = req.ToDeptId,
                    FromWard = adm.WardId,
                    ToWard = req.ToWardId,
                    FromBed = adm.BedId.Value,
                    ToBed = req.ToBedId,
                    Type = transferType,
                    OpBy = staffId
                }, tx, cancellationToken: ct));

                return new { admissionId, bedNo = targetBed.BedNo, transferType, rowVersion = nextVer };
            }, ct);

            return Results.Ok(res);
        });

        // 8. 医生开立出院通知（IN_WARD -> DISCHARGE_ORDERED，校验未停长期医嘱，床位保持占用直至出院结算）
        group.MapPost("/admissions/{admissionId:long}/order-discharge", async (
            long admissionId,
            RowVersionOnlyRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);

                var adm = await conn.QuerySingleOrDefaultAsync<(long Id, string Status, int RowVersion)>(new CommandDefinition(
                    "SELECT id, status, row_version FROM ip_admission WHERE id = @Id;", new { Id = admissionId }, tx, cancellationToken: ct));
                if (adm.Id == 0 || adm.Status != "IN_WARD")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可开立出院通知", "仅在院（IN_WARD）患者可开立出院通知。", 422);
                }
                if (adm.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "住院状态已变更。", 409);
                }

                var activeLongTerm = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*)::int FROM ip_order
                    WHERE admission_id = @AdmId AND order_type = 'LONG_TERM'
                      AND status IN ('SUBMITTED', 'VERIFIED', 'EXECUTING', 'STOP_REQUESTED');
                    """, new { AdmId = admissionId }, tx, cancellationToken: ct));

                if (activeLongTerm > 0)
                {
                    throw new BusinessException(
                        ErrorCodes.OrderInvalidTransition,
                        "存在未停止的长期医嘱",
                        $"患者仍有 {activeLongTerm} 条未停止确认的长期医嘱，请先全部停嘱并由护士确认后再办理出院。",
                        422);
                }

                var nextVer = adm.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE ip_admission SET status = 'DISCHARGE_ORDERED', row_version = @NextVer WHERE id = @Id;",
                    new { Id = admissionId, NextVer = nextVer }, tx, cancellationToken: ct));

                return new { admissionId, status = "DISCHARGE_ORDERED", rowVersion = nextVer };
            }, ct);

            return Results.Ok(res);
        });

        // 9. 取消出院通知（DISCHARGE_ORDERED -> IN_WARD）
        group.MapPost("/admissions/{admissionId:long}/cancel-discharge-order", async (
            long admissionId,
            RowVersionOnlyRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockInpatientAdmissionAsync(conn, tx, admissionId, ct);
                var updated = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE ip_admission SET status = 'IN_WARD', row_version = row_version + 1
                    WHERE id = @Id AND status = 'DISCHARGE_ORDERED' AND row_version = @RowVersion;
                    """, new { Id = admissionId, req.RowVersion }, tx, cancellationToken: ct));
                if (updated == 0)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "取消出院通知失败", "状态不匹配或并发版本冲突。", 409);
                }
                return new { admissionId, status = "IN_WARD", rowVersion = req.RowVersion + 1 };
            }, ct);
            return Results.Ok(res);
        });

        return api;
    }

    private static (string[] Allowed, Dictionary<string, string> Disabled) ComputeAdmissionActions(string status)
    {
        var allowed = new List<string>();
        var disabled = new Dictionary<string, string>();
        switch (status)
        {
            case "REGISTERED":
                allowed.Add("ENTER_WARD");
                allowed.Add("DEPOSIT");
                disabled["ORDER_EXECUTE"] = "患者未完成护士站入区分床，暂不可执行住院医嘱";
                disabled["DISCHARGE_SETTLE"] = "患者尚未入区";
                break;
            case "IN_WARD":
                allowed.Add("DEPOSIT");
                allowed.Add("TRANSFER_BED");
                allowed.Add("ORDER_CREATE");
                allowed.Add("ORDER_VERIFY");
                allowed.Add("ORDER_EXECUTE");
                allowed.Add("ORDER_DISCHARGE");
                disabled["DISCHARGE_SETTLE"] = "需先由医生开立出院通知（DISCHARGE_ORDERED）";
                break;
            case "DISCHARGE_ORDERED":
                allowed.Add("DEPOSIT");
                allowed.Add("CANCEL_DISCHARGE_ORDER");
                allowed.Add("DISCHARGE_SETTLE");
                break;
            case "DISCHARGED":
                disabled["ORDER_EXECUTE"] = "患者已出院结算";
                break;
        }
        return (allowed.ToArray(), disabled);
    }

    private static long GetActorUserId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("sub") ?? p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class AdmissionListRow
    {
        public long Id { get; init; }
        public string AdmNo { get; init; } = "";
        public long PatientId { get; init; }
        public string PatientName { get; init; } = "";
        public string Mrn { get; init; } = "";
        public string Gender { get; init; } = "";
        public long DeptId { get; init; }
        public string DeptName { get; init; } = "";
        public long WardId { get; init; }
        public string WardName { get; init; } = "";
        public long? BedId { get; init; }
        public string? BedNo { get; init; }
        public long? AttendingDoctorId { get; init; }
        public string? AttendingDoctorName { get; init; }
        public string FeeType { get; init; } = "";
        public string AdmitDiagName { get; init; } = "";
        public string Status { get; init; } = "";
        public DateTimeOffset AdmittedAt { get; init; }
        public DateTimeOffset? EnteredWardAt { get; init; }
        public DateTimeOffset? DischargedAt { get; init; }
        public int RowVersion { get; init; }
        public decimal DepositBalance { get; init; }
        public decimal TotalFee { get; init; }
    }
}

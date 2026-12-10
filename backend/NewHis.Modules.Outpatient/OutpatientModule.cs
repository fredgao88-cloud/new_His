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
using NewHis.SharedKernel.Integration;

namespace NewHis.Modules.Outpatient;

public sealed record CreateRegistrationRequest(
    long PatientId,
    long DeptId,
    long? DoctorStaffId,
    string? VisitType,
    string? FeeType,
    decimal RegFee,
    string? YbMedType = null,
    string? YbInsutype = null,
    string? YbInsuplcAdmdvs = null,
    string? YbMdtrtId = null,
    string? YbCertType = null,
    string? YbCertNo = null,
    string? YbCardSn = null);

public sealed record CancelRegistrationRequest(string? Reason, int RowVersion);
public sealed record ReassignRegistrationRequest(long DeptId, long? DoctorStaffId, string? Reason, int RowVersion);
public sealed record RowVersionRequest(int RowVersion);

public sealed record UpdateEncounterRequest(
    string? PrimaryDiagCode,
    string? PrimaryDiagName,
    JsonElement? SecondaryDiags,
    int RowVersion);

public sealed record PrescriptionItemInput(
    int? GroupNo,
    string ItemType,        // DRUG / CHARGE_ITEM
    long ItemId,
    string? Dosage,
    decimal? SingleDoseQty,
    string? SpecialDecoction,
    string? Frequency,
    string? Route,
    int? Days,
    decimal Quantity,
    long? ExecDeptId);

public sealed record CreatePrescriptionRequest(
    string RxType,          // WESTERN / HERBAL / LAB / EXAM / TREATMENT
    int? HerbalDoses,
    decimal? DailyDoses,
    string? DecoctionMethod,
    IReadOnlyList<PrescriptionItemInput> Items);

public sealed record CreateAdmissionNoticeRequest(
    long TargetDeptId,
    long TargetWardId,
    string? FeeType,
    string? AdmitWay,
    string? AdmitDiagCode,
    string AdmitDiagName,
    decimal PrepaySuggest);

public static class OutpatientModule
{
    public static IServiceCollection AddOutpatientModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapOutpatientEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/outpatient").WithTags("Outpatient & Doctor Workbench").RequireAuthorization();

        // 1. 门诊挂号（支持 0 元号；医保挂号自动走 2201 接口登记并落交易审计日志）
        group.MapPost("/registrations", async (
            CreateRegistrationRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IdempotencyStore idemStore,
            IYbGatewayClient ybGateway,
            CancellationToken ct) =>
        {
            if (req.RegFee < 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "挂号费不可为负数。", 400);
            }

            var actorUserId = GetActorUserId(principal);
            var staffId = GetStaffId(principal);
            var opterNo = principal.FindFirstValue("staff_no") ?? staffId.ToString();
            var opterName = principal.FindFirstValue(ClaimTypes.Name) ?? "操作员";
            var idemKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            Guid? leaseToken = null;
            if (!string.IsNullOrWhiteSpace(idemKey))
            {
                var hash = IdempotencyStore.ComputeRequestHash(JsonSerializer.Serialize(req));
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, "POST /api/v1/outpatient/registrations", hash, 60, ct);
                if (acq.IsReplay && acq.CachedBodyJson is not null)
                {
                    return Results.Content(acq.CachedBodyJson, "application/json", statusCode: acq.CachedStatus ?? 201);
                }
                leaseToken = acq.LeaseToken;
            }

            try
            {
                var regNo = $"MZ{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                var regDate = DateTime.Today;
                var feeType = string.IsNullOrWhiteSpace(req.FeeType) ? "SELF_PAY" : req.FeeType.Trim().ToUpperInvariant();
                var isYb = feeType.StartsWith("YB_", StringComparison.OrdinalIgnoreCase);

                string? ybMdtrtId = req.YbMdtrtId;
                string? ybMedType = req.YbMedType;
                string? ybInsutype = req.YbInsutype;
                string? ybAdmdvs = req.YbInsuplcAdmdvs;
                string? ybMsgId = null;

                if (isYb)
                {
                    await using var preConn = await dbFactory.OpenConnectionAsync(ct);
                    var patYb = await preConn.QueryFirstOrDefaultAsync<(string? psnNo, string? idCardNo, string? insutype, string? admdvs)>(new CommandDefinition(
                        "SELECT yb_psn_no, id_card_no, yb_insutype, yb_insuplc_admdvs FROM pat_patient WHERE id = @Id;",
                        new { Id = req.PatientId }, cancellationToken: ct));
                    var deptInfo = await preConn.QueryFirstOrDefaultAsync<(string code, string name)>(new CommandDefinition(
                        "SELECT code, name FROM sys_dept WHERE id = @Id;",
                        new { Id = req.DeptId }, cancellationToken: ct));
                    string? doctorNo = null;
                    string? doctorName = null;
                    if (req.DoctorStaffId.HasValue)
                    {
                        var docInfo = await preConn.QueryFirstOrDefaultAsync<(string? practitionerCode, string? staffNo, string? name)>(new CommandDefinition(
                            "SELECT yb_practitioner_code, staff_no, name FROM sys_staff WHERE id = @Id;",
                            new { Id = req.DoctorStaffId.Value }, cancellationToken: ct));
                        doctorNo = !string.IsNullOrWhiteSpace(docInfo.practitionerCode) ? docInfo.practitionerCode.Trim() : docInfo.staffNo;
                        doctorName = docInfo.name;
                    }

                    ybMedType ??= "11";
                    ybInsutype ??= patYb.insutype ?? "EMPLOYEE";
                    ybAdmdvs ??= patYb.admdvs ?? "150203";

                    if (string.IsNullOrWhiteSpace(ybMdtrtId))
                    {
                        var insutypeCode = ybInsutype == "EMPLOYEE" ? "310" : ybInsutype == "RESIDENT" ? "390" : ybInsutype;
                        var certType2201 = string.IsNullOrWhiteSpace(req.YbCertType) ? "02" : req.YbCertType.Trim();
                        var certNo2201 = !string.IsNullOrWhiteSpace(req.YbCertNo) ? req.YbCertNo.Trim() : (patYb.idCardNo ?? "");
                        var input2201 = new
                        {
                            data = new
                            {
                                psn_no = patYb.psnNo ?? patYb.idCardNo ?? req.PatientId.ToString(),
                                insutype = insutypeCode,
                                begntime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                                mdtrt_cert_type = certType2201,
                                mdtrt_cert_no = certNo2201,
                                card_sn = req.YbCardSn?.Trim() ?? "",
                                ipt_otp_no = regNo,
                                atddr_no = !string.IsNullOrWhiteSpace(doctorNo) ? doctorNo : (req.DoctorStaffId?.ToString() ?? opterNo),
                                dr_name = !string.IsNullOrWhiteSpace(doctorName) ? doctorName : opterName,
                                dept_code = deptInfo.code ?? req.DeptId.ToString(),
                                dept_name = deptInfo.name ?? "门诊",
                                caty = deptInfo.code ?? "01",
                                med_type = ybMedType
                            }
                        };

                        var ybRes = await ybGateway.CallTransactionAsync(
                            "2201", staffId, opterNo, opterName, input2201, req.PatientId, null, ybAdmdvs, ct);
                        if (!ybRes.Success)
                        {
                            throw new BusinessException(
                                ErrorCodes.YbGatewayError,
                                "医保门诊挂号(2201)失败",
                                ybRes.ErrMsg ?? "医保网关拒绝挂号登记",
                                502);
                        }

                        ybMsgId = ybRes.MsgId;
                        if (ybRes.Output.HasValue
                            && ybRes.Output.Value.TryGetProperty("data", out var dataEl)
                            && dataEl.TryGetProperty("mdtrt_id", out var midEl))
                        {
                            ybMdtrtId = midEl.GetString();
                        }
                        ybMdtrtId ??= $"MDTRT2201{DateTime.Now:yyyyMMddHHmmss}";
                    }
                }

                var created = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
                {
                    var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO op_registration
                            (reg_no, patient_id, dept_id, doctor_staff_id, visit_type, fee_type,
                             yb_mdtrt_id, yb_med_type, yb_insutype, yb_insuplc_admdvs,
                             reg_fee, reg_date, reg_status, consult_status, created_by)
                        VALUES
                            (@RegNo, @PatientId, @DeptId, @DoctorStaffId, @VisitType, @FeeType,
                             @YbMdtrtId, @YbMedType, @YbInsutype, @YbAdmdvs,
                             @RegFee, @RegDate, 'REGISTERED', 'WAITING', @CreatedBy)
                        RETURNING id;
                        """, new
                    {
                        RegNo = regNo,
                        req.PatientId,
                        req.DeptId,
                        req.DoctorStaffId,
                        VisitType = string.IsNullOrWhiteSpace(req.VisitType) ? "NORMAL" : req.VisitType.Trim().ToUpperInvariant(),
                        FeeType = feeType,
                        YbMdtrtId = ybMdtrtId,
                        YbMedType = ybMedType,
                        YbInsutype = ybInsutype,
                        YbAdmdvs = ybAdmdvs,
                        req.RegFee,
                        RegDate = regDate,
                        CreatedBy = staffId
                    }, tx, cancellationToken: ct));

                    return new
                    {
                        id,
                        regNo,
                        patientId = req.PatientId,
                        feeType,
                        ybMdtrtId,
                        ybMedType,
                        ybMsgId,
                        regStatus = "REGISTERED",
                        consultStatus = "WAITING",
                        regFee = req.RegFee,
                        rowVersion = 1,
                        allowedActions = new[] { "START_CONSULT", "CANCEL" },
                        disabledReasons = new Dictionary<string, string>()
                    };
                }, ct);

                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 201, JsonSerializer.Serialize(created), ct);
                }
                return Results.Created($"/api/v1/outpatient/registrations/{created.id}", created);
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

        // 2. 退号作废（支持 0 元号直接作废；医保挂号同步调 2202 撤销登记）
        group.MapPost("/registrations/{id:long}/cancel", async (
            long id,
            CancelRegistrationRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IYbGatewayClient ybGateway,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var opterNo = principal.FindFirstValue("staff_no") ?? staffId.ToString();
            var opterName = principal.FindFirstValue(ClaimTypes.Name) ?? "操作员";
            var result = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, id, ct);

                var reg = await conn.QuerySingleOrDefaultAsync<RegStateRow>(new CommandDefinition("""
                    SELECT id AS Id, reg_no AS RegNo, patient_id AS PatientId, reg_status AS RegStatus,
                           consult_status AS ConsultStatus, reg_fee AS RegFee,
                           yb_mdtrt_id AS YbMdtrtId, yb_insuplc_admdvs AS YbInsuplcAdmdvs,
                           row_version AS RowVersion
                    FROM op_registration WHERE id = @Id;
                    """, new { Id = id }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "挂号记录不存在", $"未找到 ID={id} 的挂号记录。", 404);

                if (reg.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "挂号记录已被修改，请刷新后重试。", 409);
                }
                if (reg.RegStatus == "CANCELLED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "已退号", "该挂号记录已退号作废。", 422);
                }
                if (reg.ConsultStatus != "WAITING")
                {
                    throw new BusinessException(
                        ErrorCodes.RegCannotCancelAfterConsult,
                        "不可直接退号",
                        $"患者当前接诊状态为 {reg.ConsultStatus}，请先取消接诊后再退号。",
                        422);
                }

                var hasCharges = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS(SELECT 1 FROM fin_charge_item WHERE registration_id = @Id AND quantity > 0 AND refunded_qty < quantity);",
                    new { Id = id }, tx, cancellationToken: ct));
                if (hasCharges)
                {
                    throw new BusinessException(
                        ErrorCodes.RegCannotCancelAfterConsult,
                        "存在未退费用",
                        "该挂号单下已有有效费用明细，请先退费后再退号。",
                        422);
                }

                string? ybCancelMsgId = null;
                if (!string.IsNullOrWhiteSpace(reg.YbMdtrtId))
                {
                    var psnNo = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT yb_psn_no FROM pat_patient WHERE id = @Id;",
                        new { Id = reg.PatientId }, tx, cancellationToken: ct));
                    var input2202 = new
                    {
                        data = new
                        {
                            mdtrt_id = reg.YbMdtrtId,
                            psn_no = psnNo ?? reg.PatientId.ToString(),
                            ipt_otp_no = reg.RegNo
                        }
                    };
                    var ybCancelRes = await ybGateway.CallTransactionAsync(
                        "2202", staffId, opterNo, opterName, input2202, reg.PatientId, null, reg.YbInsuplcAdmdvs, ct);
                    if (!ybCancelRes.Success)
                    {
                        throw new BusinessException(
                            ErrorCodes.YbGatewayError,
                            "医保退号撤销(2202)失败",
                            ybCancelRes.ErrMsg ?? "医保网关拒绝撤销挂号",
                            502);
                    }
                    ybCancelMsgId = ybCancelRes.MsgId;
                }

                var nextVer = reg.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE op_registration
                    SET reg_status = 'CANCELLED',
                        cancel_reason = @Reason,
                        cancelled_by = @CancelledBy,
                        cancelled_at = NOW(),
                        row_version = @NextVer
                    WHERE id = @Id;
                    """, new { Id = id, Reason = req.Reason ?? "患者退号", CancelledBy = staffId, NextVer = nextVer }, tx, cancellationToken: ct));

                return new
                {
                    id,
                    regNo = reg.RegNo,
                    regStatus = "CANCELLED",
                    consultStatus = reg.ConsultStatus,
                    ybCancelMsgId,
                    zeroFeeDirectCancel = reg.RegFee == 0m,
                    rowVersion = nextVer
                };
            }, ct);

            return Results.Ok(result);
        });

        // 2.1 门诊改挂/换医生（方案A：未接诊且未收费时，医保号自动执行 2202 撤销原号 + 2201 按新医生重挂，自费号本地直接更新）
        group.MapPost("/registrations/{id:long}/reassign", async (
            long id,
            ReassignRegistrationRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IYbGatewayClient ybGateway,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var opterNo = principal.FindFirstValue("staff_no") ?? staffId.ToString();
            var opterName = principal.FindFirstValue(ClaimTypes.Name) ?? "操作员";
            var reasonText = string.IsNullOrWhiteSpace(req.Reason) ? "挂号窗口改挂换医生" : req.Reason.Trim();

            // 预查目标科室与目标医生信息
            string targetDeptCode, targetDeptName;
            string? targetDoctorCode = null, targetDoctorName = null;
            await using (var metaConn = await dbFactory.OpenConnectionAsync(ct))
            {
                var deptRow = await metaConn.QuerySingleOrDefaultAsync<(string Code, string Name)>(new CommandDefinition(
                    "SELECT code, name FROM sys_dept WHERE id = @Id;",
                    new { Id = req.DeptId }, cancellationToken: ct));
                if (string.IsNullOrWhiteSpace(deptRow.Name))
                {
                    throw new BusinessException(ErrorCodes.ValidationFailed, "目标科室无效", $"未找到科室 ID={req.DeptId}。", 400);
                }
                targetDeptCode = deptRow.Code;
                targetDeptName = deptRow.Name;

                if (req.DoctorStaffId.HasValue)
                {
                    var docRow = await metaConn.QuerySingleOrDefaultAsync<(string? PractitionerCode, string? StaffNo, string? Name)>(new CommandDefinition(
                        "SELECT yb_practitioner_code, staff_no, name FROM sys_staff WHERE id = @Id;",
                        new { Id = req.DoctorStaffId.Value }, cancellationToken: ct));
                    if (string.IsNullOrWhiteSpace(docRow.Name))
                    {
                        throw new BusinessException(ErrorCodes.ValidationFailed, "目标医生无效", $"未找到医生 ID={req.DoctorStaffId.Value}。", 400);
                    }
                    targetDoctorCode = !string.IsNullOrWhiteSpace(docRow.PractitionerCode) ? docRow.PractitionerCode.Trim() : docRow.StaffNo;
                    targetDoctorName = docRow.Name;
                }
            }

            // 第一步：原子校验并锁定原挂号记录；自费号直接就地更新，医保号执行 2202 撤销并先落库 CANCELLED 防幽灵单
            ReassignOldRegRow? oldYbReg = null;
            string? ybCancelMsgId = null;
            object? localUpdateResult = null;

            await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, id, ct);

                var reg = await conn.QuerySingleOrDefaultAsync<ReassignOldRegRow>(new CommandDefinition("""
                    SELECT id AS Id, reg_no AS RegNo, patient_id AS PatientId,
                           dept_id AS DeptId, doctor_staff_id AS DoctorStaffId,
                           visit_type AS VisitType, fee_type AS FeeType,
                           yb_mdtrt_id AS YbMdtrtId, yb_med_type AS YbMedType,
                           yb_insutype AS YbInsutype, yb_insuplc_admdvs AS YbInsuplcAdmdvs,
                           reg_fee AS RegFee, reg_date AS RegDate,
                           reg_status AS RegStatus, consult_status AS ConsultStatus,
                           row_version AS RowVersion
                    FROM op_registration WHERE id = @Id;
                    """, new { Id = id }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "挂号记录不存在", $"未找到 ID={id} 的挂号记录。", 404);

                if (reg.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "挂号记录已被修改，请刷新后重试。", 409);
                }
                if (reg.RegStatus != "REGISTERED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可改挂", "已退号作废的挂号单不可修改医生或科室。", 422);
                }
                if (reg.ConsultStatus != "WAITING")
                {
                    throw new BusinessException(ErrorCodes.RegCannotCancelAfterConsult, "已接诊不可直接改挂", $"患者当前接诊状态为 {reg.ConsultStatus}，请先取消接诊后再改挂。", 422);
                }
                if (reg.DeptId == req.DeptId && reg.DoctorStaffId == req.DoctorStaffId)
                {
                    throw new BusinessException(ErrorCodes.ValidationFailed, "未发生变化", "新选择的科室和接诊医生与原挂号一致。", 400);
                }

                var hasCharges = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS(SELECT 1 FROM fin_charge_item WHERE registration_id = @Id AND quantity > 0 AND refunded_qty < quantity);",
                    new { Id = id }, tx, cancellationToken: ct));
                if (hasCharges)
                {
                    throw new BusinessException(ErrorCodes.RegCannotCancelAfterConsult, "存在未退费用", "该挂号单下已有有效费用明细，请先退费后再改挂。", 422);
                }

                var isYb = reg.FeeType.StartsWith("YB_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(reg.YbMdtrtId);
                if (!isYb)
                {
                    var nextVer = reg.RowVersion + 1;
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE op_registration
                        SET dept_id = @DeptId,
                            doctor_staff_id = @DoctorStaffId,
                            row_version = @NextVer
                        WHERE id = @Id;
                        """, new { Id = id, req.DeptId, req.DoctorStaffId, NextVer = nextVer }, tx, cancellationToken: ct));

                    localUpdateResult = new
                    {
                        id,
                        regNo = reg.RegNo,
                        deptId = req.DeptId,
                        deptName = targetDeptName,
                        doctorStaffId = req.DoctorStaffId,
                        doctorName = targetDoctorName,
                        reassignedMode = "LOCAL_UPDATE",
                        rowVersion = nextVer
                    };
                    return true;
                }

                // 医保号：先调 2202 撤销原医保挂号
                var psnNo = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT yb_psn_no FROM pat_patient WHERE id = @Id;",
                    new { Id = reg.PatientId }, tx, cancellationToken: ct));

                var input2202 = new
                {
                    data = new
                    {
                        mdtrt_id = reg.YbMdtrtId,
                        psn_no = psnNo ?? reg.PatientId.ToString(),
                        ipt_otp_no = reg.RegNo
                    }
                };
                var ybCancelRes = await ybGateway.CallTransactionAsync(
                    "2202", staffId, opterNo, opterName, input2202, reg.PatientId, null, reg.YbInsuplcAdmdvs, ct);
                if (!ybCancelRes.Success)
                {
                    throw new BusinessException(
                        ErrorCodes.YbGatewayError,
                        "改挂失败：原医保挂号撤销(2202)失败",
                        ybCancelRes.ErrMsg ?? "医保网关拒绝撤销原挂号，原挂号记录保持不变。",
                        502);
                }

                ybCancelMsgId = ybCancelRes.MsgId;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE op_registration
                    SET reg_status = 'CANCELLED',
                        cancel_reason = @Reason,
                        cancelled_by = @CancelledBy,
                        cancelled_at = NOW(),
                        row_version = row_version + 1
                    WHERE id = @Id;
                    """, new { Id = id, Reason = $"{reasonText}（改挂自动2202撤销）", CancelledBy = staffId }, tx, cancellationToken: ct));

                oldYbReg = reg;
                return true;
            }, ct);

            if (localUpdateResult is not null)
            {
                return Results.Ok(localUpdateResult);
            }

            // 第二步（医保号）：按新科室/新医生生成新门诊流水号并调用 2201 重新登记
            var src = oldYbReg!;
            var newRegNo = $"MZ{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
            string? newYbMdtrtId = null;
            string? ybRegMsgId = null;

            await using (var patConn = await dbFactory.OpenConnectionAsync(ct))
            {
                var patYb = await patConn.QueryFirstOrDefaultAsync<(string? psnNo, string? idCardNo)>(new CommandDefinition(
                    "SELECT yb_psn_no, id_card_no FROM pat_patient WHERE id = @Id;",
                    new { Id = src.PatientId }, cancellationToken: ct));

                var insutypeCode = src.YbInsutype == "EMPLOYEE" ? "310" : src.YbInsutype == "RESIDENT" ? "390" : (src.YbInsutype ?? "310");
                var input2201 = new
                {
                    data = new
                    {
                        psn_no = patYb.psnNo ?? patYb.idCardNo ?? src.PatientId.ToString(),
                        insutype = insutypeCode,
                        begntime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        mdtrt_cert_type = "02",
                        mdtrt_cert_no = patYb.idCardNo ?? "",
                        card_sn = "",
                        ipt_otp_no = newRegNo,
                        atddr_no = !string.IsNullOrWhiteSpace(targetDoctorCode) ? targetDoctorCode : (req.DoctorStaffId?.ToString() ?? opterNo),
                        dr_name = !string.IsNullOrWhiteSpace(targetDoctorName) ? targetDoctorName : opterName,
                        dept_code = targetDeptCode,
                        dept_name = targetDeptName,
                        caty = targetDeptCode,
                        med_type = src.YbMedType ?? "11"
                    }
                };

                var ybRegRes = await ybGateway.CallTransactionAsync(
                    "2201", staffId, opterNo, opterName, input2201, src.PatientId, null, src.YbInsuplcAdmdvs, ct);
                if (!ybRegRes.Success)
                {
                    throw new BusinessException(
                        ErrorCodes.YbGatewayError,
                        "原医保号已2202撤销，但新挂号(2201)失败",
                        $"原挂号 {src.RegNo} 已成功从医保撤销（2202），重新登记新号失败：{ybRegRes.ErrMsg ?? "网关异常"}，请重新办理挂号。",
                        502);
                }

                ybRegMsgId = ybRegRes.MsgId;
                if (ybRegRes.Output.HasValue
                    && ybRegRes.Output.Value.TryGetProperty("data", out var dataEl)
                    && dataEl.TryGetProperty("mdtrt_id", out var midEl))
                {
                    newYbMdtrtId = midEl.GetString();
                }
                newYbMdtrtId ??= $"MDTRT2201{DateTime.Now:yyyyMMddHHmmss}";
            }

            // 第三步：落库新挂号记录
            var newId = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                return await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO op_registration
                        (reg_no, patient_id, dept_id, doctor_staff_id, visit_type, fee_type,
                         yb_mdtrt_id, yb_med_type, yb_insutype, yb_insuplc_admdvs,
                         reg_fee, reg_date, reg_status, consult_status, created_by)
                    VALUES
                        (@RegNo, @PatientId, @DeptId, @DoctorStaffId, @VisitType, @FeeType,
                         @YbMdtrtId, @YbMedType, @YbInsutype, @YbAdmdvs,
                         @RegFee, @RegDate, 'REGISTERED', 'WAITING', @CreatedBy)
                    RETURNING id;
                    """, new
                {
                    RegNo = newRegNo,
                    src.PatientId,
                    req.DeptId,
                    req.DoctorStaffId,
                    src.VisitType,
                    src.FeeType,
                    YbMdtrtId = newYbMdtrtId,
                    src.YbMedType,
                    src.YbInsutype,
                    YbAdmdvs = src.YbInsuplcAdmdvs,
                    src.RegFee,
                    src.RegDate,
                    CreatedBy = staffId
                }, tx, cancellationToken: ct));
            }, ct);

            return Results.Ok(new
            {
                id = newId,
                regNo = newRegNo,
                cancelledOldId = src.Id,
                cancelledOldRegNo = src.RegNo,
                deptId = req.DeptId,
                deptName = targetDeptName,
                doctorStaffId = req.DoctorStaffId,
                doctorName = targetDoctorName,
                ybMdtrtId = newYbMdtrtId,
                ybCancelMsgId,
                ybRegMsgId,
                reassignedMode = "YB_CANCEL_AND_REREGISTER",
                rowVersion = 1
            });
        });

        // 3. 门诊待诊/就诊中/已诊列表（受 OP_WAITLIST_SCOPE 控制，携带状态透明化字段）
        group.MapGet("/waitlist", async (
            long? deptId,
            DateTime? regDate,
            string? status,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var scope = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT config_value FROM sys_config WHERE config_key = 'OP_WAITLIST_SCOPE';", cancellationToken: ct)) ?? "DEPT";

            long? filterDoctorId = null;
            if (scope.Equals("DOCTOR_ONLY", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(principal.FindFirstValue("staff_id"), out var myStaffId))
                {
                    filterDoctorId = myStaffId;
                }
            }

            var targetDate = (regDate ?? DateTime.Today).Date;
            if (!regDate.HasValue)
            {
                var todayCnt = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM op_registration WHERE reg_date = @Today;",
                    new { Today = targetDate }, cancellationToken: ct));
                if (todayCnt == 0)
                {
                    var latestDate = await conn.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                        "SELECT MAX(reg_date) FROM op_registration;", cancellationToken: ct));
                    if (latestDate.HasValue) targetDate = latestDate.Value.Date;
                }
            }
            var rows = await conn.QueryAsync<WaitlistRow>(new CommandDefinition("""
                SELECT r.id AS Id, r.reg_no AS RegNo, r.patient_id AS PatientId,
                       p.mrn AS Mrn, p.name AS PatientName, p.gender AS Gender, p.birth_date AS BirthDate,
                       p.id_card_no AS IdCardNo, p.phone AS Phone, p.address AS Address,
                       p.yb_psn_no AS YbPsnNo,
                       r.dept_id AS DeptId, d.name AS DeptName,
                       r.doctor_staff_id AS DoctorStaffId, s.name AS DoctorName,
                       r.visit_type AS VisitType, r.fee_type AS FeeType, r.reg_fee AS RegFee,
                       r.yb_mdtrt_id AS YbMdtrtId, r.yb_med_type AS YbMedType,
                       r.yb_insutype AS YbInsutype, r.yb_insuplc_admdvs AS YbInsuplcAdmdvs,
                       r.reg_date AS RegDate, r.reg_status AS RegStatus, r.consult_status AS ConsultStatus,
                       r.created_at AS CreatedAt, r.row_version AS RowVersion,
                       e.id AS EncounterId, e.primary_diag_name AS PrimaryDiagName
                FROM op_registration r
                INNER JOIN pat_patient p ON p.id = r.patient_id
                INNER JOIN sys_dept d ON d.id = r.dept_id
                LEFT JOIN sys_staff s ON s.id = r.doctor_staff_id
                LEFT JOIN op_encounter e ON e.registration_id = r.id
                WHERE r.reg_date = @RegDate
                  AND (@DeptId IS NULL OR r.dept_id = @DeptId)
                  AND (@DoctorId IS NULL OR r.doctor_staff_id IS NULL OR r.doctor_staff_id = @DoctorId)
                  AND (@Status IS NULL OR r.consult_status = @Status)
                ORDER BY r.id DESC;
                """, new
            {
                RegDate = targetDate,
                DeptId = deptId,
                DoctorId = filterDoctorId,
                Status = string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant()
            }, cancellationToken: ct));

            var enriched = rows.Select(r =>
            {
                var (allowed, disabled) = ComputeRegActions(r.RegStatus, r.ConsultStatus);
                return new
                {
                    r.Id, r.RegNo, r.PatientId, r.Mrn, r.PatientName, r.Gender, r.BirthDate,
                    r.IdCardNo, r.Phone, r.Address, r.YbPsnNo,
                    r.DeptId, r.DeptName, r.DoctorStaffId, r.DoctorName, r.VisitType, r.FeeType,
                    r.YbMdtrtId, r.YbMedType, r.YbInsutype, r.YbInsuplcAdmdvs,
                    r.RegFee, r.RegDate, r.RegStatus, r.ConsultStatus, r.CreatedAt, r.RowVersion,
                    r.EncounterId, r.PrimaryDiagName,
                    allowedActions = allowed,
                    disabledReasons = disabled
                };
            });

            return Results.Ok(new { scope, regDate = targetDate.ToString("yyyy-MM-dd"), items = enriched });
        });

        // 4. 开始接诊（返回一体化医生工作台完整上下文）
        group.MapPost("/registrations/{id:long}/start-consult", async (
            long id,
            RowVersionRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var ctx = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, id, ct);

                var reg = await conn.QuerySingleOrDefaultAsync<RegStateRow>(new CommandDefinition("""
                    SELECT id AS Id, reg_no AS RegNo, patient_id AS PatientId, reg_status AS RegStatus,
                           consult_status AS ConsultStatus, reg_fee AS RegFee, row_version AS RowVersion
                    FROM op_registration WHERE id = @Id;
                    """, new { Id = id }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "挂号记录不存在", $"未找到 ID={id} 的挂号记录。", 404);

                if (reg.RegStatus == "CANCELLED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "已退号", "已退号患者无法接诊。", 422);
                }

                var currentRowVersion = reg.RowVersion;
                if (reg.ConsultStatus == "WAITING")
                {
                    if (reg.RowVersion != req.RowVersion)
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "患者状态已变更，请刷新待诊列表。", 409);
                    }
                    currentRowVersion = reg.RowVersion + 1;
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE op_registration
                        SET consult_status = 'IN_CONSULTATION',
                            doctor_staff_id = COALESCE(doctor_staff_id, @DoctorId),
                            row_version = @NextVer
                        WHERE id = @Id;
                        """, new { Id = id, DoctorId = staffId, NextVer = currentRowVersion }, tx, cancellationToken: ct));
                }

                var encounterId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT id FROM op_encounter WHERE registration_id = @RegId;",
                    new { RegId = id }, tx, cancellationToken: ct));

                if (!encounterId.HasValue)
                {
                    encounterId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO op_encounter (registration_id, patient_id, doctor_staff_id)
                        VALUES (@RegId, @PatientId, @DoctorId)
                        RETURNING id;
                        """, new { RegId = id, reg.PatientId, DoctorId = staffId }, tx, cancellationToken: ct));
                }

                var encounter = await conn.QuerySingleAsync(new CommandDefinition("""
                    SELECT id, registration_id AS "registrationId", patient_id AS "patientId",
                           doctor_staff_id AS "doctorStaffId", chief_complaint AS "chiefComplaint",
                           present_illness AS "presentIllness", physical_exam AS "physicalExam",
                           primary_diag_code AS "primaryDiagCode", primary_diag_name AS "primaryDiagName",
                           started_at AS "startedAt", completed_at AS "completedAt", row_version AS "rowVersion"
                    FROM op_encounter WHERE id = @EncounterId;
                    """, new { EncounterId = encounterId.Value }, tx, cancellationToken: ct));

                var prescriptions = (await conn.QueryAsync(new CommandDefinition("""
                    SELECT id, rx_no AS "rxNo", rx_type AS "rxType", herbal_doses AS "herbalDoses",
                           daily_doses AS "dailyDoses", decoction_method AS "decoctionMethod",
                           status, total_amount AS "totalAmount", created_at AS "createdAt"
                    FROM op_prescription WHERE encounter_id = @EncounterId ORDER BY id DESC;
                    """, new { EncounterId = encounterId.Value }, tx, cancellationToken: ct))).ToList();

                var notices = (await conn.QueryAsync(new CommandDefinition("""
                    SELECT n.id, n.notice_no AS "noticeNo", n.status, n.admit_diag_name AS "admitDiagName",
                           n.prepay_suggest AS "prepaySuggest", d.name AS "targetDeptName", w.name AS "targetWardName",
                           n.issued_at AS "issuedAt"
                    FROM ip_admission_notice n
                    INNER JOIN sys_dept d ON d.id = n.target_dept_id
                    INNER JOIN sys_ward w ON w.id = n.target_ward_id
                    WHERE n.source_encounter_id = @EncounterId ORDER BY n.id DESC;
                    """, new { EncounterId = encounterId.Value }, tx, cancellationToken: ct))).ToList();

                return new
                {
                    registrationId = id,
                    regNo = reg.RegNo,
                    regRowVersion = currentRowVersion,
                    consultStatus = reg.ConsultStatus == "WAITING" ? "IN_CONSULTATION" : reg.ConsultStatus,
                    encounter,
                    prescriptions,
                    admissionNotices = notices
                };
            }, ct);

            return Results.Ok(ctx);
        });

        // 5. 取消接诊（IN_CONSULTATION -> WAITING）
        group.MapPost("/registrations/{id:long}/cancel-consult", async (
            long id,
            RowVersionRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, id, ct);

                var reg = await conn.QuerySingleOrDefaultAsync<RegStateRow>(new CommandDefinition(
                    "SELECT id AS Id, reg_no AS RegNo, reg_status AS RegStatus, consult_status AS ConsultStatus, row_version AS RowVersion FROM op_registration WHERE id = @Id;",
                    new { Id = id }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "挂号记录不存在", $"未找到 ID={id} 的挂号记录。", 404);

                if (reg.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "挂号状态已变更，请刷新。", 409);
                }
                if (reg.ConsultStatus != "IN_CONSULTATION")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "不可取消接诊", $"当前状态为 {reg.ConsultStatus}。", 422);
                }

                var hasActiveRx = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS(
                        SELECT 1 FROM op_prescription p
                        INNER JOIN op_encounter e ON e.id = p.encounter_id
                        WHERE e.registration_id = @RegId AND p.status NOT IN ('CANCELLED', 'REFUNDED')
                    );
                    """, new { RegId = id }, tx, cancellationToken: ct));
                if (hasActiveRx)
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "已有有效处方", "存在未作废的处方或申请单，无法取消接诊。", 422);
                }

                var nextVer = reg.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE op_registration SET consult_status = 'WAITING', row_version = @NextVer WHERE id = @Id;",
                    new { Id = id, NextVer = nextVer }, tx, cancellationToken: ct));
                return new { id, consultStatus = "WAITING", rowVersion = nextVer };
            }, ct);

            return Results.Ok(res);
        });

        // 6. 更新结构化接诊诊断摘要
        group.MapPut("/encounters/{encounterId:long}", async (
            long encounterId,
            UpdateEncounterRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var affected = await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE op_encounter
                    SET primary_diag_code = @Code,
                        primary_diag_name = @Name,
                        secondary_diags = COALESCE(CAST(@Sec AS jsonb), secondary_diags),
                        row_version = row_version + 1
                    WHERE id = @Id AND row_version = @RowVersion;
                    """, new
                {
                    Id = encounterId,
                    Code = req.PrimaryDiagCode,
                    Name = req.PrimaryDiagName,
                    Sec = req.SecondaryDiags.HasValue ? req.SecondaryDiags.Value.GetRawText() : null,
                    req.RowVersion
                }, tx, cancellationToken: ct));

                if (affected == 0)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "接诊记录不存在或已被修改。", 409);
                }
                return new { encounterId, rowVersion = req.RowVersion + 1 };
            }, ct);
            return Results.Ok(res);
        });

        // 7. 开立门诊处方（西药/中药/检验检查/治疗）并自动生成待收费明细 fin_charge_item
        group.MapPost("/encounters/{encounterId:long}/prescriptions", async (
            long encounterId,
            CreatePrescriptionRequest req,
            HttpContext http,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            IdempotencyStore idemStore,
            CancellationToken ct) =>
        {
            if (req.Items is null || req.Items.Count == 0)
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "处方明细为空", "请至少添加一项药品或诊疗项目。", 400);
            }

            var actorUserId = GetActorUserId(principal);
            var staffId = GetStaffId(principal);
            var idemKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault();
            Guid? leaseToken = null;
            if (!string.IsNullOrWhiteSpace(idemKey))
            {
                var hash = IdempotencyStore.ComputeRequestHash(JsonSerializer.Serialize(req));
                var acq = await idemStore.AcquireAsync(actorUserId, idemKey, $"POST /api/v1/outpatient/encounters/{encounterId}/prescriptions", hash, 60, ct);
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
                    var enc = await conn.QuerySingleOrDefaultAsync<EncounterMetaRow>(new CommandDefinition(
                        "SELECT id AS Id, registration_id AS RegistrationId, patient_id AS PatientId FROM op_encounter WHERE id = @Id;",
                        new { Id = encounterId }, tx, cancellationToken: ct))
                        ?? throw new BusinessException(ErrorCodes.NotFound, "接诊记录不存在", $"未找到接诊 ID={encounterId}。", 404);

                    await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, enc.RegistrationId, ct);

                    var rxType = req.RxType.Trim().ToUpperInvariant();
                    var rxNo = $"RX{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                    var rxId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO op_prescription
                            (rx_no, encounter_id, patient_id, rx_type, herbal_doses, daily_doses, decoction_method, status, total_amount, doctor_staff_id)
                        VALUES
                            (@RxNo, @EncounterId, @PatientId, @RxType, @HerbalDoses, @DailyDoses, @DecoctionMethod, 'SUBMITTED', 0, @DoctorId)
                        RETURNING id;
                        """, new
                    {
                        RxNo = rxNo,
                        EncounterId = encounterId,
                        enc.PatientId,
                        RxType = rxType,
                        req.HerbalDoses,
                        req.DailyDoses,
                        req.DecoctionMethod,
                        DoctorId = staffId
                    }, tx, cancellationToken: ct));

                    decimal totalAmount = 0m;
                    var itemResults = new List<object>();

                    foreach (var it in req.Items)
                    {
                        var itemType = it.ItemType.Trim().ToUpperInvariant();
                        decimal qty = it.Quantity;
                        if (rxType == "HERBAL" && it.SingleDoseQty.HasValue && req.HerbalDoses.HasValue && req.HerbalDoses.Value > 0)
                        {
                            qty = it.SingleDoseQty.Value * req.HerbalDoses.Value;
                        }
                        if (qty <= 0)
                        {
                            throw new BusinessException(ErrorCodes.ValidationFailed, "数量非法", "处方明细数量必须大于 0。", 400);
                        }

                        string itemCode, itemName, unit, mrFeeCategory;
                        string? spec = null;
                        decimal unitPrice;
                        long? execDeptId = it.ExecDeptId;

                        if (itemType == "DRUG")
                        {
                            var drug = await conn.QuerySingleOrDefaultAsync<DrugLookupRow>(new CommandDefinition("""
                                SELECT id AS Id, drug_code AS Code, name AS Name, spec AS Spec,
                                       base_unit AS Unit, retail_price AS Price, mr_fee_category AS MrFeeCategory
                                FROM dict_drug WHERE id = @Id;
                                """, new { Id = it.ItemId }, tx, cancellationToken: ct))
                                ?? throw new BusinessException(ErrorCodes.NotFound, "药品不存在", $"未找到药品 ID={it.ItemId}。", 404);
                            itemCode = drug.Code;
                            itemName = drug.Name;
                            spec = drug.Spec;
                            unit = drug.Unit;
                            unitPrice = drug.Price;
                            mrFeeCategory = drug.MrFeeCategory;
                        }
                        else
                        {
                            var ci = await conn.QuerySingleOrDefaultAsync<ChargeItemLookupRow>(new CommandDefinition("""
                                SELECT id AS Id, item_code AS Code, name AS Name, unit AS Unit,
                                       unit_price AS Price, mr_fee_category AS MrFeeCategory, default_exec_dept_id AS DefaultExecDeptId
                                FROM dict_charge_item WHERE id = @Id;
                                """, new { Id = it.ItemId }, tx, cancellationToken: ct))
                                ?? throw new BusinessException(ErrorCodes.NotFound, "诊疗项目不存在", $"未找到诊疗项目 ID={it.ItemId}。", 404);
                            itemCode = ci.Code;
                            itemName = ci.Name;
                            unit = ci.Unit;
                            unitPrice = ci.Price;
                            mrFeeCategory = ci.MrFeeCategory;
                            execDeptId ??= ci.DefaultExecDeptId;
                        }

                        var amount = Math.Round(qty * unitPrice, 2, MidpointRounding.AwayFromZero);
                        totalAmount += amount;

                        var rxItemId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                            INSERT INTO op_prescription_item
                                (prescription_id, group_no, item_type, item_id, item_code, item_name, spec, dosage, single_dose_qty, special_decoction, frequency, route, days, quantity, unit, unit_price, amount, exec_dept_id)
                            VALUES
                                (@RxId, @GroupNo, @ItemType, @ItemId, @ItemCode, @ItemName, @Spec, @Dosage, @SingleDoseQty, @SpecialDecoction, @Frequency, @Route, @Days, @Qty, @Unit, @UnitPrice, @Amount, @ExecDeptId)
                            RETURNING id;
                            """, new
                        {
                            RxId = rxId,
                            it.GroupNo,
                            ItemType = itemType,
                            it.ItemId,
                            ItemCode = itemCode,
                            ItemName = itemName,
                            Spec = spec,
                            it.Dosage,
                            it.SingleDoseQty,
                            it.SpecialDecoction,
                            it.Frequency,
                            it.Route,
                            it.Days,
                            Qty = qty,
                            Unit = unit,
                            UnitPrice = unitPrice,
                            Amount = amount,
                            ExecDeptId = execDeptId
                        }, tx, cancellationToken: ct));

                        // 同步写入待收费明细 fin_charge_item（固化病案 24 项分类 mr_fee_category）
                        var chargeItemId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                            INSERT INTO fin_charge_item
                                (scene, patient_id, registration_id, source_type, source_id, charge_date, item_code, item_name, mr_fee_category, quantity, unit_price, amount, billed_by)
                            VALUES
                                ('OUTPATIENT', @PatientId, @RegId, 'OP_RX', @RxItemId, CURRENT_DATE, @ItemCode, @ItemName, @MrCat, @Qty, @UnitPrice, @Amount, @BilledBy)
                            RETURNING id;
                            """, new
                        {
                            enc.PatientId,
                            RegId = enc.RegistrationId,
                            RxItemId = rxItemId,
                            ItemCode = itemCode,
                            ItemName = itemName,
                            MrCat = mrFeeCategory,
                            Qty = qty,
                            UnitPrice = unitPrice,
                            Amount = amount,
                            BilledBy = staffId
                        }, tx, cancellationToken: ct));

                        itemResults.Add(new { rxItemId, chargeItemId, itemCode, itemName, quantity = qty, unit, unitPrice, amount });
                    }

                    await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE op_prescription SET total_amount = @Total WHERE id = @RxId;",
                        new { Total = totalAmount, RxId = rxId }, tx, cancellationToken: ct));

                    return new { id = rxId, rxNo, rxType, status = "SUBMITTED", totalAmount, items = itemResults };
                }, ct);

                if (!string.IsNullOrWhiteSpace(idemKey) && leaseToken.HasValue)
                {
                    await idemStore.CompleteAsync(actorUserId, idemKey, leaseToken.Value, 201, JsonSerializer.Serialize(created), ct);
                }
                return Results.Created($"/api/v1/outpatient/prescriptions/{created.id}", created);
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

        // 8. 开立入院通知单（住院证）
        group.MapPost("/encounters/{encounterId:long}/admission-notices", async (
            long encounterId,
            CreateAdmissionNoticeRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.AdmitDiagName))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "入院初步诊断不能为空。", 400);
            }

            var staffId = GetStaffId(principal);
            var created = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var enc = await conn.QuerySingleOrDefaultAsync<EncounterMetaRow>(new CommandDefinition(
                    "SELECT id AS Id, registration_id AS RegistrationId, patient_id AS PatientId FROM op_encounter WHERE id = @Id;",
                    new { Id = encounterId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "接诊记录不存在", $"未找到接诊 ID={encounterId}。", 404);

                var noticeNo = $"ZYZ{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(10, 99)}";
                var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO ip_admission_notice
                        (notice_no, patient_id, source_encounter_id, target_dept_id, target_ward_id, fee_type, admit_way, admit_diag_code, admit_diag_name, prepay_suggest, status, issued_by)
                    VALUES
                        (@NoticeNo, @PatientId, @EncounterId, @TargetDeptId, @TargetWardId, @FeeType, @AdmitWay, @DiagCode, @DiagName, @Prepay, 'ISSUED', @IssuedBy)
                    RETURNING id;
                    """, new
                {
                    NoticeNo = noticeNo,
                    enc.PatientId,
                    EncounterId = encounterId,
                    req.TargetDeptId,
                    req.TargetWardId,
                    FeeType = string.IsNullOrWhiteSpace(req.FeeType) ? "SELF_PAY" : req.FeeType.Trim().ToUpperInvariant(),
                    AdmitWay = req.AdmitWay ?? "门诊",
                    DiagCode = req.AdmitDiagCode,
                    DiagName = req.AdmitDiagName.Trim(),
                    Prepay = req.PrepaySuggest,
                    IssuedBy = staffId
                }, tx, cancellationToken: ct));

                var names = await conn.QuerySingleAsync<(string DeptName, string WardName)>(new CommandDefinition("""
                    SELECT d.name, w.name FROM sys_dept d, sys_ward w WHERE d.id = @DeptId AND w.id = @WardId;
                    """, new { DeptId = req.TargetDeptId, WardId = req.TargetWardId }, tx, cancellationToken: ct));

                return new
                {
                    id,
                    noticeNo,
                    status = "ISSUED",
                    targetDeptName = names.DeptName,
                    targetWardName = names.WardName
                };
            }, ct);

            return Results.Created($"/api/v1/inpatient/admission-notices/{created.id}", created);
        });

        // 9. 结束接诊（IN_CONSULTATION -> COMPLETED）
        group.MapPost("/encounters/{encounterId:long}/complete", async (
            long encounterId,
            RowVersionRequest req,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var enc = await conn.QuerySingleOrDefaultAsync<EncounterMetaRow>(new CommandDefinition(
                    "SELECT id AS Id, registration_id AS RegistrationId, patient_id AS PatientId FROM op_encounter WHERE id = @Id;",
                    new { Id = encounterId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "接诊记录不存在", $"未找到接诊 ID={encounterId}。", 404);

                await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, enc.RegistrationId, ct);

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE op_encounter SET completed_at = NOW(), row_version = row_version + 1 WHERE id = @Id;",
                    new { Id = encounterId }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE op_registration SET consult_status = 'COMPLETED', row_version = row_version + 1 WHERE id = @RegId;",
                    new { RegId = enc.RegistrationId }, tx, cancellationToken: ct));

                return new { encounterId, registrationId = enc.RegistrationId, consultStatus = "COMPLETED" };
            }, ct);
            return Results.Ok(res);
        });

        return api;
    }

    private static (string[] Allowed, Dictionary<string, string> Disabled) ComputeRegActions(string regStatus, string consultStatus)
    {
        var allowed = new List<string>();
        var disabled = new Dictionary<string, string>();
        if (regStatus == "CANCELLED")
        {
            disabled["START_CONSULT"] = "该挂号已退号作废";
            disabled["CANCEL"] = "该挂号已退号作废";
            return (allowed.ToArray(), disabled);
        }

        if (consultStatus == "WAITING")
        {
            allowed.Add("START_CONSULT");
            allowed.Add("CANCEL");
        }
        else if (consultStatus == "IN_CONSULTATION")
        {
            allowed.Add("OPEN_WORKBENCH");
            allowed.Add("CANCEL_CONSULT");
            disabled["CANCEL"] = "患者正在接诊中，需先取消接诊方可退号";
        }
        else
        {
            allowed.Add("OPEN_WORKBENCH");
            disabled["CANCEL"] = "患者已诊毕，不可退号";
        }

        return (allowed.ToArray(), disabled);
    }

    private static long GetActorUserId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("sub") ?? p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class RegStateRow
    {
        public long Id { get; init; }
        public string RegNo { get; init; } = "";
        public long PatientId { get; init; }
        public string RegStatus { get; init; } = "";
        public string ConsultStatus { get; init; } = "";
        public decimal RegFee { get; init; }
        public string? YbMdtrtId { get; init; }
        public string? YbInsuplcAdmdvs { get; init; }
        public int RowVersion { get; init; }
    }

    private sealed class WaitlistRow
    {
        public long Id { get; init; }
        public string RegNo { get; init; } = "";
        public long PatientId { get; init; }
        public string Mrn { get; init; } = "";
        public string PatientName { get; init; } = "";
        public string Gender { get; init; } = "";
        public DateTime? BirthDate { get; init; }
        public string? IdCardNo { get; init; }
        public string? Phone { get; init; }
        public string? Address { get; init; }
        public string? YbPsnNo { get; init; }
        public long DeptId { get; init; }
        public string DeptName { get; init; } = "";
        public long? DoctorStaffId { get; init; }
        public string? DoctorName { get; init; }
        public string VisitType { get; init; } = "";
        public string FeeType { get; init; } = "";
        public string? YbMdtrtId { get; init; }
        public string? YbMedType { get; init; }
        public string? YbInsutype { get; init; }
        public string? YbInsuplcAdmdvs { get; init; }
        public decimal RegFee { get; init; }
        public DateTime RegDate { get; init; }
        public string RegStatus { get; init; } = "";
        public string ConsultStatus { get; init; } = "";
        public DateTimeOffset CreatedAt { get; init; }
        public int RowVersion { get; init; }
        public long? EncounterId { get; init; }
        public string? PrimaryDiagName { get; init; }
    }

    private sealed class ReassignOldRegRow
    {
        public long Id { get; init; }
        public string RegNo { get; init; } = "";
        public long PatientId { get; init; }
        public long DeptId { get; init; }
        public long? DoctorStaffId { get; init; }
        public string VisitType { get; init; } = "NORMAL";
        public string FeeType { get; init; } = "SELF_PAY";
        public string? YbMdtrtId { get; init; }
        public string? YbMedType { get; init; }
        public string? YbInsutype { get; init; }
        public string? YbInsuplcAdmdvs { get; init; }
        public decimal RegFee { get; init; }
        public DateTime RegDate { get; init; }
        public string RegStatus { get; init; } = "";
        public string ConsultStatus { get; init; } = "";
        public int RowVersion { get; init; }
    }

    private sealed class EncounterMetaRow
    {
        public long Id { get; init; }
        public long RegistrationId { get; init; }
        public long PatientId { get; init; }
    }

    private sealed class DrugLookupRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Name { get; init; } = "";
        public string? Spec { get; init; }
        public string Unit { get; init; } = "";
        public decimal Price { get; init; }
        public string MrFeeCategory { get; init; } = "";
    }

    private sealed class ChargeItemLookupRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Name { get; init; } = "";
        public string Unit { get; init; } = "";
        public decimal Price { get; init; }
        public string MrFeeCategory { get; init; } = "";
        public long? DefaultExecDeptId { get; init; }
    }
}

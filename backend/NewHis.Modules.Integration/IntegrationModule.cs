using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Integration;

namespace NewHis.Modules.Integration;

public sealed record YbReadCardRequest(
    long? PatientId,
    string MdtrtCertType,   // 01 电子凭证 / 02 身份证 / 03 社保卡
    string MdtrtCertNo,
    string? CardSn,
    string? RequestId,
    string? PsnName = null);

public sealed record YbReconcileRequest(DateTime? AcctDate);

public sealed record YbVerifyStatusRequest(int RowVersion);

public sealed record Upload4101ARequest(long AdmissionId);

public sealed record ExamReportCallbackRequest(
    string ExtReportId,
    long PatientId,
    long? AdmissionId,
    string? OrderNo,
    string ExamType,
    string? Findings,
    string? Conclusion,
    string? ReportUrl,
    DateTimeOffset? ReportedAt);

public static class IntegrationModule
{
    public static IServiceCollection AddIntegrationModule(this IServiceCollection services)
    {
        services.AddHttpClient("TestMs");
        services.AddScoped<YbGatewayClient>();
        services.AddScoped<IYbGatewayClient>(sp => sp.GetRequiredService<YbGatewayClient>());
        services.AddScoped<LisAdapterService>();
        return services;
    }

    public static RouteGroupBuilder MapIntegrationEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/integration").WithTags("Integration (YB / LIS / Exam)").RequireAuthorization();

        // 1. LIS 检验报告查询（两级匹配 + 不可达自动降级本地缓存）
        group.MapGet("/lis/reports", async (
            long patientId,
            long? admissionId,
            bool? refresh,
            LisAdapterService lis,
            CancellationToken ct) =>
        {
            var (degraded, warning, reports) = await lis.GetReportsAsync(patientId, admissionId, refresh ?? false, ct);
            return Results.Ok(new { patientId, admissionId, degraded, warning, reports });
        });

        // 2. 内镜/PACS 报告查询与外部回写（按 extReportId 幂等）
        group.MapGet("/exam/reports", async (long patientId, long? admissionId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, ext_report_id AS "extReportId", patient_id AS "patientId",
                       admission_id AS "admissionId", order_no AS "orderNo",
                       exam_type AS "examType", findings, conclusion,
                       report_url AS "reportUrl", reported_at AS "reportedAt", synced_at AS "syncedAt"
                FROM ext_exam_report
                WHERE patient_id = @PatientId
                  AND (@AdmissionId IS NULL OR admission_id = @AdmissionId)
                ORDER BY COALESCE(reported_at, synced_at) DESC;
                """, new { PatientId = patientId, AdmissionId = admissionId }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        group.MapPost("/exam/reports/callback", async (ExamReportCallbackRequest req, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.ExtReportId))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "extReportId 不能为空。", 400);
            }

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO ext_exam_report
                    (ext_report_id, patient_id, admission_id, order_no, exam_type, findings, conclusion, report_url, reported_at, synced_at)
                VALUES
                    (@ExtReportId, @PatientId, @AdmissionId, @OrderNo, @ExamType, @Findings, @Conclusion, @ReportUrl, @ReportedAt, NOW())
                ON CONFLICT (ext_report_id) DO UPDATE
                SET findings = EXCLUDED.findings,
                    conclusion = EXCLUDED.conclusion,
                    report_url = EXCLUDED.report_url,
                    reported_at = EXCLUDED.reported_at,
                    synced_at = NOW()
                RETURNING id;
                """, req, cancellationToken: ct));
            return Results.Ok(new { id, req.ExtReportId });
        });

        // 3. 医保 9001 签到 / 9002 签退
        group.MapPost("/yb/signin", async (ClaimsPrincipal principal, YbGatewayClient yb, CancellationToken ct) =>
        {
            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            var signNo = await yb.EnsureSignedInAsync(staffId, opterNo, opterName, ct);
            return Results.Ok(new { staffId, opterNo, signDate = DateTime.Today.ToString("yyyy-MM-dd"), signNo, status = "SIGNED_IN" });
        });

        group.MapPost("/yb/signout", async (ClaimsPrincipal principal, YbGatewayClient yb, CancellationToken ct) =>
        {
            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            await yb.SignOutAsync(staffId, opterNo, opterName, ct);
            return Results.Ok(new { staffId, opterNo, status = "SIGNED_OUT" });
        });

        // 4. 医保读卡 / 人员信息查询（1101/2001）并回写 pat_patient
        group.MapPost("/yb/read-card", async (
            YbReadCardRequest req,
            ClaimsPrincipal principal,
            YbGatewayClient yb,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.MdtrtCertNo))
            {
                throw new BusinessException(ErrorCodes.ValidationFailed, "参数校验失败", "凭证编号/身份证号不能为空。", 400);
            }

            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            var certType = string.IsNullOrWhiteSpace(req.MdtrtCertType) ? "02" : req.MdtrtCertType.Trim();
            var certInputNo = req.MdtrtCertNo.Trim();
            var psnNameInput = req.PsnName?.Trim() ?? "";

            // 若未显式传姓名且为身份证查询，尝试从本地患者档案按 patientId 或身份证号自动补全姓名
            if (certType == "02" && string.IsNullOrWhiteSpace(psnNameInput))
            {
                await using var lookupConn = await dbFactory.OpenConnectionAsync(ct);
                psnNameInput = await lookupConn.ExecuteScalarAsync<string?>(new CommandDefinition("""
                    SELECT name FROM pat_patient
                    WHERE merged_to_patient_id IS NULL
                      AND ((@PatientId IS NOT NULL AND id = @PatientId) OR id_card_no = @CertNo)
                    ORDER BY id DESC
                    LIMIT 1;
                    """, new { req.PatientId, CertNo = certInputNo }, cancellationToken: ct)) ?? "";

                if (string.IsNullOrWhiteSpace(psnNameInput))
                {
                    throw new BusinessException(
                        ErrorCodes.ValidationFailed,
                        "请填写患者姓名",
                        "就诊凭证类型为身份证(02)时，内蒙古医保平台要求同时提供人员姓名(psn_name)，请填写姓名后再查询。",
                        400);
                }
            }

            var input = new
            {
                data = new
                {
                    mdtrt_cert_type = certType,
                    mdtrt_cert_no = certInputNo,
                    card_sn = req.CardSn?.Trim() ?? "",
                    begntime = "",
                    psn_cert_type = "01",
                    certno = certType == "02" ? certInputNo : "",
                    psn_name = psnNameInput
                }
            };

            var callRes = await yb.CallTransactionAsync("1101", staffId, opterNo, opterName, input, req.PatientId, null, null, ct);
            if (!callRes.Success)
            {
                throw new BusinessException(ErrorCodes.YbGatewayError, "医保人员信息查询失败", callRes.ErrMsg ?? "TestMS 异常", 502);
            }

            Yb1101BaseInfo? baseInfo = null;
            var insuList = new List<Yb1101InsuInfo>();
            var idetList = new List<Yb1101IdetInfo>();

            if (callRes.Output.HasValue)
            {
                var o = callRes.Output.Value;
                if (o.TryGetProperty("baseinfo", out var bi) && bi.ValueKind == JsonValueKind.Object)
                {
                    baseInfo = new Yb1101BaseInfo(
                        PsnNo: GetJsonString(bi, "psn_no"),
                        PsnCertType: GetJsonString(bi, "psn_cert_type"),
                        Certno: GetJsonString(bi, "certno"),
                        PsnName: GetJsonString(bi, "psn_name"),
                        Gend: GetJsonString(bi, "gend"),
                        Naty: GetJsonString(bi, "naty"),
                        Brdy: GetJsonString(bi, "brdy"),
                        Age: GetJsonString(bi, "age"),
                        ExpContent: GetJsonString(bi, "expContent") ?? GetJsonString(bi, "exp_content"));
                }

                if (o.TryGetProperty("insuinfo", out var ii) && ii.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in ii.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        insuList.Add(new Yb1101InsuInfo(
                            Balc: GetJsonDecimal(item, "balc"),
                            Insutype: GetJsonString(item, "insutype"),
                            PsnType: GetJsonString(item, "psn_type"),
                            PsnInsuStas: GetJsonString(item, "psn_insu_stas"),
                            PsnInsuDate: GetJsonString(item, "psn_insu_date"),
                            PausInsuDate: GetJsonString(item, "paus_insu_date"),
                            CvlservFlag: GetJsonString(item, "cvlserv_flag"),
                            InsuplcAdmdvs: GetJsonString(item, "insuplc_admdvs"),
                            EmpName: GetJsonString(item, "emp_name"),
                            PsnMgtcode: GetJsonString(item, "psn_mgtcode"),
                            ExpContent: GetJsonString(item, "expContent") ?? GetJsonString(item, "exp_content")));
                    }
                }

                if (o.TryGetProperty("idetinfo", out var idt) && idt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in idt.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        idetList.Add(new Yb1101IdetInfo(
                            PsnIdetType: GetJsonString(item, "psn_idet_type"),
                            PsnTypeLv: GetJsonString(item, "psn_type_lv"),
                            Memo: GetJsonString(item, "memo"),
                            Begntime: GetJsonString(item, "begntime"),
                            Endtime: GetJsonString(item, "endtime")));
                    }
                }
            }

            // 智能选取主参保记录：优先正常参保(psn_insu_stas=1)且为主基本医保(310 职工 / 390 居民)
            var selectedInsuIndex = SelectPrimaryInsuIndex(insuList);
            var selectedInsu = selectedInsuIndex >= 0 ? insuList[selectedInsuIndex] : null;

            var psnNo = baseInfo?.PsnNo;
            var psnName = baseInfo?.PsnName;
            var certno = baseInfo?.Certno;
            var gend = baseInfo?.Gend;
            var insutype = selectedInsu?.Insutype;
            var admdvs = selectedInsu?.InsuplcAdmdvs;
            var balc = selectedInsu?.Balc ?? 0m;

            DateTime? parsedBirthDate = null;
            if (!string.IsNullOrWhiteSpace(baseInfo?.Brdy) && DateTime.TryParse(baseInfo.Brdy, out var brdyDt))
            {
                parsedBirthDate = brdyDt.Date;
            }
            string? parsedGender = gend == "2" ? "F" : gend == "1" ? "M" : null;

            var rawCertNo = !string.IsNullOrWhiteSpace(certno) ? certno.Trim() : certInputNo;
            var feeType = !string.IsNullOrWhiteSpace(admdvs) && !admdvs.StartsWith("1502") ? "YB_REMOTE" : "YB_LOCAL";
            var normalizedInsutype = insutype switch
            {
                "310" or "EMPLOYEE" => "EMPLOYEE",
                "390" or "RESIDENT" => "RESIDENT",
                _ => insutype
            };

            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            long? resolvedPatientId = req.PatientId;
            var autoCreated = false;

            if (!resolvedPatientId.HasValue)
            {
                resolvedPatientId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition("""
                    SELECT id FROM pat_patient
                    WHERE merged_to_patient_id IS NULL
                      AND (id_card_no = @CertNo OR yb_psn_no = @PsnNo OR mrn = @CertNo)
                    ORDER BY id DESC
                    LIMIT 1;
                    """, new { CertNo = rawCertNo, PsnNo = psnNo ?? "" }, cancellationToken: ct));
            }

            if (resolvedPatientId.HasValue)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE pat_patient
                    SET yb_psn_no = COALESCE(@PsnNo, yb_psn_no),
                        yb_insutype = COALESCE(@Insutype, yb_insutype),
                        yb_insuplc_admdvs = COALESCE(@Admdvs, yb_insuplc_admdvs),
                        birth_date = COALESCE(birth_date, @BirthDate),
                        gender = CASE WHEN (gender IS NULL OR gender = 'U') AND @Gender IS NOT NULL THEN @Gender ELSE gender END,
                        default_fee_type = @FeeType,
                        updated_at = NOW()
                    WHERE id = @PatientId;
                    """, new
                {
                    PsnNo = psnNo,
                    Insutype = normalizedInsutype,
                    Admdvs = admdvs,
                    BirthDate = parsedBirthDate,
                    Gender = parsedGender,
                    FeeType = feeType,
                    PatientId = resolvedPatientId.Value
                }, cancellationToken: ct));
            }
            else if (!string.IsNullOrWhiteSpace(psnNo))
            {
                var mrn = $"YB{DateTime.Now:yyyyMMddHHmmss}";
                var name = !string.IsNullOrWhiteSpace(psnName) ? psnName.Trim() : $"医保患者({rawCertNo[^Math.Min(4, rawCertNo.Length)..]})";
                var gender = parsedGender ?? "U";
                resolvedPatientId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO pat_patient
                        (mrn, name, gender, birth_date, id_card_no, default_fee_type, yb_psn_no, yb_insutype, yb_insuplc_admdvs)
                    VALUES
                        (@Mrn, @Name, @Gender, @BirthDate, @IdCardNo, @FeeType, @PsnNo, @Insutype, @Admdvs)
                    RETURNING id;
                    """, new
                {
                    Mrn = mrn,
                    Name = name,
                    Gender = gender,
                    BirthDate = parsedBirthDate,
                    IdCardNo = rawCertNo.Length <= 32 ? rawCertNo : null,
                    FeeType = feeType,
                    PsnNo = psnNo,
                    Insutype = normalizedInsutype,
                    Admdvs = admdvs
                }, cancellationToken: ct));
                autoCreated = true;
            }

            dynamic? patientDto = null;
            if (resolvedPatientId.HasValue)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE int_yb_transaction_log
                    SET patient_id = @PatientId
                    WHERE msgid = @MsgId AND patient_id IS NULL;
                    """, new { PatientId = resolvedPatientId.Value, MsgId = callRes.MsgId }, cancellationToken: ct));

                patientDto = await conn.QueryFirstOrDefaultAsync(new CommandDefinition("""
                    SELECT id, mrn, name, gender, birth_date AS "birthDate",
                           id_card_no AS "idCardNo", phone, address,
                           default_fee_type AS "defaultFeeType",
                           yb_psn_no AS "ybPsnNo", yb_insutype AS "ybInsutype",
                           yb_insuplc_admdvs AS "ybInsuplcAdmdvs"
                    FROM pat_patient WHERE id = @Id;
                    """, new { Id = resolvedPatientId.Value }, cancellationToken: ct));
            }

            return Results.Ok(new
            {
                msgId = callRes.MsgId,
                requestId = req.RequestId,
                patientId = resolvedPatientId,
                autoCreated,
                patient = patientDto,
                psnNo,
                insutype = normalizedInsutype ?? insutype,
                rawInsutype = insutype,
                insuplcAdmdvs = admdvs,
                feeType,
                balance = balc,
                selectedInsuIndex,
                baseinfo = baseInfo,
                insuinfo = insuList,
                idetinfo = idetList,
                rawOutput = callRes.Output
            });
        });

        // 4.1 查询患者最近一次成功的医保 1101 全量返回快照（用于挂号详情侧栏展示）
        group.MapGet("/yb/latest-1101", async (long patientId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var row = await conn.QueryFirstOrDefaultAsync<(string MsgId, string ResponseJson, DateTimeOffset CreatedAt)>(new CommandDefinition("""
                SELECT msgid AS MsgId, response_payload::text AS ResponseJson, created_at AS CreatedAt
                FROM int_yb_transaction_log
                WHERE infno = '1101' AND status = 'SUCCESS' AND patient_id = @PatientId
                ORDER BY id DESC
                LIMIT 1;
                """, new { PatientId = patientId }, cancellationToken: ct));

            if (string.IsNullOrWhiteSpace(row.ResponseJson))
            {
                return Results.Ok(new { found = false });
            }

            try
            {
                using var doc = JsonDocument.Parse(row.ResponseJson);
                var dataEl = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
                if (!dataEl.TryGetProperty("output", out var outputEl) || outputEl.ValueKind != JsonValueKind.Object)
                {
                    return Results.Ok(new { found = false });
                }

                Yb1101BaseInfo? baseInfo = null;
                var insuList = new List<Yb1101InsuInfo>();
                var idetList = new List<Yb1101IdetInfo>();

                if (outputEl.TryGetProperty("baseinfo", out var bi) && bi.ValueKind == JsonValueKind.Object)
                {
                    baseInfo = new Yb1101BaseInfo(
                        PsnNo: GetJsonString(bi, "psn_no"),
                        PsnCertType: GetJsonString(bi, "psn_cert_type"),
                        Certno: GetJsonString(bi, "certno"),
                        PsnName: GetJsonString(bi, "psn_name"),
                        Gend: GetJsonString(bi, "gend"),
                        Naty: GetJsonString(bi, "naty"),
                        Brdy: GetJsonString(bi, "brdy"),
                        Age: GetJsonString(bi, "age"),
                        ExpContent: GetJsonString(bi, "expContent") ?? GetJsonString(bi, "exp_content"));
                }
                if (outputEl.TryGetProperty("insuinfo", out var ii) && ii.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in ii.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        insuList.Add(new Yb1101InsuInfo(
                            Balc: GetJsonDecimal(item, "balc"),
                            Insutype: GetJsonString(item, "insutype"),
                            PsnType: GetJsonString(item, "psn_type"),
                            PsnInsuStas: GetJsonString(item, "psn_insu_stas"),
                            PsnInsuDate: GetJsonString(item, "psn_insu_date"),
                            PausInsuDate: GetJsonString(item, "paus_insu_date"),
                            CvlservFlag: GetJsonString(item, "cvlserv_flag"),
                            InsuplcAdmdvs: GetJsonString(item, "insuplc_admdvs"),
                            EmpName: GetJsonString(item, "emp_name"),
                            PsnMgtcode: GetJsonString(item, "psn_mgtcode"),
                            ExpContent: GetJsonString(item, "expContent") ?? GetJsonString(item, "exp_content")));
                    }
                }
                if (outputEl.TryGetProperty("idetinfo", out var idt) && idt.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in idt.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        idetList.Add(new Yb1101IdetInfo(
                            PsnIdetType: GetJsonString(item, "psn_idet_type"),
                            PsnTypeLv: GetJsonString(item, "psn_type_lv"),
                            Memo: GetJsonString(item, "memo"),
                            Begntime: GetJsonString(item, "begntime"),
                            Endtime: GetJsonString(item, "endtime")));
                    }
                }

                return Results.Ok(new
                {
                    found = true,
                    msgId = row.MsgId,
                    queriedAt = row.CreatedAt,
                    selectedInsuIndex = SelectPrimaryInsuIndex(insuList),
                    baseinfo = baseInfo,
                    insuinfo = insuList,
                    idetinfo = idetList,
                    rawOutput = outputEl.Clone()
                });
            }
            catch
            {
                return Results.Ok(new { found = false });
            }
        });

        // 5. 医保超时/未决结算查证（5203）与 2601 冲正闭环
        group.MapPost("/yb/settlements/{settlementId:long}/verify-status", async (
            long settlementId,
            YbVerifyStatusRequest req,
            ClaimsPrincipal principal,
            YbGatewayClient yb,
            IDbConnectionFactory dbFactory,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            var timeoutSec = int.TryParse(config["Integration:Yb:TimeoutSeconds"], out var ts) ? ts : 30;

            await using var readConn = await dbFactory.OpenConnectionAsync(ct);
            var settle = await readConn.QuerySingleOrDefaultAsync<YbSettleCheckRow>(new CommandDefinition("""
                SELECT id AS Id, scene AS Scene, patient_id AS PatientId, registration_id AS RegistrationId,
                       status AS Status, yb_setl_id AS YbSetlId, total_amount AS TotalAmount, row_version AS RowVersion
                FROM fin_settlement WHERE id = @Id;
                """, new { Id = settlementId }, cancellationToken: ct))
                ?? throw new BusinessException(ErrorCodes.NotFound, "结算单不存在", $"未找到结算单 ID={settlementId}。", 404);

            if (settle.RowVersion != req.RowVersion)
            {
                throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "结算单状态已变更，请刷新。", 409);
            }
            if (settle.Status is not ("PENDING_YB" or "YB_TIMEOUT_UNKNOWN"))
            {
                return Results.Ok(new { settlementId, status = settle.Status, message = "结算单已处于终态，无需查证。" });
            }

            var lastLog = await readConn.QuerySingleOrDefaultAsync<(string InfNo, string MsgId, DateTimeOffset CreatedAt)>(new CommandDefinition("""
                SELECT infno, msgid, created_at
                FROM int_yb_transaction_log
                WHERE settlement_id = @Id
                ORDER BY id DESC LIMIT 1;
                """, new { Id = settlementId }, cancellationToken: ct));

            // 若本地已有 yb_setl_id -> 调 5203 核验并推进 SETTLED
            if (!string.IsNullOrWhiteSpace(settle.YbSetlId))
            {
                var q5203 = await yb.CallTransactionAsync("5203", staffId, opterNo, opterName,
                    new { data = new { setl_id = settle.YbSetlId } }, settle.PatientId, settlementId, null, ct);

                if (q5203.Success)
                {
                    await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
                    {
                        var updated = await conn.ExecuteAsync(new CommandDefinition("""
                            UPDATE fin_settlement
                            SET status = 'SETTLED',
                                yb_setl_time = COALESCE(yb_setl_time, NOW()),
                                yb_acct_date = COALESCE(yb_acct_date, CURRENT_DATE),
                                row_version = row_version + 1
                            WHERE id = @Id AND status IN ('PENDING_YB', 'YB_TIMEOUT_UNKNOWN');
                            """, new { Id = settlementId }, tx, cancellationToken: ct));

                        if (updated > 0)
                        {
                            // 将关联的 RESERVED_PENDING_PAY 发药单正式推进至 PENDING
                            await conn.ExecuteAsync(new CommandDefinition("""
                                UPDATE inv_dispense
                                SET status = 'PENDING', row_version = row_version + 1
                                WHERE settlement_id = @Id AND status = 'RESERVED_PENDING_PAY';
                                """, new { Id = settlementId }, tx, cancellationToken: ct));
                        }
                        return updated;
                    }, ct);

                    return Results.Ok(new { settlementId, status = "SETTLED", action = "VERIFIED_5203" });
                }
            }

            // 本地无 yb_setl_id：严格校验冷却期 created_at + 网关硬超时 + 30s
            var cooldownUntil = (lastLog.CreatedAt == default ? DateTimeOffset.UtcNow : lastLog.CreatedAt).AddSeconds(timeoutSec + 30);
            if (DateTimeOffset.UtcNow < cooldownUntil)
            {
                var remain = Math.Ceiling((cooldownUntil - DateTimeOffset.UtcNow).TotalSeconds);
                throw new BusinessException(
                    ErrorCodes.YbTimeoutUnknown,
                    "医保交易仍在冷却期内",
                    $"请等待 {remain} 秒冷却期结束再发起 2601 冲正，防止误判在途交易。",
                    504);
            }

            // 发起国标 2601 冲正交易（携带 omsgid 与 oinfno）
            var rev2601 = await yb.CallTransactionAsync("2601", staffId, opterNo, opterName,
                new { data = new { omsgid = lastLog.MsgId ?? "", oinfno = lastLog.InfNo ?? "2207" } },
                settle.PatientId, settlementId, null, ct);

            if (!rev2601.Success)
            {
                throw new BusinessException(ErrorCodes.YbGatewayError, "医保 2601 冲正失败", rev2601.ErrMsg ?? "请稍后重试或转人工补偿。", 502);
            }

            // 冲正成功 -> 同事务转 FAILED + 解除费用锁 + 取消 RESERVED_PENDING_PAY 发药单并释放 qty_reserved
            await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                if (settle.RegistrationId.HasValue)
                {
                    await HisTransactionRunner.LockOutpatientRegistrationAsync(conn, tx, settle.RegistrationId.Value, ct);
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE fin_settlement SET status = 'FAILED', row_version = row_version + 1
                    WHERE id = @Id AND status IN ('PENDING_YB', 'YB_TIMEOUT_UNKNOWN');
                    """, new { Id = settlementId }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE fin_charge_item SET settlement_id = NULL WHERE settlement_id = @Id;",
                    new { Id = settlementId }, tx, cancellationToken: ct));

                var dispIds = (await conn.QueryAsync<long>(new CommandDefinition("""
                    SELECT id FROM inv_dispense
                    WHERE settlement_id = @Id AND status = 'RESERVED_PENDING_PAY'
                    ORDER BY id ASC FOR UPDATE;
                    """, new { Id = settlementId }, tx, cancellationToken: ct))).ToList();

                if (dispIds.Count > 0)
                {
                    var items = (await conn.QueryAsync<(long BatchId, decimal Qty)>(new CommandDefinition("""
                        SELECT batch_id, quantity FROM inv_dispense_item WHERE dispense_id = ANY(@Ids) ORDER BY batch_id ASC;
                        """, new { Ids = dispIds.ToArray() }, tx, cancellationToken: ct))).ToList();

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
                        new { Ids = dispIds.ToArray() }, tx, cancellationToken: ct));
                }

                return 0;
            }, ct);

            return Results.Ok(new { settlementId, status = "FAILED", action = "REVERSED_2601_AND_RELEASED" });
        });

        // 6. 医保日结对账（3201/3202）— 前置阻断未决单据与未清零补偿任务
        group.MapPost("/yb/reconcile", async (
            YbReconcileRequest req,
            ClaimsPrincipal principal,
            YbGatewayClient yb,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var acctDate = (req.AcctDate ?? DateTime.Today).Date;
            await using var conn = await dbFactory.OpenConnectionAsync(ct);

            var pendingSettleCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*)::int FROM fin_settlement
                WHERE status IN ('PENDING_YB', 'YB_TIMEOUT_UNKNOWN', 'RESETTLE_PENDING')
                  AND COALESCE(yb_acct_date, settled_at::date) = @AcctDate;
                """, new { AcctDate = acctDate }, cancellationToken: ct));

            var pendingCompCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*)::int FROM int_yb_compensation_task
                WHERE status IN ('REVERSAL_PENDING', 'MANUAL');
                """, cancellationToken: ct));

            if (pendingSettleCount > 0 || pendingCompCount > 0)
            {
                throw new BusinessException(
                    ErrorCodes.ReconcileBlockedByPendingTx,
                    "存在未决医保单据或补偿任务，禁止发起对账",
                    $"当日存在 {pendingSettleCount} 笔未决医保结算单（PENDING_YB/YB_TIMEOUT_UNKNOWN/RESETTLE_PENDING）及 {pendingCompCount} 条未清零补偿任务，请先查证/冲正清零后再执行 3201/3202 对账。",
                    422);
            }

            var groups = (await conn.QueryAsync<ReconcileGroupRow>(new CommandDefinition("""
                SELECT yb_insutype AS Insutype, yb_clr_type AS ClrType, yb_clr_optins AS ClrOptins,
                       COUNT(*)::int AS TxCount,
                       COALESCE(SUM(total_amount), 0) AS MedfeeSumamt,
                       COALESCE(SUM(yb_fund_pay), 0) AS FundPaySumamt,
                       COALESCE(SUM(yb_acct_pay), 0) AS AcctPaySumamt
                FROM fin_settlement
                WHERE yb_acct_date = @AcctDate AND status IN ('SETTLED', 'REFUNDED')
                GROUP BY yb_insutype, yb_clr_type, yb_clr_optins;
                """, new { AcctDate = acctDate }, cancellationToken: ct))).ToList();

            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            var results = new List<object>();

            foreach (var g in groups)
            {
                var input3201 = new
                {
                    data = new
                    {
                        insutype = g.Insutype ?? "390",
                        clr_type = g.ClrType ?? "11",
                        setl_optins = g.ClrOptins ?? "150203",
                        stmt_begndate = acctDate.ToString("yyyy-MM-dd"),
                        stmt_enddate = acctDate.ToString("yyyy-MM-dd"),
                        medfee_sumamt = g.MedfeeSumamt,
                        fund_pay_sumamt = g.FundPaySumamt,
                        acct_pay = g.AcctPaySumamt,
                        fixmedins_setl_cnt = g.TxCount
                    }
                };
                var call = await yb.CallTransactionAsync("3201", staffId, opterNo, opterName, input3201, null, null, null, ct);
                results.Add(new
                {
                    g.Insutype, g.ClrType, g.ClrOptins, g.TxCount,
                    g.MedfeeSumamt, g.FundPaySumamt, g.AcctPaySumamt,
                    msgId = call.MsgId,
                    reconcileOk = call.Success,
                    error = call.ErrMsg
                });
            }

            return Results.Ok(new
            {
                acctDate = acctDate.ToString("yyyy-MM-dd"),
                groupCount = groups.Count,
                blocked = false,
                results
            });
        });

        // 7. 医保交易流水与补偿任务查询（审计与人工介入）
        group.MapGet("/yb/transactions", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, infno, msgid, patient_id AS "patientId", settlement_id AS "settlementId",
                       status, error_message AS "errorMessage", created_at AS "createdAt"
                FROM int_yb_transaction_log
                ORDER BY id DESC
                LIMIT 50;
                """, cancellationToken: ct));
            return Results.Ok(rows);
        });

        group.MapGet("/yb/compensation-tasks", async (IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT id, settlement_id AS "settlementId", task_type AS "taskType",
                       orig_infno AS "origInfno", orig_msgid AS "origMsgid",
                       orig_setl_id AS "origSetlId", status, retry_count AS "retryCount",
                       last_error AS "lastError", created_at AS "createdAt"
                FROM int_yb_compensation_task
                ORDER BY id DESC
                LIMIT 50;
                """, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 8. 医保 4101A 医疗保障基金结算清单上传（校验已签名病案首页与已结算住院结算单）
        group.MapPost("/yb/upload-4101a", async (
            Upload4101ARequest req,
            ClaimsPrincipal principal,
            YbGatewayClient yb,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);

            var homeDoc = await conn.QuerySingleOrDefaultAsync<(long Id, string Status, string ContentJson)>(new CommandDefinition("""
                SELECT d.id, d.status, v.content_json::text
                FROM emr_document d
                INNER JOIN emr_document_version v ON v.document_id = d.id AND v.version_no = d.current_version
                WHERE d.admission_id = @AdmId AND d.doc_type = 'MEDICAL_RECORD_HOME'
                ORDER BY d.id DESC LIMIT 1;
                """, new { AdmId = req.AdmissionId }, cancellationToken: ct));

            if (homeDoc.Id == 0 || homeDoc.Status != "SIGNED")
            {
                throw new BusinessException(
                    ErrorCodes.OrderInvalidTransition,
                    "病案首页未签名",
                    "上传医保 4101A 结算清单前，必须先完成并签名锁定住院病案首页（MEDICAL_RECORD_HOME）。",
                    422);
            }

            var settle = await conn.QuerySingleOrDefaultAsync<(long Id, long PatientId, string SettleNo, string? YbSetlId, string? YbMdtrtId, decimal TotalAmount)>(new CommandDefinition("""
                SELECT id, patient_id, settle_no, yb_setl_id, yb_mdtrt_id, total_amount
                FROM fin_settlement
                WHERE admission_id = @AdmId AND scene = 'INPATIENT' AND status = 'SETTLED'
                ORDER BY id DESC LIMIT 1;
                """, new { AdmId = req.AdmissionId }, cancellationToken: ct));

            if (settle.Id == 0)
            {
                throw new BusinessException(
                    ErrorCodes.OrderInvalidTransition,
                    "尚未完成住院出院结算",
                    "上传 4101A 结算清单前，必须先完成该住院患者的出院结算。",
                    422);
            }

            var feeItems = (await conn.QueryAsync(new CommandDefinition("""
                SELECT mr_fee_category AS "medChrgitm", COALESCE(SUM(amount), 0) AS "amt"
                FROM fin_charge_item WHERE admission_id = @AdmId GROUP BY mr_fee_category;
                """, new { AdmId = req.AdmissionId }, cancellationToken: ct))).ToList();

            var (staffId, opterNo, opterName) = GetActorInfo(principal);
            var payload4101A = new
            {
                setlinfo = new
                {
                    mdtrt_id = settle.YbMdtrtId ?? $"LOCAL_{req.AdmissionId}",
                    setl_id = settle.YbSetlId ?? settle.SettleNo,
                    medfee_sumamt = settle.TotalAmount,
                    home_doc_id = homeDoc.Id
                },
                iteminfo = feeItems
            };

            var call = await yb.CallTransactionAsync("4101A", staffId, opterNo, opterName, payload4101A, settle.PatientId, settle.Id, null, ct);
            if (!call.Success)
            {
                throw new BusinessException(ErrorCodes.YbGatewayError, "4101A 上传失败", call.ErrMsg ?? "TestMS 异常", 502);
            }

            return Results.Ok(new
            {
                admissionId = req.AdmissionId,
                settlementId = settle.Id,
                homeDocId = homeDoc.Id,
                msgId = call.MsgId,
                feeCategoryCount = feeItems.Count,
                status = "UPLOADED"
            });
        });

        return api;
    }

    private static string? GetJsonString(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.GetRawText()
        };
    }

    private static decimal GetJsonDecimal(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el)) return 0m;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var dec)) return dec;
        if (el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString(), out var parsed)) return parsed;
        return 0m;
    }

    private static int SelectPrimaryInsuIndex(IReadOnlyList<Yb1101InsuInfo> list)
    {
        if (list.Count == 0) return -1;

        static bool IsPrimaryBasicPlan(string? code) => code is "310" or "390" or "EMPLOYEE" or "RESIDENT";
        static bool IsActive(string? stas) => stas == "1";

        for (var i = 0; i < list.Count; i++)
            if (IsActive(list[i].PsnInsuStas) && IsPrimaryBasicPlan(list[i].Insutype))
                return i;

        for (var i = 0; i < list.Count; i++)
            if (IsActive(list[i].PsnInsuStas))
                return i;

        for (var i = 0; i < list.Count; i++)
            if (IsPrimaryBasicPlan(list[i].Insutype))
                return i;

        return 0;
    }

    private sealed record Yb1101BaseInfo(
        string? PsnNo,
        string? PsnCertType,
        string? Certno,
        string? PsnName,
        string? Gend,
        string? Naty,
        string? Brdy,
        string? Age,
        string? ExpContent);

    private sealed record Yb1101InsuInfo(
        decimal Balc,
        string? Insutype,
        string? PsnType,
        string? PsnInsuStas,
        string? PsnInsuDate,
        string? PausInsuDate,
        string? CvlservFlag,
        string? InsuplcAdmdvs,
        string? EmpName,
        string? PsnMgtcode,
        string? ExpContent);

    private sealed record Yb1101IdetInfo(
        string? PsnIdetType,
        string? PsnTypeLv,
        string? Memo,
        string? Begntime,
        string? Endtime);

    private static (long StaffId, string OpterNo, string OpterName) GetActorInfo(ClaimsPrincipal p)
    {
        var staffId = long.TryParse(p.FindFirstValue("staff_id"), out var sid) ? sid : 1;
        var opterNo = p.FindFirstValue("staff_no") ?? "0001";
        var opterName = p.FindFirstValue("display_name") ?? "系统管理员";
        return (staffId, opterNo, opterName);
    }

    private sealed class YbSettleCheckRow
    {
        public long Id { get; init; }
        public string Scene { get; init; } = "";
        public long PatientId { get; init; }
        public long? RegistrationId { get; init; }
        public string Status { get; init; } = "";
        public string? YbSetlId { get; init; }
        public decimal TotalAmount { get; init; }
        public int RowVersion { get; init; }
    }

    private sealed class ReconcileGroupRow
    {
        public string? Insutype { get; init; }
        public string? ClrType { get; init; }
        public string? ClrOptins { get; init; }
        public int TxCount { get; init; }
        public decimal MedfeeSumamt { get; init; }
        public decimal FundPaySumamt { get; init; }
        public decimal AcctPaySumamt { get; init; }
    }
}

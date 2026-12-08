using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;

namespace NewHis.Modules.Emr;

public sealed record CreateDocumentRequest(
    string Scene,
    long PatientId,
    long? EncounterId,
    long? AdmissionId,
    string DocType,
    string Title,
    JsonElement ContentJson);

public sealed record UpdateDocumentRequest(
    JsonElement ContentJson,
    string? ContentHtml,
    int RowVersion);

public sealed record SignDocumentRequest(
    string? ContentHtml,
    int RowVersion);

public sealed record UpsertVitalSignRequest(
    DateTime RecordDate,
    string TimeSlot,        // 10:00 / 14:00 / 18:00 / 22:00 / DAILY
    int HospDay,
    decimal? Temperature,
    int? Pulse,
    int? Respiration,
    int? BpSystolic,
    int? BpDiastolic,
    string? StoolCount,
    int? UrineMl,
    decimal? HeightCm,
    decimal? WeightKg,
    int? RowVersion);

public static class EmrModule
{
    public static IServiceCollection AddEmrModule(this IServiceCollection services) => services;

    public static RouteGroupBuilder MapEmrEndpoints(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/emr").WithTags("EMR Documents").RequireAuthorization();

        group.MapGet("/documents", async (long? encounterId, long? admissionId, string? docType, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync<DocListRow>(new CommandDefinition("""
                SELECT d.id AS Id, d.scene AS Scene, d.patient_id AS PatientId,
                       d.encounter_id AS EncounterId, d.admission_id AS AdmissionId,
                       d.doc_type AS DocType, d.title AS Title, d.status AS Status,
                       d.current_version AS CurrentVersion, d.author_id AS AuthorId,
                       s.name AS AuthorName, d.signed_at AS SignedAt,
                       d.updated_at AS UpdatedAt, d.row_version AS RowVersion,
                       v.content_json::text AS ContentJsonText, v.content_html AS ContentHtml
                FROM emr_document d
                LEFT JOIN sys_staff s ON s.id = d.author_id
                LEFT JOIN emr_document_version v ON v.document_id = d.id AND v.version_no = d.current_version
                WHERE (@EncounterId IS NULL OR d.encounter_id = @EncounterId)
                  AND (@AdmissionId IS NULL OR d.admission_id = @AdmissionId)
                  AND (@DocType IS NULL OR d.doc_type = @DocType)
                ORDER BY d.id DESC;
                """, new { EncounterId = encounterId, AdmissionId = admissionId, DocType = string.IsNullOrWhiteSpace(docType) ? null : docType.Trim() }, cancellationToken: ct));

            return Results.Ok(rows.Select(r => new
            {
                r.Id, r.Scene, r.PatientId, r.EncounterId, r.AdmissionId,
                r.DocType, r.Title, r.Status, r.CurrentVersion, r.AuthorId,
                r.AuthorName, r.SignedAt, r.UpdatedAt, r.RowVersion,
                contentJson = JsonDocument.Parse(r.ContentJsonText ?? "{}").RootElement.Clone(),
                r.ContentHtml
            }));
        });

        group.MapPost("/documents", async (
            CreateDocumentRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var docId = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO emr_document (scene, patient_id, encounter_id, admission_id, doc_type, title, status, current_version, author_id)
                    VALUES (@Scene, @PatientId, @EncounterId, @AdmissionId, @DocType, @Title, 'DRAFT', 1, @AuthorId)
                    RETURNING id;
                    """, new
                {
                    Scene = req.Scene.ToUpperInvariant(),
                    req.PatientId,
                    req.EncounterId,
                    req.AdmissionId,
                    DocType = req.DocType.ToUpperInvariant(),
                    req.Title,
                    AuthorId = staffId
                }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO emr_document_version (document_id, version_no, content_json, saved_by)
                    VALUES (@DocId, 1, CAST(@Json AS jsonb), @SavedBy);
                    """, new { DocId = id, Json = req.ContentJson.GetRawText(), SavedBy = staffId }, tx, cancellationToken: ct));

                if (req.DocType.Equals("OP_NOTE", StringComparison.OrdinalIgnoreCase) && req.EncounterId.HasValue)
                {
                    await SyncOpNoteToEncounterAsync(conn, tx, req.EncounterId.Value, req.ContentJson, ct);
                }
                return id;
            }, ct);

            return Results.Created($"/api/v1/emr/documents/{docId}", new { documentId = docId, versionNo = 1, rowVersion = 1, status = "DRAFT" });
        });

        group.MapPut("/documents/{documentId:long}", async (
            long documentId,
            UpdateDocumentRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var doc = await conn.QuerySingleOrDefaultAsync<DocMetaRow>(new CommandDefinition("""
                    SELECT id AS Id, doc_type AS DocType, status AS Status,
                           encounter_id AS EncounterId, current_version AS CurrentVersion, row_version AS RowVersion
                    FROM emr_document WHERE id = @Id FOR UPDATE;
                    """, new { Id = documentId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "文书不存在", $"未找到 ID={documentId} 的病历文书。", 404);

                if (doc.Status == "SIGNED" || doc.Status == "ARCHIVED")
                {
                    throw new BusinessException(ErrorCodes.OrderInvalidTransition, "文书已签名锁定", "已签名的病历文书不可直接覆盖修改。", 422);
                }
                if (doc.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "病历文书已被其他会话修改，请刷新后重试。", 409);
                }

                var nextVer = doc.CurrentVersion + 1;
                var nextRowVer = doc.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE emr_document
                    SET current_version = @NextVer, updated_at = NOW(), row_version = @NextRowVer
                    WHERE id = @Id;
                    """, new { Id = documentId, NextVer = nextVer, NextRowVer = nextRowVer }, tx, cancellationToken: ct));

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO emr_document_version (document_id, version_no, content_json, content_html, saved_by)
                    VALUES (@DocId, @Ver, CAST(@Json AS jsonb), @Html, @SavedBy);
                    """, new { DocId = documentId, Ver = nextVer, Json = req.ContentJson.GetRawText(), Html = req.ContentHtml, SavedBy = staffId }, tx, cancellationToken: ct));

                // 严格遵守规范：OP_NOTE 唯一权威源，同事务回写 op_encounter 主诉/现病史/查体/主诊断
                if (doc.DocType == "OP_NOTE" && doc.EncounterId.HasValue)
                {
                    await SyncOpNoteToEncounterAsync(conn, tx, doc.EncounterId.Value, req.ContentJson, ct);
                }

                return new { documentId, versionNo = nextVer, rowVersion = nextRowVer, status = doc.Status };
            }, ct);

            return Results.Ok(res);
        });

        group.MapPost("/documents/{documentId:long}/sign", async (
            long documentId,
            SignDocumentRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var doc = await conn.QuerySingleOrDefaultAsync<DocMetaRow>(new CommandDefinition("""
                    SELECT id AS Id, doc_type AS DocType, status AS Status,
                           encounter_id AS EncounterId, current_version AS CurrentVersion, row_version AS RowVersion
                    FROM emr_document WHERE id = @Id FOR UPDATE;
                    """, new { Id = documentId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "文书不存在", $"未找到 ID={documentId} 的病历文书。", 404);

                if (doc.RowVersion != req.RowVersion)
                {
                    throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "病历文书版本已变化，请刷新后重试。", 409);
                }
                if (doc.Status == "SIGNED")
                {
                    return new { documentId, status = "SIGNED", rowVersion = doc.RowVersion };
                }

                var nextRowVer = doc.RowVersion + 1;
                await conn.ExecuteAsync(new CommandDefinition("""
                    UPDATE emr_document
                    SET status = 'SIGNED', signed_at = NOW(), updated_at = NOW(), row_version = @NextRowVer
                    WHERE id = @Id;
                    """, new { Id = documentId, NextRowVer = nextRowVer }, tx, cancellationToken: ct));

                if (!string.IsNullOrWhiteSpace(req.ContentHtml))
                {
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE emr_document_version
                        SET content_html = @Html
                        WHERE document_id = @DocId AND version_no = @Ver;
                        """, new { DocId = documentId, Ver = doc.CurrentVersion, Html = req.ContentHtml }, tx, cancellationToken: ct));
                }

                return new { documentId, status = "SIGNED", rowVersion = nextRowVer };
            }, ct);

            return Results.Ok(res);
        });

        // 5. 独立体温单查询（ip_vital_signs）
        group.MapGet("/admissions/{admissionId:long}/vitals", async (long admissionId, IDbConnectionFactory dbFactory, CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var rows = await conn.QueryAsync(new CommandDefinition("""
                SELECT v.id, v.admission_id AS "admissionId", v.record_date AS "recordDate",
                       v.time_slot AS "timeSlot", v.hosp_day AS "hospDay",
                       v.temperature, v.pulse, v.respiration,
                       v.bp_systolic AS "bpSystolic", v.bp_diastolic AS "bpDiastolic",
                       v.stool_count AS "stoolCount", v.urine_ml AS "urineMl",
                       v.height_cm AS "heightCm", v.weight_kg AS "weightKg",
                       s.name AS "recordedByName", v.recorded_at AS "recordedAt", v.row_version AS "rowVersion"
                FROM ip_vital_signs v
                LEFT JOIN sys_staff s ON s.id = v.recorded_by
                WHERE v.admission_id = @AdmId
                ORDER BY v.record_date ASC, v.time_slot ASC;
                """, new { AdmId = admissionId }, cancellationToken: ct));
            return Results.Ok(rows);
        });

        // 6. 体温单录入/更新（按 admission_id + record_date + time_slot 唯一幂等更新）
        group.MapPut("/admissions/{admissionId:long}/vitals", async (
            long admissionId,
            UpsertVitalSignRequest req,
            ClaimsPrincipal principal,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            var staffId = GetStaffId(principal);
            var slot = req.TimeSlot.Trim().ToUpperInvariant();
            var recDate = req.RecordDate.Date;

            var res = await HisTransactionRunner.ExecuteAsync(dbFactory, async (conn, tx) =>
            {
                var patientId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT patient_id FROM ip_admission WHERE id = @Id;", new { Id = admissionId }, tx, cancellationToken: ct))
                    ?? throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);

                var existing = await conn.QuerySingleOrDefaultAsync<(long Id, int RowVersion)>(new CommandDefinition("""
                    SELECT id, row_version FROM ip_vital_signs
                    WHERE admission_id = @AdmId AND record_date = @RecDate AND time_slot = @Slot
                    FOR UPDATE;
                    """, new { AdmId = admissionId, RecDate = recDate, Slot = slot }, tx, cancellationToken: ct));

                if (existing.Id > 0)
                {
                    if (req.RowVersion.HasValue && req.RowVersion.Value != existing.RowVersion)
                    {
                        throw new BusinessException(ErrorCodes.ConcurrencyConflict, "并发版本冲突", "体温单该时段已被修改，请刷新。", 409);
                    }
                    var nextVer = existing.RowVersion + 1;
                    await conn.ExecuteAsync(new CommandDefinition("""
                        UPDATE ip_vital_signs
                        SET hosp_day = @HospDay, temperature = @Temperature, pulse = @Pulse, respiration = @Respiration,
                            bp_systolic = @BpSystolic, bp_diastolic = @BpDiastolic, stool_count = @StoolCount,
                            urine_ml = @UrineMl, height_cm = @HeightCm, weight_kg = @WeightKg,
                            recorded_by = @StaffId, recorded_at = NOW(), row_version = @NextVer
                        WHERE id = @Id;
                        """, new
                    {
                        existing.Id,
                        req.HospDay,
                        req.Temperature,
                        req.Pulse,
                        req.Respiration,
                        req.BpSystolic,
                        req.BpDiastolic,
                        req.StoolCount,
                        req.UrineMl,
                        req.HeightCm,
                        req.WeightKg,
                        StaffId = staffId,
                        NextVer = nextVer
                    }, tx, cancellationToken: ct));
                    return new { id = existing.Id, recordDate = recDate.ToString("yyyy-MM-dd"), timeSlot = slot, rowVersion = nextVer };
                }

                var newId = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO ip_vital_signs
                        (admission_id, patient_id, record_date, time_slot, hosp_day, temperature, pulse, respiration,
                         bp_systolic, bp_diastolic, stool_count, urine_ml, height_cm, weight_kg, recorded_by)
                    VALUES
                        (@AdmId, @PatientId, @RecDate, @Slot, @HospDay, @Temperature, @Pulse, @Respiration,
                         @BpSystolic, @BpDiastolic, @StoolCount, @UrineMl, @HeightCm, @WeightKg, @StaffId)
                    RETURNING id;
                    """, new
                {
                    AdmId = admissionId,
                    PatientId = patientId,
                    RecDate = recDate,
                    Slot = slot,
                    req.HospDay,
                    req.Temperature,
                    req.Pulse,
                    req.Respiration,
                    req.BpSystolic,
                    req.BpDiastolic,
                    req.StoolCount,
                    req.UrineMl,
                    req.HeightCm,
                    req.WeightKg,
                    StaffId = staffId
                }, tx, cancellationToken: ct));

                return new { id = newId, recordDate = recDate.ToString("yyyy-MM-dd"), timeSlot = slot, rowVersion = 1 };
            }, ct);

            return Results.Ok(res);
        });

        // 7. 病案首页自动汇总（从 fin_charge_item.mr_fee_category 汇总 24 项费用 + 自动带入 LIS 乙肝/丙肝/HIV）
        group.MapPost("/admissions/{admissionId:long}/medical-record-home/auto-fill", async (
            long admissionId,
            IDbConnectionFactory dbFactory,
            CancellationToken ct) =>
        {
            await using var conn = await dbFactory.OpenConnectionAsync(ct);
            var adm = await conn.QuerySingleOrDefaultAsync<AdmHomeMetaRow>(new CommandDefinition("""
                SELECT a.id AS Id, a.adm_no AS AdmNo, a.patient_id AS PatientId,
                       p.mrn AS Mrn, p.name AS PatientName, p.gender AS Gender, p.birth_date AS BirthDate,
                       p.id_card_no AS IdCardNo, p.phone AS Phone, p.address AS Address,
                       a.fee_type AS FeeType, a.admit_diag_name AS AdmitDiagName,
                       d.name AS DeptName, w.name AS WardName,
                       a.admitted_at AS AdmittedAt, a.discharged_at AS DischargedAt
                FROM ip_admission a
                INNER JOIN pat_patient p ON p.id = a.patient_id
                INNER JOIN sys_dept d ON d.id = a.dept_id
                INNER JOIN sys_ward w ON w.id = a.ward_id
                WHERE a.id = @Id;
                """, new { Id = admissionId }, cancellationToken: ct))
                ?? throw new BusinessException(ErrorCodes.NotFound, "住院记录不存在", $"未找到住院 ID={admissionId}。", 404);

            var feeRows = (await conn.QueryAsync<(string Category, decimal Amount)>(new CommandDefinition("""
                SELECT mr_fee_category, COALESCE(SUM(amount), 0)
                FROM fin_charge_item
                WHERE admission_id = @Id
                GROUP BY mr_fee_category;
                """, new { Id = admissionId }, cancellationToken: ct))).ToDictionary(x => x.Category, x => x.Amount);

            var totalFee = feeRows.Values.Sum();
            var settle = await conn.QuerySingleOrDefaultAsync<(decimal SelfPay, decimal YbFundPay, decimal YbAcctPay)>(new CommandDefinition("""
                SELECT COALESCE(SUM(self_pay), 0), COALESCE(SUM(yb_fund_pay), 0), COALESCE(SUM(yb_acct_pay), 0)
                FROM fin_settlement WHERE admission_id = @Id AND status = 'SETTLED';
                """, new { Id = admissionId }, cancellationToken: ct));

            // 尝试从 LIS 缓存提取乙肝/丙肝/HIV 结果
            var lisJsons = (await conn.QueryAsync<string>(new CommandDefinition("""
                SELECT items_json::text FROM ext_lab_report
                WHERE patient_id = @PatientId ORDER BY synced_at DESC LIMIT 10;
                """, new { adm.PatientId }, cancellationToken: ct))).ToList();

            string hbsAg = "未做", hcvAb = "未做", hivAb = "未做";
            foreach (var js in lisJsons)
            {
                using var doc = JsonDocument.Parse(js);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var it in doc.RootElement.EnumerateArray())
                {
                    var name = it.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var val = it.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
                    if (name.Contains("乙肝表面抗原") || name.Contains("HBsAg")) hbsAg = val.Contains("阳") || val.Contains("+") ? "阳性" : "阴性";
                    if (name.Contains("丙肝") || name.Contains("HCV")) hcvAb = val.Contains("阳") || val.Contains("+") ? "阳性" : "阴性";
                    if (name.Contains("HIV") || name.Contains("艾滋")) hivAb = val.Contains("阳") || val.Contains("+") ? "阳性" : "阴性";
                }
            }

            var endTime = adm.DischargedAt ?? DateTimeOffset.Now;
            var los = Math.Max(1, (int)(endTime.Date - adm.AdmittedAt.Date).TotalDays);

            return Results.Ok(new
            {
                admissionId,
                admNo = adm.AdmNo,
                patient = new { adm.Mrn, adm.PatientName, adm.Gender, adm.BirthDate, adm.IdCardNo, adm.Phone, adm.Address },
                hospitalization = new
                {
                    adm.FeeType,
                    adm.DeptName,
                    adm.WardName,
                    adm.AdmitDiagName,
                    adm.AdmittedAt,
                    adm.DischargedAt,
                    lengthOfStay = los
                },
                infectiousFlags = new { hbsAg, hcvAb, hivAb },
                feeSummary = new
                {
                    totalFee,
                    selfPay = settle.SelfPay > 0 ? settle.SelfPay : totalFee,
                    ybFundPay = settle.YbFundPay,
                    ybAcctPay = settle.YbAcctPay,
                    generalService = feeRows.GetValueOrDefault("GENERAL_SERVICE"),
                    generalTreatment = feeRows.GetValueOrDefault("GENERAL_TREATMENT"),
                    nursing = feeRows.GetValueOrDefault("NURSING"),
                    bed = feeRows.GetValueOrDefault("BED"),
                    labDiag = feeRows.GetValueOrDefault("LAB_DIAG"),
                    imagingDiag = feeRows.GetValueOrDefault("IMAGING_DIAG"),
                    tcmTreatment = feeRows.GetValueOrDefault("TCM_TREATMENT"),
                    westernMed = feeRows.GetValueOrDefault("WESTERN_MED"),
                    antibiotic = feeRows.GetValueOrDefault("ANTIBIOTIC"),
                    patentTcm = feeRows.GetValueOrDefault("PATENT_TCM"),
                    herbalMed = feeRows.GetValueOrDefault("HERBAL_MED"),
                    material = feeRows.GetValueOrDefault("MATERIAL"),
                    other = feeRows.GetValueOrDefault("OTHER")
                }
            });
        });

        return api;
    }

    private static async Task SyncOpNoteToEncounterAsync(
        Npgsql.NpgsqlConnection conn,
        Npgsql.NpgsqlTransaction tx,
        long encounterId,
        JsonElement content,
        CancellationToken ct)
    {
        static string? Str(JsonElement e, string prop)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE op_encounter
            SET chief_complaint = COALESCE(@ChiefComplaint, chief_complaint),
                present_illness = COALESCE(@PresentIllness, present_illness),
                physical_exam = COALESCE(@PhysicalExam, physical_exam),
                primary_diag_code = COALESCE(@PrimaryDiagCode, primary_diag_code),
                primary_diag_name = COALESCE(@PrimaryDiagName, primary_diag_name),
                row_version = row_version + 1
            WHERE id = @EncounterId;
            """, new
        {
            EncounterId = encounterId,
            ChiefComplaint = Str(content, "chiefComplaint"),
            PresentIllness = Str(content, "presentIllness"),
            PhysicalExam = Str(content, "physicalExam"),
            PrimaryDiagCode = Str(content, "primaryDiagCode") ?? Str(content, "diseInfoCode"),
            PrimaryDiagName = Str(content, "primaryDiagName")
        }, tx, cancellationToken: ct));
    }

    private static long GetStaffId(ClaimsPrincipal p)
        => long.TryParse(p.FindFirstValue("staff_id"), out var id) ? id : 1;

    private sealed class DocMetaRow
    {
        public long Id { get; init; }
        public string DocType { get; init; } = "";
        public string Status { get; init; } = "";
        public long? EncounterId { get; init; }
        public int CurrentVersion { get; init; }
        public int RowVersion { get; init; }
    }

    private sealed class DocListRow
    {
        public long Id { get; init; }
        public string Scene { get; init; } = "";
        public long PatientId { get; init; }
        public long? EncounterId { get; init; }
        public long? AdmissionId { get; init; }
        public string DocType { get; init; } = "";
        public string Title { get; init; } = "";
        public string Status { get; init; } = "";
        public int CurrentVersion { get; init; }
        public long AuthorId { get; init; }
        public string? AuthorName { get; init; }
        public DateTimeOffset? SignedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public int RowVersion { get; init; }
        public string? ContentJsonText { get; init; }
        public string? ContentHtml { get; init; }
    }

    private sealed class AdmHomeMetaRow
    {
        public long Id { get; init; }
        public string AdmNo { get; init; } = "";
        public long PatientId { get; init; }
        public string Mrn { get; init; } = "";
        public string PatientName { get; init; } = "";
        public string Gender { get; init; } = "";
        public DateTime? BirthDate { get; init; }
        public string? IdCardNo { get; init; }
        public string? Phone { get; init; }
        public string? Address { get; init; }
        public string FeeType { get; init; } = "";
        public string AdmitDiagName { get; init; } = "";
        public string DeptName { get; init; } = "";
        public string WardName { get; init; } = "";
        public DateTimeOffset AdmittedAt { get; init; }
        public DateTimeOffset? DischargedAt { get; init; }
    }
}

using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using NewHis.SharedKernel.Data;

namespace NewHis.Modules.Integration;

/// <summary>
/// 现网 LIS 两级匹配适配器：
/// Level 1: 按申请单号 sqdh 精确匹配 (EXACT_SQDH)；
/// Level 2: 按患者姓名 + 就诊时间窗口兜底匹配 (FALLBACK_PATIENT_WINDOW)，兼容检验科手工建单 brlb=1/sqdh=0 场景；
/// 当现网 LIS 不可达时，自动降级返回本地 ext_lab_report 缓存。
/// </summary>
public sealed class LisAdapterService(IDbConnectionFactory pgFactory, IConfiguration config)
{
    public async Task<(bool Degraded, string? Warning, IReadOnlyList<object> Reports)> GetReportsAsync(
        long patientId,
        long? admissionId,
        bool refresh,
        CancellationToken ct)
    {
        bool degraded = false;
        string? warning = null;

        if (refresh)
        {
            var lisConnStr = config["Integration:Lis:SqlServerConnectionString"];
            if (!string.IsNullOrWhiteSpace(lisConnStr))
            {
                try
                {
                    await SyncFromLisSqlServerAsync(lisConnStr, patientId, admissionId, ct);
                }
                catch (Exception ex)
                {
                    degraded = true;
                    warning = $"现网 LIS 暂时不可达，已降级展示本地缓存报告（{ex.Message}）";
                }
            }
        }

        await using var pg = await pgFactory.OpenConnectionAsync(ct);
        var rows = (await pg.QueryAsync<LabReportRow>(new CommandDefinition("""
            SELECT id AS Id, lis_brxx_id AS LisBrxxId, lis_zhid AS LisZhid,
                   patient_id AS PatientId, admission_id AS AdmissionId,
                   order_no AS OrderNo, match_mode AS MatchMode,
                   specimen_type AS SpecimenType, device_name AS DeviceName,
                   tested_at AS TestedAt, reviewed_at AS ReviewedAt,
                   reviewer_name AS ReviewerName, has_abnormal AS HasAbnormal,
                   items_json::text AS ItemsJsonText, synced_at AS SyncedAt
            FROM ext_lab_report
            WHERE patient_id = @PatientId
              AND (@AdmissionId IS NULL OR admission_id = @AdmissionId OR admission_id IS NULL)
            ORDER BY COALESCE(reviewed_at, tested_at, synced_at) DESC;
            """, new { PatientId = patientId, AdmissionId = admissionId }, cancellationToken: ct))).ToList();

        var result = rows.Select(r => (object)new
        {
            r.Id,
            r.LisBrxxId,
            r.LisZhid,
            r.OrderNo,
            r.MatchMode,
            matchHint = r.MatchMode == "FALLBACK_PATIENT_WINDOW"
                ? "该报告由检验科手工建单（未回填住院申请单号），已按姓名与就诊时间窗口关联，请临床核对"
                : null,
            r.SpecimenType,
            r.DeviceName,
            r.TestedAt,
            r.ReviewedAt,
            r.ReviewerName,
            r.HasAbnormal,
            items = JsonDocument.Parse(r.ItemsJsonText ?? "[]").RootElement.Clone()
        }).ToList();

        return (degraded, warning, result);
    }

    private async Task SyncFromLisSqlServerAsync(string lisConnStr, long patientId, long? admissionId, CancellationToken ct)
    {
        await using var pg = await pgFactory.OpenConnectionAsync(ct);
        var pat = await pg.QuerySingleOrDefaultAsync<(string Name, DateTime CreatedAt)>(new CommandDefinition(
            "SELECT name, created_at FROM pat_patient WHERE id = @Id;", new { Id = patientId }, cancellationToken: ct));
        if (string.IsNullOrWhiteSpace(pat.Name)) return;

        var orderNos = (await pg.QueryAsync<string>(new CommandDefinition("""
            SELECT order_no FROM ip_order WHERE patient_id = @PatientId AND item_type = 'LAB'
            ORDER BY id DESC LIMIT 50;
            """, new { PatientId = patientId }, cancellationToken: ct))).ToList();

        var windowDays = int.TryParse(config["Integration:Lis:FallbackWindowDays"], out var d) ? d : 7;
        var since = DateTime.Today.AddDays(-windowDays);

        await using var lisConn = new SqlConnection(lisConnStr);
        await lisConn.OpenAsync(ct);

        var headers = (await lisConn.QueryAsync<LisHeaderRow>(new CommandDefinition("""
            SELECT TOP 20
                   CAST(brxx_id AS VARCHAR(64)) AS BrxxId,
                   CAST(ISNULL(sqdh, '') AS VARCHAR(32)) AS Sqdh,
                   LTRIM(RTRIM(ISNULL(brxm, ''))) AS Brxm,
                   LTRIM(RTRIM(ISNULL(bbmc, ''))) AS SpecimenType,
                   LTRIM(RTRIM(ISNULL(yqmc, ''))) AS DeviceName,
                   jyrq AS TestedAt,
                   shrq AS ReviewedAt,
                   LTRIM(RTRIM(ISNULL(shry, ''))) AS ReviewerName
            FROM bgxt_brxx
            WHERE (brxm = @Name AND jyrq >= @Since)
               OR (@OrderNosCount > 0 AND CAST(sqdh AS VARCHAR(32)) IN @OrderNos)
            ORDER BY jyrq DESC;
            """, new { pat.Name, Since = since, OrderNosCount = orderNos.Count, OrderNos = orderNos.Count > 0 ? orderNos : new List<string> { "__NONE__" } }, cancellationToken: ct))).ToList();

        foreach (var h in headers)
        {
            var exactMatch = !string.IsNullOrWhiteSpace(h.Sqdh) && h.Sqdh != "0" && orderNos.Contains(h.Sqdh);
            var matchMode = exactMatch ? "EXACT_SQDH" : "FALLBACK_PATIENT_WINDOW";

            var items = (await lisConn.QueryAsync<LisItemRow>(new CommandDefinition("""
                SELECT CAST(xmdm AS VARCHAR(32)) AS ItemCode,
                       LTRIM(RTRIM(ISNULL(xmmc, ''))) AS Name,
                       LTRIM(RTRIM(ISNULL(ywmc, ''))) AS Abbr,
                       LTRIM(RTRIM(ISNULL(jg, ''))) AS Value,
                       LTRIM(RTRIM(ISNULL(ts, ''))) AS Flag,
                       LTRIM(RTRIM(ISNULL(dw, ''))) AS Unit,
                       LTRIM(RTRIM(ISNULL(ckfw, ''))) AS RefRange
                FROM bgxt_jyjg
                WHERE CAST(brxx_id AS VARCHAR(64)) = @BrxxId;
                """, new { h.BrxxId }, cancellationToken: ct))).ToList();

            var hasAbnormal = items.Any(i => !string.IsNullOrWhiteSpace(i.Flag) && (i.Flag.Contains("↑") || i.Flag.Contains("↓") || i.Flag.Contains("H") || i.Flag.Contains("L")));
            var itemsJson = JsonSerializer.Serialize(items.Select(i => new
            {
                itemCode = i.ItemCode,
                name = i.Name,
                abbr = i.Abbr,
                value = i.Value,
                flag = i.Flag,
                unit = i.Unit,
                refRange = i.RefRange
            }));

            await pg.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ext_lab_report
                    (lis_brxx_id, lis_zhid, patient_id, admission_id, order_no, match_mode, specimen_type, device_name, tested_at, reviewed_at, reviewer_name, has_abnormal, items_json, synced_at)
                VALUES
                    (@BrxxId, NULL, @PatientId, @AdmissionId, @OrderNo, @MatchMode, @SpecimenType, @DeviceName, @TestedAt, @ReviewedAt, @ReviewerName, @HasAbnormal, CAST(@ItemsJson AS jsonb), NOW())
                ON CONFLICT (lis_brxx_id, lis_zhid) DO UPDATE
                SET has_abnormal = EXCLUDED.has_abnormal,
                    items_json = EXCLUDED.items_json,
                    reviewed_at = EXCLUDED.reviewed_at,
                    synced_at = NOW();
                """, new
            {
                h.BrxxId,
                PatientId = patientId,
                AdmissionId = admissionId,
                OrderNo = exactMatch ? h.Sqdh : null,
                MatchMode = matchMode,
                h.SpecimenType,
                h.DeviceName,
                h.TestedAt,
                h.ReviewedAt,
                h.ReviewerName,
                HasAbnormal = hasAbnormal,
                ItemsJson = itemsJson
            }, cancellationToken: ct));
        }
    }

    private sealed class LabReportRow
    {
        public long Id { get; init; }
        public string LisBrxxId { get; init; } = "";
        public string? LisZhid { get; init; }
        public long? PatientId { get; init; }
        public long? AdmissionId { get; init; }
        public string? OrderNo { get; init; }
        public string MatchMode { get; init; } = "";
        public string? SpecimenType { get; init; }
        public string? DeviceName { get; init; }
        public DateTimeOffset? TestedAt { get; init; }
        public DateTimeOffset? ReviewedAt { get; init; }
        public string? ReviewerName { get; init; }
        public bool HasAbnormal { get; init; }
        public string? ItemsJsonText { get; init; }
        public DateTimeOffset SyncedAt { get; init; }
    }

    private sealed class LisHeaderRow
    {
        public string BrxxId { get; init; } = "";
        public string? Sqdh { get; init; }
        public string Brxm { get; init; } = "";
        public string? SpecimenType { get; init; }
        public string? DeviceName { get; init; }
        public DateTime? TestedAt { get; init; }
        public DateTime? ReviewedAt { get; init; }
        public string? ReviewerName { get; init; }
    }

    private sealed class LisItemRow
    {
        public string ItemCode { get; init; } = "";
        public string Name { get; init; } = "";
        public string Abbr { get; init; } = "";
        public string Value { get; init; } = "";
        public string Flag { get; init; } = "";
        public string Unit { get; init; } = "";
        public string RefRange { get; init; } = "";
    }
}

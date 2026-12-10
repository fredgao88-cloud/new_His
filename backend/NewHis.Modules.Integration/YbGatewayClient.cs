using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using NewHis.SharedKernel.Data;
using NewHis.SharedKernel.Exceptions;
using NewHis.SharedKernel.Integration;

namespace NewHis.Modules.Integration;

/// <summary>
/// 国家医保 TestMS 适配器（遵循 emr-forms-and-yb-integration.md V0.4 规范）：
/// 1. 所有机构编码、院内网关地址收口至配置/环境变量，源码零硬编码；
/// 2. 自动维护按操作员每日 9001 签到与跨午夜 9002->9001 切换；
/// 3. 每次请求与响应先独立落库 int_yb_transaction_log（响应先行落库）；
/// 4. 支持 MockMode 本地开发联调与真实 TestMS /index/index/forwardYb 转发切换。
/// </summary>
public sealed class YbGatewayClient(
    IDbConnectionFactory dbFactory,
    IHttpClientFactory httpClientFactory,
    IConfiguration config) : IYbGatewayClient
{
    private string TestMsBaseUrl => config["Integration:Yb:TestMsBaseUrl"] ?? "";
    private string TargetGatewayUrl => config["Integration:Yb:TargetGatewayUrl"] ?? "";
    private string FixmedinsCode => config["Integration:Yb:FixmedinsCode"] ?? "H00000000000";
    private string FixmedinsName => config["Integration:Yb:FixmedinsName"] ?? "LocalDevHospital";
    private string MdtrtareaAdmvs => config["Integration:Yb:MdtrtareaAdmvs"] ?? "150203";
    private int TimeoutSeconds => int.TryParse(config["Integration:Yb:TimeoutSeconds"], out var s) ? s : 30;
    private bool MockMode => !bool.TryParse(config["Integration:Yb:MockMode"], out var m) || m;

    public async Task<string> EnsureSignedInAsync(long staffId, string opterNo, string opterName, CancellationToken ct)
    {
        await using var conn = await dbFactory.OpenConnectionAsync(ct);
        var today = DateTime.Today;

        var active = await conn.QuerySingleOrDefaultAsync<(long Id, DateTime SignDate, string SignNo)>(new CommandDefinition("""
            SELECT id, sign_date, sign_no
            FROM int_yb_signin
            WHERE staff_id = @StaffId AND status = 'SIGNED_IN'
            ORDER BY id DESC
            LIMIT 1;
            """, new { StaffId = staffId }, cancellationToken: ct));

        if (active.Id > 0 && active.SignDate.Date == today)
        {
            return active.SignNo;
        }

        // 跨午夜规则：存在旧日有效签到则先调 9002 签退
        if (active.Id > 0 && active.SignDate.Date != today)
        {
            await SignOutAsync(staffId, opterNo, opterName, ct);
        }

        var signInInput = new
        {
            signIn = new
            {
                opter_no = opterNo,
                mac = "00-00-00-00-00-00",
                ip = "127.0.0.1"
            }
        };

        var res = await InvokeRawAsync("9001", opterNo, opterName, "", signInInput, null, null, ct);
        if (!res.Success)
        {
            throw new BusinessException(ErrorCodes.YbGatewayError, "医保 9001 签到失败", res.ErrMsg ?? "TestMS 返回错误", 502);
        }

        var signNo = res.Output.HasValue
            && res.Output.Value.TryGetProperty("signinoutb", out var sb)
            && sb.TryGetProperty("sign_no", out var sn)
            ? sn.GetString() ?? $"SIGN{DateTime.Now:yyyyMMddHHmmss}"
            : $"SIGN{DateTime.Now:yyyyMMddHHmmss}";

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO int_yb_signin (staff_id, opter_no, sign_date, sign_no, status)
            VALUES (@StaffId, @OpterNo, @SignDate, @SignNo, 'SIGNED_IN');
            """, new { StaffId = staffId, OpterNo = opterNo, SignDate = today, SignNo = signNo }, cancellationToken: ct));

        return signNo;
    }

    public async Task SignOutAsync(long staffId, string opterNo, string opterName, CancellationToken ct)
    {
        await using var conn = await dbFactory.OpenConnectionAsync(ct);
        var active = await conn.QuerySingleOrDefaultAsync<(long Id, string SignNo)>(new CommandDefinition("""
            SELECT id, sign_no FROM int_yb_signin WHERE staff_id = @StaffId AND status = 'SIGNED_IN' ORDER BY id DESC LIMIT 1;
            """, new { StaffId = staffId }, cancellationToken: ct));

        if (active.Id == 0) return;

        var signOutInput = new { signOut = new { sign_no = active.SignNo, opter_no = opterNo } };
        await InvokeRawAsync("9002", opterNo, opterName, active.SignNo, signOutInput, null, null, ct);

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE int_yb_signin SET status = 'SIGNED_OUT', signed_out_at = NOW() WHERE id = @Id;
            """, new { active.Id }, cancellationToken: ct));
    }

    public async Task<YbCallResult> CallTransactionAsync(
        string infno,
        long staffId,
        string opterNo,
        string opterName,
        object inputPayload,
        long? patientId = null,
        long? settlementId = null,
        string? insuplcAdmdvs = null,
        CancellationToken ct = default)
    {
        var signNo = await EnsureSignedInAsync(staffId, opterNo, opterName, ct);
        return await InvokeRawAsync(infno, opterNo, opterName, signNo, inputPayload, patientId, settlementId, ct, insuplcAdmdvs);
    }

    private async Task<YbCallResult> InvokeRawAsync(
        string infno,
        string opterNo,
        string opterName,
        string signNo,
        object inputPayload,
        long? patientId,
        long? settlementId,
        CancellationToken ct,
        string? insuplcAdmdvs = null)
    {
        var msgId = $"{FixmedinsCode}{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(1000, 9999)}";
        var envelope = new
        {
            infno,
            msgid = msgId,
            mdtrtarea_admvs = MdtrtareaAdmvs,
            insuplc_admdvs = string.IsNullOrWhiteSpace(insuplcAdmdvs) ? MdtrtareaAdmvs : insuplcAdmdvs,
            recer_sys_code = "MBS_LOCAL",
            dev_no = "",
            dev_safe_info = "",
            cainfo = "",
            signtype = "",
            infver = "V1.0",
            opter_type = "1",
            opter = opterNo,
            opter_name = opterName,
            inf_time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            fixmedins_code = FixmedinsCode,
            fixmedins_name = FixmedinsName,
            sign_no = signNo,
            input = inputPayload
        };

        var reqJson = JsonSerializer.Serialize(envelope);

        // 1. 预写入请求报文至 int_yb_transaction_log（独立短事务）
        await using (var conn = await dbFactory.OpenConnectionAsync(ct))
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO int_yb_transaction_log (infno, msgid, patient_id, settlement_id, request_payload, status)
                VALUES (@InfNo, @MsgId, @PatientId, @SettlementId, CAST(@Req AS jsonb), 'TIMEOUT');
                """, new { InfNo = infno, MsgId = msgId, PatientId = patientId, SettlementId = settlementId, Req = reqJson }, cancellationToken: ct));
        }

        YbCallResult result;
        if (MockMode || string.IsNullOrWhiteSpace(TestMsBaseUrl))
        {
            result = SimulateMockResponse(infno, msgId, inputPayload);
        }
        else
        {
            try
            {
                var client = httpClientFactory.CreateClient("TestMs");
                client.Timeout = TimeSpan.FromSeconds(TimeoutSeconds);
                var forwardBody = new { url = TargetGatewayUrl, data = envelope };
                var resp = await client.PostAsJsonAsync($"{TestMsBaseUrl.TrimEnd('/')}/index/index/forwardYb", forwardBody, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    result = new YbCallResult(msgId, false, false, "-1", $"HTTP {(int)resp.StatusCode}", raw, null);
                }
                else
                {
                    using var doc = JsonDocument.Parse(raw);
                    var dataEl = doc.RootElement.TryGetProperty("data", out var d) ? d : doc.RootElement;
                    var infcode = dataEl.TryGetProperty("infcode", out var ic) ? ic.ToString() : "-1";
                    var errMsg = dataEl.TryGetProperty("err_msg", out var em) ? em.GetString() : null;
                    JsonElement? output = dataEl.TryGetProperty("output", out var outEl) ? outEl.Clone() : null;
                    result = new YbCallResult(msgId, infcode == "0", false, infcode, errMsg, raw, output);
                }
            }
            catch (TaskCanceledException)
            {
                result = new YbCallResult(msgId, false, true, "TIMEOUT", $"TestMS 网关超时（>{TimeoutSeconds}s）", "{\"error\":\"TIMEOUT\"}", null);
            }
            catch (Exception ex)
            {
                result = new YbCallResult(msgId, false, false, "-1", ex.Message, JsonSerializer.Serialize(new { error = ex.Message }), null);
            }
        }

        // 2. 响应先行落库（独立短事务，防后续业务崩溃丢失 setl_id）
        await using (var conn = await dbFactory.OpenConnectionAsync(ct))
        {
            var status = result.IsTimeout ? "TIMEOUT" : (result.Success ? "SUCCESS" : "FAILED");
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE int_yb_transaction_log
                SET response_payload = CAST(@Resp AS jsonb),
                    status = @Status,
                    error_message = @Err
                WHERE msgid = @MsgId;
                """, new { Resp = result.ResponseJson, Status = status, Err = result.ErrMsg, MsgId = msgId }, cancellationToken: ct));
        }

        return result;
    }

    private static YbCallResult SimulateMockResponse(string infno, string msgId, object inputPayload)
    {
        var nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        object outputObj = infno switch
        {
            "9001" => new { signinoutb = new { sign_no = $"MOCKSIGN{DateTime.Now:yyyyMMddHHmmss}", sign_time = nowStr } },
            "9002" => new { result = new { sign_time = nowStr } },
            "1101" => BuildMock1101Output(inputPayload),
            "2001" => new
            {
                trtinfo = new[]
                {
                    new
                    {
                        psn_no = $"PSN{DateTime.Now:HHmmss}",
                        trt_chk_type = "01",
                        fund_pay_type = "310100",
                        trt_enjymnt_flag = "1",
                        begndate = "2020-01-01",
                        enddate = "2099-12-31",
                        trt_chk_rslt = "待遇正常享受（Mock）"
                    }
                }
            },
            "2201" => new
            {
                data = new
                {
                    mdtrt_id = $"MDTRT2201{DateTime.Now:yyyyMMddHHmmss}{Random.Shared.Next(100, 999)}",
                    psn_no = $"PSN{DateTime.Now:HHmmss}",
                    ipt_otp_no = $"MZ{DateTime.Now:yyyyMMddHHmmss}"
                }
            },
            "2202" => new { result = new { cancel_time = nowStr, status = "CANCELLED" } },
            "2601" => new { revc_result = "SUCCESS", revc_time = nowStr },
            "5203" => new { setlinfo = new { setl_id = $"MOCKSETL{DateTime.Now:HHmmss}", setl_time = nowStr, insutype = "390", clr_type = "11", clr_optins = "150203" } },
            "3201" or "3202" => new { stmtinfo = new { stmt_rslt = "0", stmt_rslt_dscr = "对账平（Mock）" } },
            _ => new { mock = true, infno, time = nowStr }
        };

        var respObj = new { infcode = "0", inf_refmsgid = msgId, err_msg = (string?)null, output = outputObj };
        var respJson = JsonSerializer.Serialize(respObj);
        using var doc = JsonDocument.Parse(respJson);
        return new YbCallResult(msgId, true, false, "0", null, respJson, doc.RootElement.GetProperty("output").Clone());
    }

    private static object BuildMock1101Output(object inputPayload)
    {
        var certNo = "15020319850615001X";
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(inputPayload));
            if (doc.RootElement.TryGetProperty("data", out var dataEl)
                && dataEl.TryGetProperty("mdtrt_cert_no", out var cnEl))
            {
                var raw = cnEl.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw)) certNo = raw;
            }
        }
        catch
        {
            // ignore mock input parsing failure
        }

        var brdy = "1985-06-15";
        var gend = "1";
        var age = 41;
        if (certNo.Length == 18 && int.TryParse(certNo.Substring(6, 4), out var y)
            && int.TryParse(certNo.Substring(10, 2), out var m)
            && int.TryParse(certNo.Substring(12, 2), out var d)
            && y >= 1900 && y <= DateTime.Today.Year && m is >= 1 and <= 12 && d is >= 1 and <= 31)
        {
            brdy = $"{y:D4}-{m:D2}-{d:D2}";
            age = Math.Max(0, DateTime.Today.Year - y);
            if (int.TryParse(certNo.Substring(16, 1), out var gDigit))
            {
                gend = gDigit % 2 == 0 ? "2" : "1";
            }
        }

        var psnNo = $"150203{DateTime.Now:yyMMddHHmmss}";
        return new
        {
            baseinfo = new
            {
                psn_no = psnNo,
                psn_cert_type = "01",
                certno = certNo,
                psn_name = "模拟参保人",
                gend,
                naty = "01",
                brdy,
                age = age.ToString(),
                expContent = ""
            },
            insuinfo = new object[]
            {
                new
                {
                    balc = 0.00m,
                    insutype = "510",
                    psn_type = "1101",
                    psn_insu_stas = "2",
                    psn_insu_date = "2018-01-01",
                    paus_insu_date = "2024-06-30",
                    cvlserv_flag = "0",
                    insuplc_admdvs = "150203",
                    emp_name = "包头市示例科技有限公司",
                    psn_mgtcode = "150203",
                    expContent = ""
                },
                new
                {
                    balc = 1280.50m,
                    insutype = "310",
                    psn_type = "1101",
                    psn_insu_stas = "1",
                    psn_insu_date = "2018-01-01",
                    paus_insu_date = "",
                    cvlserv_flag = "0",
                    insuplc_admdvs = "150203",
                    emp_name = "包头市示例科技有限公司",
                    psn_mgtcode = "150203",
                    expContent = ""
                },
                new
                {
                    balc = 0.00m,
                    insutype = "330",
                    psn_type = "1101",
                    psn_insu_stas = "1",
                    psn_insu_date = "2018-01-01",
                    paus_insu_date = "",
                    cvlserv_flag = "0",
                    insuplc_admdvs = "150203",
                    emp_name = "包头市示例科技有限公司",
                    psn_mgtcode = "150203",
                    expContent = ""
                }
            },
            idetinfo = Array.Empty<object>()
        };
    }
}

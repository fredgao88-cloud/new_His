using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Printing;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using NewHis.HardwareAgent;

/// <summary>
/// 新 HIS 本地硬件代理（127.0.0.1:18180）
/// - 支持医院窗口 32 位发布（dotnet publish -r win-x86）对接内蒙古医保读卡组件 HeaSecReadInfo.dll（无 PSAM 在线加密机 HSM 两步认证）与身份证读卡（Termb.dll / RdCard.dll / HeaSecReadInfo.dll）；
/// - 真实调用 Windows 原生 PrintDocument 静默直打（零浏览器弹窗，支持指定打印机、A4/A5/B5、横纵向、页边距与多份连打）；
/// - 严格执行 Origin 白名单 + 本地会话 Token + jobId 打印幂等 + 单 STA 线程串行读卡。
/// </summary>
var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, 18180);
});

var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173", "*"];

var pairingToken = Environment.GetEnvironmentVariable("NEWHIS_AGENT_TOKEN")
    ?? "newhis-local-agent-dev-token";

var cardReaderOptions = builder.Configuration.GetSection("CardReader").Get<CardReaderOptions>()
    ?? new CardReaderOptions();
var cardReader = new CardReaderService(cardReaderOptions);

var app = builder.Build();

Console.WriteLine("============================================================");
Console.WriteLine(" NewHis.HardwareAgent listening on http://127.0.0.1:18180");
Console.WriteLine($" Process Arch: {(Environment.Is64BitProcess ? "x64 (请使用 win-x86 32位发布以对接读卡DLL)" : "x86")}");
Console.WriteLine($" Default Windows Printer: {new PrinterSettings().PrinterName}");
Console.WriteLine($" CardReader Mode: {cardReaderOptions.Mode} | HeaSec: {cardReaderOptions.HeaSec.Ip}:{cardReaderOptions.HeaSec.Port}");
Console.WriteLine("============================================================");

var staQueue = new StaCardReaderQueue();
var completedPrintJobs = new ConcurrentDictionary<string, object>();

// Origin 白名单 + 本地配对 Token 鉴权中间件
app.Use(async (ctx, next) =>
{
    var origin = ctx.Request.Headers.Origin.FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(origin))
    {
        var allowAny = allowedOrigins.Contains("*", StringComparer.Ordinal);
        if (!allowAny && !allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new { code = "ORIGIN_FORBIDDEN", detail = $"Origin '{origin}' 不在白名单内。" });
            return;
        }
        ctx.Response.Headers.AccessControlAllowOrigin = origin;
        ctx.Response.Headers.AccessControlAllowHeaders = "Content-Type, X-Agent-Token";
        ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
    }

    if (HttpMethods.IsOptions(ctx.Request.Method))
    {
        ctx.Response.StatusCode = 204;
        return;
    }

    if (ctx.Request.Path != "/status" && ctx.Request.Path != "/printers")
    {
        var token = ctx.Request.Headers["X-Agent-Token"].FirstOrDefault() ?? ctx.Request.Query["token"].FirstOrDefault();
        if (!string.Equals(token, pairingToken, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { code = "AGENT_TOKEN_INVALID", detail = "本地硬件代理会话 Token 校验失败。" });
            return;
        }
    }

    await next();
});

app.MapGet("/status", () => Results.Ok(new
{
    service = "NewHis.HardwareAgent",
    arch = Environment.Is64BitProcess ? "x64" : "x86",
    loopbackOnly = true,
    port = 18180,
    ready = true,
    allowedOrigins,
    cardReader = cardReader.GetStatusSnapshot(),
    defaultPrinter = new PrinterSettings().PrinterName,
    timestamp = DateTimeOffset.Now
}));

app.MapGet("/printers", () =>
{
    var defaultPrinter = new PrinterSettings().PrinterName;
    var list = new List<string>();
    foreach (string name in PrinterSettings.InstalledPrinters)
    {
        list.Add(name);
    }
    return Results.Ok(new { defaultPrinter, printers = list });
});

app.MapPost("/command", async (AgentCommandRequest req) =>
{
    var action = (req.Action ?? req.CommandType ?? "").Trim().ToUpperInvariant();
    return action switch
    {
        "READ_ID_CARD" or "READ_YB_CARD" => Results.Ok(await staQueue.ExecuteAsync(() =>
        {
            using var mutex = new Mutex(false, @"Global\NewHis_CardReader_Lock");
            if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
            {
                return (object)new { ok = false, success = false, code = "CARD_READER_BUSY", detail = "读卡器正忙，请稍后重试。", action, requestId = req.RequestId, patientId = req.PatientId };
            }
            try
            {
                var result = action == "READ_YB_CARD"
                    ? cardReader.ReadYbCard(req.RequestId, req.PatientId)
                    : cardReader.ReadIdCard(req.RequestId, req.PatientId);
                return result.ToResponsePayload();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        })),
        "PRINT_DIRECT" or "PRINT_RECEIPT" or "PRINT_INVOICE" or "PRINT_BARCODE" or "PRINT_WRISTBAND"
            => Results.Ok(HandleDirectWindowsPrint(req, completedPrintJobs)),
        _ => Results.BadRequest(new { ok = false, success = false, code = "UNKNOWN_ACTION", detail = $"不支持的硬件指令：{action}" })
    };
});

app.Run();

static object HandleDirectWindowsPrint(AgentCommandRequest req, ConcurrentDictionary<string, object> cache)
{
    var jobId = string.IsNullOrWhiteSpace(req.JobId) ? Guid.NewGuid().ToString("D") : req.JobId;
    if (cache.TryGetValue(jobId, out var existing))
    {
        return existing;
    }

    var targetPrinter = string.IsNullOrWhiteSpace(req.PrinterName)
        ? new PrinterSettings().PrinterName
        : req.PrinterName.Trim();

    var title = req.Title ?? "新 HIS 临床单据";
    var paperSizeName = (req.PaperSize ?? "A4").ToUpperInvariant();
    var landscape = string.Equals(req.Orientation, "landscape", StringComparison.OrdinalIgnoreCase);
    var marginMm = req.MarginMm ?? 12;
    var copies = (short)Math.Clamp(req.Copies ?? 1, 1, 5);
    var fontSize = Math.Clamp(req.FontSizePx ?? 11, 8, 20);
    var plainLines = ExtractLinesFromHtml(req.Html ?? title);

    using var pd = new PrintDocument();
    pd.DocumentName = title;
    pd.PrintController = new StandardPrintController(); // 静默打印，完全不弹“正在打印”进度框
    pd.PrinterSettings.PrinterName = targetPrinter;
    pd.PrinterSettings.Copies = copies;
    pd.DefaultPageSettings.Landscape = landscape;

    if (!pd.PrinterSettings.IsValid)
    {
        return new { ok = false, success = false, code = "PRINTER_NOT_FOUND", detail = $"未找到 Windows 打印机：{targetPrinter}" };
    }

    // 匹配纸张大小（A4 / A5 / B5）
    foreach (PaperSize ps in pd.PrinterSettings.PaperSizes)
    {
        if (ps.PaperName.Contains(paperSizeName, StringComparison.OrdinalIgnoreCase))
        {
            pd.DefaultPageSettings.PaperSize = ps;
            break;
        }
    }

    // 毫米转 1/100 英寸 (1 inch = 25.4 mm)
    var marginHundredths = (int)Math.Round(marginMm / 25.4 * 100.0);
    pd.DefaultPageSettings.Margins = new Margins(marginHundredths, marginHundredths, marginHundredths, marginHundredths);

    var lineIndex = 0;
    pd.PrintPage += (_, e) =>
    {
        if (e.Graphics is null) return;
        using var titleFont = new Font("Microsoft YaHei", fontSize + 3, FontStyle.Bold);
        using var bodyFont = new Font("Microsoft YaHei", fontSize, FontStyle.Regular);
        using var brush = new SolidBrush(Color.Black);
        using var pen = new Pen(Color.Black, 1.2f);

        float x = e.MarginBounds.Left;
        float y = e.MarginBounds.Top;
        float maxWidth = e.MarginBounds.Width;

        if (lineIndex == 0)
        {
            var titleSize = e.Graphics.MeasureString(title, titleFont, (int)maxWidth);
            e.Graphics.DrawString(title, titleFont, brush, new RectangleF(x, y, maxWidth, titleSize.Height + 6));
            y += titleSize.Height + 8;
            e.Graphics.DrawLine(pen, x, y, x + maxWidth, y);
            y += 10;
        }

        while (lineIndex < plainLines.Count)
        {
            var line = plainLines[lineIndex];
            var rect = new RectangleF(x, y, maxWidth, 200);
            var measured = e.Graphics.MeasureString(line, bodyFont, (int)maxWidth);
            if (y + measured.Height > e.MarginBounds.Bottom)
            {
                e.HasMorePages = true;
                return;
            }
            e.Graphics.DrawString(line, bodyFont, brush, rect);
            y += measured.Height + 4;
            lineIndex++;
        }

        e.HasMorePages = false;
    };

    pd.Print();

    var res = new
    {
        ok = true,
        success = true,
        action = req.Action ?? req.CommandType,
        jobId,
        printer = targetPrinter,
        paperSize = paperSizeName,
        orientation = landscape ? "landscape" : "portrait",
        copies,
        printedAt = DateTimeOffset.Now,
        replayed = false
    };
    cache.TryAdd(jobId, new
    {
        ok = true,
        success = true,
        action = req.Action ?? req.CommandType,
        jobId,
        printer = targetPrinter,
        paperSize = paperSizeName,
        orientation = landscape ? "landscape" : "portrait",
        copies,
        printedAt = DateTimeOffset.Now,
        replayed = true
    });
    return res;
}

static List<string> ExtractLinesFromHtml(string html)
{
    var withBreaks = Regex.Replace(html, @"<(br|/p|/div|/tr|/h1|/h2|/h3)[^>]*>", "\n", RegexOptions.IgnoreCase);
    withBreaks = Regex.Replace(withBreaks, @"</(td|th)>", "    ", RegexOptions.IgnoreCase);
    var stripped = Regex.Replace(withBreaks, @"<[^>]+>", "");
    var decoded = WebUtility.HtmlDecode(stripped);
    return decoded
        .Split('\n')
        .Select(l => Regex.Replace(l, @"\s{2,}", "  ").Trim())
        .Where(l => !string.IsNullOrWhiteSpace(l))
        .ToList();
}

sealed record AgentCommandRequest(
    string? Action,
    string? CommandType,
    string? RequestId,
    long? PatientId,
    string? JobId,
    string? Template,
    string? PrinterName,
    string? Title,
    string? PaperSize,
    string? Orientation,
    int? MarginMm,
    int? Copies,
    int? FontSizePx,
    string? Html,
    JsonElement? Data);

sealed class StaCardReaderQueue
{
    private readonly BlockingCollection<Action> _queue = new();

    public StaCardReaderQueue()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        })
        {
            IsBackground = true,
            Name = "HardwareAgent-STA"
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }
        thread.Start();
    }

    public Task<T> ExecuteAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }
}

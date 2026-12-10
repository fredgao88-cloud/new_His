using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NewHis.HardwareAgent;

public sealed class CardReaderOptions
{
    public string Mode { get; set; } = "Auto";
    public bool MockFallback { get; set; } = false;
    public string DllSearchDir { get; set; } = "";
    public HeaSecOptions HeaSec { get; set; } = new();
    public string SsCardDll { get; set; } = "SSCardDriver.dll";
    public int SsCardType { get; set; } = 3;
    public string TermbDll { get; set; } = "Termb.dll";
    public int TermbPort { get; set; } = 1001;
    public string RdCardDll { get; set; } = "RdCard.dll";
}

public sealed class HeaSecOptions
{
    public bool Enabled { get; set; } = true;
    public string DllName { get; set; } = "HeaSecReadInfo.dll";
    public string Ip { get; set; } = "tyjk.nm.hsip.gov.cn";
    public string Port { get; set; } = "8090";
    public string Timeout { get; set; } = "60";
    public string LogPath { get; set; } = "C:/neu_log/";
    public string Url { get; set; } = "/uif-hsaf-med-api/api/medical/service";
    public int CardType { get; set; } = 3;
}

public sealed record CardReadResult(
    bool Ok,
    string Code,
    string Detail,
    string Action,
    string Driver,
    bool Simulated,
    string? RequestId,
    long? PatientId,
    string? MdtrtCertType,
    string? MdtrtCertNo,
    string? IdCardNo,
    string? CardNo,
    string? CardSn,
    string? Name,
    string? AreaCode,
    string? Raw)
{
    public object ToResponsePayload() => new
    {
        ok = Ok,
        success = Ok,
        code = Code,
        detail = Detail,
        action = Action,
        driver = Driver,
        simulated = Simulated,
        requestId = RequestId,
        patientId = PatientId,
        mdtrtCertType = MdtrtCertType,
        mdtrtCertNo = MdtrtCertNo,
        idCardNo = IdCardNo,
        cardNo = CardNo,
        cardSn = CardSn,
        name = Name,
        areaCode = AreaCode,
        raw = Raw,
        data = Ok
            ? new
            {
                mdtrtCertType = MdtrtCertType,
                mdtrtCertNo = MdtrtCertNo,
                idCardNo = IdCardNo,
                cardNo = CardNo,
                cardSn = CardSn,
                name = Name,
                areaCode = AreaCode,
                raw = Raw
            }
            : null
    };
}

public sealed class CardReaderService
{
    private readonly CardReaderOptions _options;
    private readonly string _baseDir;
    private readonly Encoding _gbk;
    private bool _heaSecInitialized;
    private IntPtr _heaSecHandle;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    // HeaSecReadInfo.dll (__stdcall)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HeaSecInitDelegate(byte[] pInJson, byte[] pOutMsg);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HeaSecReadCardBasDelegate(int iType, byte[] pOutInfo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HeaSecReadSfzDelegate(int iType, byte[] pOutInfo, byte[] pOutMsg);

    // SSCardDriver.dll (__stdcall)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SsCardReadBasDelegate(int iType, byte[] pOutInfo);

    // Termb.dll (__stdcall)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TermbInitCommDelegate(int iPort);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TermbNoArgDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TermbReadContentDelegate(int iActive);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TermbGetStrDelegate(byte[] strTmp, ref int strLen);

    // RdCard.dll (__stdcall)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RdUCommand1Delegate(ref byte pCmd, ref int para0, ref int para1, ref int para2);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RdGetInfoDelegate(byte[] buf, int len);

    public CardReaderService(CardReaderOptions options)
    {
        _options = options;
        _baseDir = AppContext.BaseDirectory;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _gbk = Encoding.GetEncoding("GBK");

        var searchDir = ResolveSearchDir();
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(searchDir))
        {
            SetDllDirectory(searchDir);
        }
    }

    private string ResolveSearchDir()
    {
        if (!string.IsNullOrWhiteSpace(_options.DllSearchDir) && Directory.Exists(_options.DllSearchDir))
        {
            return _options.DllSearchDir;
        }
        return _baseDir;
    }

    private string? ResolveDllPath(string dllName)
    {
        if (string.IsNullOrWhiteSpace(dllName)) return null;
        if (Path.IsPathRooted(dllName) && File.Exists(dllName)) return dllName;

        var searchDir = ResolveSearchDir();
        var inSearch = Path.Combine(searchDir, dllName);
        if (File.Exists(inSearch)) return inSearch;

        var inBase = Path.Combine(_baseDir, dllName);
        if (File.Exists(inBase)) return inBase;

        var sysWow64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", dllName);
        if (File.Exists(sysWow64)) return sysWow64;

        var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), dllName);
        if (File.Exists(sys32)) return sys32;

        return null;
    }

    public object GetStatusSnapshot()
    {
        var heaSecPath = ResolveDllPath(_options.HeaSec.DllName);
        var ssCardPath = ResolveDllPath(_options.SsCardDll);
        var termbPath = ResolveDllPath(_options.TermbDll);
        var rdCardPath = ResolveDllPath(_options.RdCardDll);

        return new
        {
            mode = _options.Mode,
            mockFallback = _options.MockFallback,
            baseDir = _baseDir,
            dllSearchDir = ResolveSearchDir(),
            heaSecEnabled = _options.HeaSec.Enabled,
            heaSecDll = _options.HeaSec.DllName,
            heaSecDllFound = heaSecPath is not null,
            heaSecDllPath = heaSecPath,
            heaSecEndpoint = $"{_options.HeaSec.Ip}:{_options.HeaSec.Port}{_options.HeaSec.Url}",
            heaSecCardType = _options.HeaSec.CardType,
            ssCardDll = _options.SsCardDll,
            ssCardDllFound = ssCardPath is not null,
            ssCardType = _options.SsCardType,
            termbDll = _options.TermbDll,
            termbDllFound = termbPath is not null,
            termbPort = _options.TermbPort,
            rdCardDll = _options.RdCardDll,
            rdCardDllFound = rdCardPath is not null
        };
    }

    public CardReadResult ReadYbCard(string? requestId, long? patientId)
    {
        if (string.Equals(_options.Mode, "Mock", StringComparison.OrdinalIgnoreCase))
        {
            return BuildMockResult("READ_YB_CARD", requestId, patientId);
        }

        // 1. 优先走内蒙古医保在线加密机组件 HeaSecReadInfo.dll（无 PSAM 卡 HSM 两步认证）
        if (_options.HeaSec.Enabled)
        {
            var heaSecPath = ResolveDllPath(_options.HeaSec.DllName);
            if (heaSecPath is not null)
            {
                var heaRes = ReadYbViaHeaSec(heaSecPath, requestId, patientId);
                if (heaRes.Ok || !string.Equals(_options.Mode, "Auto", StringComparison.OrdinalIgnoreCase))
                {
                    return heaRes;
                }
                // 如果 HeaSecReadInfo 存在但失败，直接返回真实错误（除非开启 MockFallback）
                return _options.MockFallback ? BuildMockResult("READ_YB_CARD", requestId, patientId) : heaRes;
            }
        }

        // 2. 备选：直接调用 SSCardDriver.dll（仅适用于读卡器内置 PSAM 卡的终端）
        var ssPath = ResolveDllPath(_options.SsCardDll);
        if (ssPath is not null)
        {
            var ssRes = ReadYbViaSsCardDriver(ssPath, requestId, patientId);
            if (ssRes.Ok) return ssRes;
            return _options.MockFallback ? BuildMockResult("READ_YB_CARD", requestId, patientId) : ssRes;
        }

        if (_options.MockFallback)
        {
            return BuildMockResult("READ_YB_CARD", requestId, patientId);
        }

        return Fail("SSCARD_DLL_NOT_FOUND",
            $"未找到医保读卡驱动：请将旧 HIS 目录中的 {_options.HeaSec.DllName}（及依赖的 SSCardDriver.dll、Eapagent.dll、SiCard.dll）复制到 {_baseDir}",
            "READ_YB_CARD", _options.HeaSec.DllName, requestId, patientId, null);
    }

    public CardReadResult ReadIdCard(string? requestId, long? patientId)
    {
        if (string.Equals(_options.Mode, "Mock", StringComparison.OrdinalIgnoreCase))
        {
            return BuildMockResult("READ_ID_CARD", requestId, patientId);
        }

        var errors = new List<string>();

        // 1. 优先尝试 Termb.dll（新中新 F200 标准身份证读卡器驱动）
        var termbPath = ResolveDllPath(_options.TermbDll);
        if (termbPath is not null)
        {
            var res = ReadIdViaTermb(termbPath, requestId, patientId);
            if (res.Ok) return res;
            errors.Add($"Termb.dll: {res.Detail}");
        }

        // 2. 尝试 RdCard.dll（旧 HIS 目录自带的神思/通用身份证读卡器驱动）
        var rdPath = ResolveDllPath(_options.RdCardDll);
        if (rdPath is not null)
        {
            var res = ReadIdViaRdCard(rdPath, requestId, patientId);
            if (res.Ok) return res;
            errors.Add($"RdCard.dll: {res.Detail}");
        }

        // 3. 尝试 HeaSecReadInfo.dll -> ReadSFZ（内蒙古医保统一身份证接口）
        if (_options.HeaSec.Enabled)
        {
            var heaSecPath = ResolveDllPath(_options.HeaSec.DllName);
            if (heaSecPath is not null)
            {
                var res = ReadIdViaHeaSec(heaSecPath, requestId, patientId);
                if (res.Ok) return res;
                errors.Add($"HeaSecReadInfo.dll: {res.Detail}");
            }
        }

        if (_options.MockFallback)
        {
            return BuildMockResult("READ_ID_CARD", requestId, patientId);
        }

        if (errors.Count == 0)
        {
            return Fail("IDCARD_DLL_NOT_FOUND",
                $"未找到身份证读卡驱动（Termb.dll / RdCard.dll / HeaSecReadInfo.dll），请将新中新 F200 32 位驱动或旧 HIS 读卡 DLL 复制到 {_baseDir}",
                "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
        }

        return Fail("IDCARD_READ_FAILED", string.Join("；", errors), "READ_ID_CARD", "Auto", requestId, patientId, null);
    }

    private (bool Ok, string Detail, IntPtr Handle) EnsureHeaSecInitialized(string dllPath)
    {
        var dir = Path.GetDirectoryName(dllPath);
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(dir))
        {
            SetDllDirectory(dir);
        }

        if (_heaSecHandle == IntPtr.Zero)
        {
            if (!NativeLibrary.TryLoad(dllPath, out _heaSecHandle))
            {
                return (false, $"加载 {Path.GetFileName(dllPath)} 失败（请确认已使用 32 位 win-x86 代理，且同目录存在 SSCardDriver.dll、Eapagent.dll、SiCard.dll、MFC42.DLL）", IntPtr.Zero);
            }
        }

        if (_heaSecInitialized)
        {
            return (true, "OK", _heaSecHandle);
        }

        if (!NativeLibrary.TryGetExport(_heaSecHandle, "Init", out var initPtr))
        {
            return (false, "HeaSecReadInfo.dll 缺少导出函数 Init", _heaSecHandle);
        }

        // 确保日志目录存在，否则 HeaSecReadInfo.dll 会报“初始化日志路径错误”
        var logPath = string.IsNullOrWhiteSpace(_options.HeaSec.LogPath) ? "C:/neu_log/" : _options.HeaSec.LogPath;
        try
        {
            Directory.CreateDirectory(logPath);
        }
        catch
        {
            logPath = Path.Combine(_baseDir, "logs") + "/";
            Directory.CreateDirectory(logPath);
        }

        var initPayload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["IP"] = _options.HeaSec.Ip,
            ["PORT"] = _options.HeaSec.Port,
            ["TIMEOUT"] = _options.HeaSec.Timeout,
            ["LOG_PATH"] = logPath.Replace('\\', '/'),
            ["URL"] = _options.HeaSec.Url
        });

        var initFn = Marshal.GetDelegateForFunctionPointer<HeaSecInitDelegate>(initPtr);
        var inBytes = ToNullTerminatedGbk(initPayload);
        var outBytes = new byte[4096];
        var ret = initFn(inBytes, outBytes);
        var outText = DecodeGbkCString(outBytes);

        if (ret != 0)
        {
            return (false, $"HeaSecReadInfo.dll 初始化失败（返回码 {ret}）：{outText}", _heaSecHandle);
        }

        _heaSecInitialized = true;
        return (true, outText, _heaSecHandle);
    }

    private CardReadResult ReadYbViaHeaSec(string dllPath, string? requestId, long? patientId)
    {
        try
        {
            var init = EnsureHeaSecInitialized(dllPath);
            if (!init.Ok)
            {
                return Fail("HEASEC_INIT_FAILED", init.Detail, "READ_YB_CARD", _options.HeaSec.DllName, requestId, patientId, init.Detail);
            }

            if (!NativeLibrary.TryGetExport(init.Handle, "ReadCardBas", out var readPtr))
            {
                return Fail("HEASEC_EXPORT_MISSING", "HeaSecReadInfo.dll 缺少导出函数 ReadCardBas", "READ_YB_CARD", _options.HeaSec.DllName, requestId, patientId, null);
            }

            var readFn = Marshal.GetDelegateForFunctionPointer<HeaSecReadCardBasDelegate>(readPtr);
            var outBuf = new byte[4096];
            var ret = readFn(_options.HeaSec.CardType, outBuf);
            var raw = DecodeGbkCString(outBuf);

            if (ret != 0)
            {
                return Fail("SSCARD_READ_FAILED", $"社保卡读卡失败（返回码 {ret}）：{raw}", "READ_YB_CARD", _options.HeaSec.DllName, requestId, patientId, raw);
            }

            return ParseSsCardOutput(raw, _options.HeaSec.DllName, requestId, patientId);
        }
        catch (Exception ex)
        {
            return Fail("HEASEC_EXCEPTION", $"调用 HeaSecReadInfo.dll 异常：{ex.Message}", "READ_YB_CARD", _options.HeaSec.DllName, requestId, patientId, ex.ToString());
        }
    }

    private CardReadResult ReadYbViaSsCardDriver(string dllPath, string? requestId, long? patientId)
    {
        try
        {
            if (!NativeLibrary.TryLoad(dllPath, out var handle))
            {
                return Fail("SSCARD_LOAD_FAILED", $"加载 {dllPath} 失败", "READ_YB_CARD", _options.SsCardDll, requestId, patientId, null);
            }
            if (!NativeLibrary.TryGetExport(handle, "iReadCardBas", out var ptr))
            {
                return Fail("SSCARD_EXPORT_MISSING", "SSCardDriver.dll 缺少导出函数 iReadCardBas", "READ_YB_CARD", _options.SsCardDll, requestId, patientId, null);
            }

            var fn = Marshal.GetDelegateForFunctionPointer<SsCardReadBasDelegate>(ptr);
            var outBuf = new byte[4096];
            var ret = fn(_options.SsCardType, outBuf);
            var raw = DecodeGbkCString(outBuf);

            if (ret != 0)
            {
                return Fail("SSCARD_READ_FAILED", $"社保卡读卡失败（返回码 {ret}）：{raw}", "READ_YB_CARD", _options.SsCardDll, requestId, patientId, raw);
            }

            return ParseSsCardOutput(raw, _options.SsCardDll, requestId, patientId);
        }
        catch (Exception ex)
        {
            return Fail("SSCARD_EXCEPTION", $"调用 SSCardDriver.dll 异常：{ex.Message}", "READ_YB_CARD", _options.SsCardDll, requestId, patientId, ex.ToString());
        }
    }

    private CardReadResult ReadIdViaHeaSec(string dllPath, string? requestId, long? patientId)
    {
        try
        {
            var init = EnsureHeaSecInitialized(dllPath);
            if (!init.Ok)
            {
                return Fail("HEASEC_INIT_FAILED", init.Detail, "READ_ID_CARD", _options.HeaSec.DllName, requestId, patientId, init.Detail);
            }

            if (!NativeLibrary.TryGetExport(init.Handle, "ReadSFZ", out var readPtr))
            {
                return Fail("HEASEC_EXPORT_MISSING", "HeaSecReadInfo.dll 缺少导出函数 ReadSFZ", "READ_ID_CARD", _options.HeaSec.DllName, requestId, patientId, null);
            }

            var readFn = Marshal.GetDelegateForFunctionPointer<HeaSecReadSfzDelegate>(readPtr);
            var outInfo = new byte[4096];
            var outMsg = new byte[4096];
            var ret = readFn(_options.HeaSec.CardType, outInfo, outMsg);
            var rawInfo = DecodeGbkCString(outInfo);
            var rawMsg = DecodeGbkCString(outMsg);

            if (ret != 0)
            {
                var err = !string.IsNullOrWhiteSpace(rawMsg) ? rawMsg : rawInfo;
                return Fail("IDCARD_READ_FAILED", $"身份证读卡失败（返回码 {ret}）：{err}", "READ_ID_CARD", _options.HeaSec.DllName, requestId, patientId, err);
            }

            return ParseIdCardPipeOutput(rawInfo, _options.HeaSec.DllName, requestId, patientId);
        }
        catch (Exception ex)
        {
            return Fail("HEASEC_SFZ_EXCEPTION", $"调用 ReadSFZ 异常：{ex.Message}", "READ_ID_CARD", _options.HeaSec.DllName, requestId, patientId, ex.ToString());
        }
    }

    private CardReadResult ReadIdViaTermb(string dllPath, string? requestId, long? patientId)
    {
        try
        {
            if (!NativeLibrary.TryLoad(dllPath, out var handle))
            {
                return Fail("TERMB_LOAD_FAILED", $"加载 {dllPath} 失败", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
            }

            // 兼容两种常见导出风格：CVR_InitComm / InitComm
            if (NativeLibrary.TryGetExport(handle, "CVR_InitComm", out var cvrInitPtr)
                && NativeLibrary.TryGetExport(handle, "CVR_Authenticate", out var cvrAuthPtr)
                && NativeLibrary.TryGetExport(handle, "CVR_Read_Content", out var cvrReadPtr)
                && NativeLibrary.TryGetExport(handle, "CVR_CloseComm", out var cvrClosePtr))
            {
                var initFn = Marshal.GetDelegateForFunctionPointer<TermbInitCommDelegate>(cvrInitPtr);
                var authFn = Marshal.GetDelegateForFunctionPointer<TermbNoArgDelegate>(cvrAuthPtr);
                var readFn = Marshal.GetDelegateForFunctionPointer<TermbReadContentDelegate>(cvrReadPtr);
                var closeFn = Marshal.GetDelegateForFunctionPointer<TermbNoArgDelegate>(cvrClosePtr);

                if (initFn(_options.TermbPort) != 1)
                {
                    return Fail("TERMB_INIT_FAILED", $"连接身份证读卡器失败（端口 {_options.TermbPort}）", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                }

                try
                {
                    if (authFn() != 1)
                    {
                        return Fail("TERMB_AUTH_FAILED", "未检测到身份证，请将身份证平放在新中新 F200 感应区重试", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }

                    if (readFn(4) != 1)
                    {
                        return Fail("TERMB_READ_FAILED", "读取身份证信息失败", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }

                    string? name = null;
                    string? idNo = null;
                    if (NativeLibrary.TryGetExport(handle, "GetPeopleName", out var namePtr))
                    {
                        var fn = Marshal.GetDelegateForFunctionPointer<TermbGetStrDelegate>(namePtr);
                        var buf = new byte[128];
                        int len = buf.Length;
                        fn(buf, ref len);
                        name = DecodeGbkCString(buf).Trim();
                    }
                    if (NativeLibrary.TryGetExport(handle, "GetPeopleIDCode", out var idPtr))
                    {
                        var fn = Marshal.GetDelegateForFunctionPointer<TermbGetStrDelegate>(idPtr);
                        var buf = new byte[128];
                        int len = buf.Length;
                        fn(buf, ref len);
                        idNo = DecodeGbkCString(buf).Trim();
                    }

                    if (string.IsNullOrWhiteSpace(idNo))
                    {
                        (name, idNo) = TryReadWzTxt(Path.GetDirectoryName(dllPath) ?? _baseDir);
                    }

                    if (string.IsNullOrWhiteSpace(idNo))
                    {
                        return Fail("TERMB_PARSE_FAILED", "已读卡但未解析到身份证号", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }

                    return new CardReadResult(true, "OK", "身份证读卡成功", "READ_ID_CARD", _options.TermbDll, false,
                        requestId, patientId, "02", idNo, idNo, null, "", name, idNo.Length >= 6 ? idNo[..6] : null, $"{name}|{idNo}");
                }
                finally
                {
                    closeFn();
                }
            }

            // 标准 Termb.dll（新中新/精伦/神思通用：InitComm + Authenticate + Read_Content + wz.txt）
            if (NativeLibrary.TryGetExport(handle, "InitComm", out var stdInitPtr)
                && NativeLibrary.TryGetExport(handle, "Authenticate", out var stdAuthPtr)
                && NativeLibrary.TryGetExport(handle, "Read_Content", out var stdReadPtr)
                && NativeLibrary.TryGetExport(handle, "CloseComm", out var stdClosePtr))
            {
                var initFn = Marshal.GetDelegateForFunctionPointer<TermbInitCommDelegate>(stdInitPtr);
                var authFn = Marshal.GetDelegateForFunctionPointer<TermbNoArgDelegate>(stdAuthPtr);
                var readFn = Marshal.GetDelegateForFunctionPointer<TermbReadContentDelegate>(stdReadPtr);
                var closeFn = Marshal.GetDelegateForFunctionPointer<TermbNoArgDelegate>(stdClosePtr);

                if (initFn(_options.TermbPort) != 1)
                {
                    return Fail("TERMB_INIT_FAILED", $"连接身份证读卡器失败（端口 {_options.TermbPort}）", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                }

                try
                {
                    if (authFn() != 1)
                    {
                        return Fail("TERMB_AUTH_FAILED", "未检测到身份证，请将身份证平放在感应区重试", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }
                    if (readFn(4) != 1 && readFn(1) != 1)
                    {
                        return Fail("TERMB_READ_FAILED", "读取身份证内容失败", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }

                    var (name, idNo) = TryReadWzTxt(Environment.CurrentDirectory);
                    if (string.IsNullOrWhiteSpace(idNo))
                    {
                        (name, idNo) = TryReadWzTxt(_baseDir);
                    }
                    if (string.IsNullOrWhiteSpace(idNo))
                    {
                        return Fail("TERMB_PARSE_FAILED", "读卡成功但未找到 wz.txt 身份证数据", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
                    }

                    return new CardReadResult(true, "OK", "身份证读卡成功", "READ_ID_CARD", _options.TermbDll, false,
                        requestId, patientId, "02", idNo, idNo, null, "", name, idNo.Length >= 6 ? idNo[..6] : null, $"{name}|{idNo}");
                }
                finally
                {
                    closeFn();
                }
            }

            return Fail("TERMB_EXPORT_MISSING", "Termb.dll 缺少 InitComm/CVR_InitComm 导出函数", "READ_ID_CARD", _options.TermbDll, requestId, patientId, null);
        }
        catch (Exception ex)
        {
            return Fail("TERMB_EXCEPTION", $"调用 Termb.dll 异常：{ex.Message}", "READ_ID_CARD", _options.TermbDll, requestId, patientId, ex.ToString());
        }
    }

    private CardReadResult ReadIdViaRdCard(string dllPath, string? requestId, long? patientId)
    {
        try
        {
            if (!NativeLibrary.TryLoad(dllPath, out var handle))
            {
                return Fail("RDCARD_LOAD_FAILED", $"加载 {dllPath} 失败", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, null);
            }

            if (!NativeLibrary.TryGetExport(handle, "UCommand1", out var ucmdPtr))
            {
                return Fail("RDCARD_EXPORT_MISSING", "RdCard.dll 缺少导出函数 UCommand1", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, null);
            }

            var ucmd = Marshal.GetDelegateForFunctionPointer<RdUCommand1Delegate>(ucmdPtr);
            byte cmd = 0x41; // 初始化端口
            int p0 = 0, p1 = 8811, p2 = 9986;
            var r = ucmd(ref cmd, ref p0, ref p1, ref p2);
            if (r != 62171 && r != 62172 && r != 1)
            {
                return Fail("RDCARD_INIT_FAILED", $"RdCard.dll 初始化失败（返回码 {r}）", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, null);
            }

            try
            {
                cmd = 0x43; // 验证卡
                ucmd(ref cmd, ref p0, ref p1, ref p2);
                cmd = 0x44; // 读基本信息
                r = ucmd(ref cmd, ref p0, ref p1, ref p2);
                if (r != 62171 && r != 62172 && r != 1)
                {
                    return Fail("RDCARD_READ_FAILED", $"未检测到身份证或读卡失败（返回码 {r}）", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, null);
                }

                string? name = null;
                string? idNo = null;
                if (NativeLibrary.TryGetExport(handle, "GetName", out var namePtr))
                {
                    var fn = Marshal.GetDelegateForFunctionPointer<RdGetInfoDelegate>(namePtr);
                    var buf = new byte[128];
                    fn(buf, buf.Length);
                    name = DecodeGbkCString(buf).Trim();
                }
                if (NativeLibrary.TryGetExport(handle, "GetIDNum", out var idPtr))
                {
                    var fn = Marshal.GetDelegateForFunctionPointer<RdGetInfoDelegate>(idPtr);
                    var buf = new byte[128];
                    fn(buf, buf.Length);
                    idNo = DecodeGbkCString(buf).Trim();
                }

                if (string.IsNullOrWhiteSpace(idNo))
                {
                    return Fail("RDCARD_PARSE_FAILED", "RdCard.dll 未返回身份证号", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, null);
                }

                return new CardReadResult(true, "OK", "身份证读卡成功", "READ_ID_CARD", _options.RdCardDll, false,
                    requestId, patientId, "02", idNo, idNo, null, "", name, idNo.Length >= 6 ? idNo[..6] : null, $"{name}|{idNo}");
            }
            finally
            {
                cmd = 0x42; // 关闭端口
                ucmd(ref cmd, ref p0, ref p1, ref p2);
            }
        }
        catch (Exception ex)
        {
            return Fail("RDCARD_EXCEPTION", $"调用 RdCard.dll 异常：{ex.Message}", "READ_ID_CARD", _options.RdCardDll, requestId, patientId, ex.ToString());
        }
    }

    private static (string? Name, string? IdNo) TryReadWzTxt(string dir)
    {
        var path = Path.Combine(dir, "wz.txt");
        if (!File.Exists(path)) return (null, null);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 160) return (null, null);
        // 二代身份证 wz.txt 固定 256 字节 UTF-16LE：姓名[0..30], 身份证号[122..158]
        var name = Encoding.Unicode.GetString(bytes, 0, 30).Trim('\0', ' ');
        var idNo = Encoding.Unicode.GetString(bytes, 122, 36).Trim('\0', ' ');
        return (name, idNo);
    }

    private CardReadResult ParseSsCardOutput(string raw, string driver, string? requestId, long? patientId)
    {
        // 标准返回格式：发卡地区行政区划代码|社会保障号码|卡号|卡识别码|姓名|卡复位信息|规范版本|发卡日期|卡有效期|终端机编号|终端设备号|
        var sep = raw.Contains('|') ? '|' : '^';
        var parts = raw.Split(sep);

        string? areaCode = parts.Length > 0 ? parts[0].Trim() : null;
        string? idCardNo = parts.Length > 1 ? parts[1].Trim() : null;
        string? cardNo = parts.Length > 2 ? parts[2].Trim() : null;
        string? cardSn = parts.Length > 3 ? parts[3].Trim() : null;
        string? name = parts.Length > 4 ? parts[4].Trim() : null;

        if (string.IsNullOrWhiteSpace(idCardNo))
        {
            var m = Regex.Match(raw, @"\b\d{17}[\dXx]\b");
            if (m.Success) idCardNo = m.Value;
        }

        var certNo = !string.IsNullOrWhiteSpace(idCardNo) ? idCardNo : cardNo;
        if (string.IsNullOrWhiteSpace(certNo))
        {
            return Fail("SSCARD_PARSE_FAILED", $"社保卡返回内容无法解析：{raw}", "READ_YB_CARD", driver, requestId, patientId, raw);
        }

        return new CardReadResult(
            Ok: true,
            Code: "OK",
            Detail: "社保卡读卡成功",
            Action: "READ_YB_CARD",
            Driver: driver,
            Simulated: false,
            RequestId: requestId,
            PatientId: patientId,
            MdtrtCertType: "03",
            MdtrtCertNo: certNo,
            IdCardNo: idCardNo,
            CardNo: cardNo,
            CardSn: cardSn,
            Name: name,
            AreaCode: areaCode,
            Raw: raw);
    }

    private CardReadResult ParseIdCardPipeOutput(string raw, string driver, string? requestId, long? patientId)
    {
        var sep = raw.Contains('|') ? '|' : '^';
        var parts = raw.Split(sep);
        string? name = parts.Length > 0 ? parts[0].Trim() : null;
        string? idCardNo = null;

        var m = Regex.Match(raw, @"\b\d{17}[\dXx]\b");
        if (m.Success) idCardNo = m.Value;
        else if (parts.Length > 5) idCardNo = parts[5].Trim();

        if (string.IsNullOrWhiteSpace(idCardNo))
        {
            return Fail("IDCARD_PARSE_FAILED", $"身份证返回内容无法解析：{raw}", "READ_ID_CARD", driver, requestId, patientId, raw);
        }

        return new CardReadResult(
            Ok: true,
            Code: "OK",
            Detail: "身份证读卡成功",
            Action: "READ_ID_CARD",
            Driver: driver,
            Simulated: false,
            RequestId: requestId,
            PatientId: patientId,
            MdtrtCertType: "02",
            MdtrtCertNo: idCardNo,
            IdCardNo: idCardNo,
            CardNo: null,
            CardSn: "",
            Name: name,
            AreaCode: idCardNo.Length >= 6 ? idCardNo[..6] : null,
            Raw: raw);
    }

    private static CardReadResult BuildMockResult(string action, string? requestId, long? patientId)
    {
        var isYb = action == "READ_YB_CARD";
        return new CardReadResult(
            Ok: true,
            Code: "OK",
            Detail: "模拟读卡成功",
            Action: action,
            Driver: "Mock",
            Simulated: true,
            RequestId: requestId,
            PatientId: patientId,
            MdtrtCertType: isYb ? "03" : "02",
            MdtrtCertNo: "15020319800101001X",
            IdCardNo: "15020319800101001X",
            CardNo: isYb ? "A00000001" : null,
            CardSn: isYb ? "150200D15600000500000001" : "",
            Name: "测试患者",
            AreaCode: "150200",
            Raw: "MOCK");
    }

    private static CardReadResult Fail(string code, string detail, string action, string driver, string? requestId, long? patientId, string? raw)
        => new(false, code, detail, action, driver, false, requestId, patientId, null, null, null, null, null, null, null, raw);

    private byte[] ToNullTerminatedGbk(string text)
    {
        var bytes = _gbk.GetBytes(text);
        var buf = new byte[bytes.Length + 1];
        Buffer.BlockCopy(bytes, 0, buf, 0, bytes.Length);
        return buf;
    }

    private string DecodeGbkCString(byte[] buf)
    {
        var len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return _gbk.GetString(buf, 0, len).Trim();
    }
}

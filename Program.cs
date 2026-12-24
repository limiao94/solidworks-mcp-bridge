using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

[assembly: SupportedOSPlatform("windows")]

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(consoleLogOptions =>
{
    // 关键：所有日志走 stderr，stdout 是 MCP 协议通道（每行一条 JSON-RPC 消息）
    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
});
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()      // stdio 传输：Claude Code 以子进程方式启动我们
    .WithToolsFromAssembly();        // 自动发现 [McpServerToolType] 类中的所有 [McpServerTool] 工具

// 启动后台 VBA 错误对话框 watchdog：宏运行错误弹框会自动关闭，避免阻塞自动化
VbaWatchdog.Start();

await builder.Build().RunAsync();

/// <summary>
/// SolidWorks MCP 桥 — Phase 1：运行宏 + 模型反馈的最小调试闭环。
/// </summary>
[McpServerToolType]
public static class SolidWorksTools
{
    [McpServerTool, Description("原样返回消息，用于验证 MCP 通路是否连通")]
    public static string Echo(
        [Description("要回显的消息")] string message) => message;

    [McpServerTool, Description("检测是否已有 SolidWorks 在运行，返回其版本信息")]
    public static string GetSolidWorksStatus()
    {
        try
        {
            // 早期绑定（必须）：SW 2024 跨进程后期绑定时 GetTypeInfo 返回 0x8002802B（见 README 踩坑）
            ISldWorks swApp = ComHelper.GetRunningSwApp();
            string version = swApp.RevisionNumber();
            return $"SolidWorks 正在运行，版本: {version}";
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return "未检测到运行中的 SolidWorks。请先启动 SolidWorks 再调用。";
        }
        catch (Exception ex)
        {
            return $"检查失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [McpServerTool, Description("在 SolidWorks 中运行宏文件并返回执行结果。可指定模块名/过程名（留空则 SW 自动发现入口）；若宏写了日志文件可传路径一并返回")]
    public static string RunMacro(
        [Description("宏文件完整路径（.swp/.swb/.dll）")] string path,
        [Description("模块名，留空则 SW 自动发现入口")] string moduleName = "",
        [Description("过程名，留空则 SW 自动发现入口")] string procedureName = "",
        [Description("运行选项：0=默认(执行后保持加载，推荐，后台宏必须用 0)，1=执行后卸载")] int options = 0,
        [Description("宏日志文件路径（可选），若存在则把内容附加在返回值里")] string? logFilePath = null)
    {
        try
        {
            if (!File.Exists(path))
                return $"宏文件不存在: {path}";

            // 记录运行前时间戳：运行后若日志未更新，提示可能是上次残留
            DateTime? logStampBefore = null;
            if (!string.IsNullOrEmpty(logFilePath) && File.Exists(logFilePath))
                logStampBefore = File.GetLastWriteTimeUtc(logFilePath);

            ISldWorks swApp = ComHelper.GetRunningSwApp();
            bool ok = swApp.RunMacro2(path, moduleName, procedureName, options, out int error);

            var sb = new StringBuilder();
            if (ok)
            {
                sb.AppendLine($"宏执行成功: {path}");
            }
            else
            {
                string desc = MacroErrors.Describe(error);
                sb.AppendLine($"宏执行失败。错误码 {error} = {desc}");
                string? hint = MacroErrors.Hint(error);
                if (!string.IsNullOrEmpty(hint)) sb.AppendLine($"提示: {hint}");
            }

            if (!string.IsNullOrEmpty(logFilePath))
            {
                if (File.Exists(logFilePath))
                {
                    sb.AppendLine("--- 宏日志内容 ---");
                    if (logStampBefore.HasValue && File.GetLastWriteTimeUtc(logFilePath) == logStampBefore.Value)
                        sb.AppendLine("（注意：日志文件在本次运行期间未更新，以下可能是上次残留内容）");
                    sb.Append(SafeReadText(logFilePath));
                }
                else
                {
                    sb.AppendLine($"（未找到宏日志文件: {logFilePath}）");
                }
            }
            return sb.ToString();
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return "未检测到运行中的 SolidWorks，无法运行宏。请先启动 SolidWorks。";
        }
        catch (Exception ex)
        {
            return $"运行宏失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [McpServerTool, Description("列出宏文件(.swp)中的无参过程（可作 RunMacro2 入口），返回 模块名.过程名 列表")]
    public static string GetMacroMethods(
        [Description("宏文件路径(.swp)")] string path)
    {
        try
        {
            if (!File.Exists(path))
                return $"宏文件不存在: {path}";

            ISldWorks swApp = ComHelper.GetRunningSwApp();
            // Filter=1 = swMethodsWithoutArguments（仅无参过程，可作入口）；枚举从 1 开始，用 0 会静默返回空！
            object result = swApp.GetMacroMethods(path, 1);
            if (result == null)
                return "未发现可执行的无参过程。";
            object[] methods = (object[])result;
            if (methods.Length == 0)
                return "未发现可执行的无参过程。";

            var sb = new StringBuilder();
            sb.AppendLine($"发现 {methods.Length} 个入口过程:");
            foreach (object m in methods)
                if (m != null) sb.AppendLine($"  {m}");
            sb.AppendLine("用法示例: run_macro(path=\"...\", moduleName=\"模块名\", procedureName=\"过程名\")");
            return sb.ToString();
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return "未检测到运行中的 SolidWorks，无法查询宏入口。请先启动 SolidWorks。";
        }
        catch (Exception ex)
        {
            return $"查询宏入口失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [McpServerTool, Description("查询当前 SolidWorks 激活文档信息：类型、标题、路径、特征树（含错误状态）")]
    public static string QueryModel()
    {
        try
        {
            ISldWorks swApp = ComHelper.GetRunningSwApp();
            IModelDoc2 model = (IModelDoc2)swApp.ActiveDoc;
            if (model == null)
                return "当前没有打开的文档。";

            var sb = new StringBuilder();
            string typeName = model is PartDoc ? "零件" : model is AssemblyDoc ? "装配体" : model is DrawingDoc ? "工程图" : "其他";
            sb.AppendLine($"类型: {typeName}");
            sb.AppendLine($"标题: {model.GetTitle()}");
            string path = model.GetPathName();
            sb.AppendLine($"路径: {(string.IsNullOrEmpty(path) ? "(未保存)" : path)}");
            try
            {
                var cfg = model.GetActiveConfiguration() as IConfiguration;
                sb.AppendLine($"活动配置: {(cfg is null ? "?" : cfg.Name)}");
            }
            catch { /* 工程图无配置概念，忽略 */ }

            IFeatureManager fm = model.FeatureManager;
            object featsObj = fm.GetFeatures(false);
            if (featsObj is object[] feats)
            {
                sb.AppendLine($"特征数: {feats.Length}");
                foreach (object f in feats)
                {
                    if (f is not IFeature feat) continue;
                    string name = SafeGet(() => feat.Name) ?? "?";
                    string type = SafeGet(() => feat.GetTypeName2()) ?? "?";
                    string mark = "";
                    bool warn = false;
                    int err = SafeGet(() => feat.GetErrorCode2(out warn), 0);
                    if (err != 0) mark = warn ? " [警告]" : " [错误!]";

                    sb.AppendLine($"  {name} ({type}){mark}");
                }
            }
            return sb.ToString();
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return "未检测到运行中的 SolidWorks。请先启动 SolidWorks。";
        }
        catch (Exception ex)
        {
            return $"查询模型失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [McpServerTool, Description("强制重建当前文档，并报告 What's Wrong 错误/警告特征列表（宏执行后的验证手段）")]
    public static string RebuildAndCheck()
    {
        try
        {
            ISldWorks swApp = ComHelper.GetRunningSwApp();
            IModelDoc2 model = (IModelDoc2)swApp.ActiveDoc;
            if (model == null)
                return "当前没有打开的文档。";

            var sb = new StringBuilder();
            bool rebuilt = model.ForceRebuild3(false);   // false = 顶层 + 全部子装配
            sb.AppendLine($"重建结果: {(rebuilt ? "全部特征重建成功" : "部分特征未能重建")}");

            IModelDocExtension ext = model.Extension;
            // 注意：GetWhatsWrong 的返回值表示“调用是否成功”，不是“是否有问题项”；
            // 有无问题项必须先用 GetWhatsWrongCount() 判断（与官方示例一致）。
            int issueCount = SafeGet(() => ext.GetWhatsWrongCount(), 0);
            if (issueCount <= 0)
            {
                sb.AppendLine("What's Wrong: 无错误无警告 ✅");
                return sb.ToString();
            }

            bool gotList = ext.GetWhatsWrong(out object features, out object errorCodes, out object warnings);
            if (!gotList)
            {
                sb.AppendLine($"What's Wrong: 检测到 {issueCount} 项，但 GetWhatsWrong 调用失败，无法列出明细。");
                return sb.ToString();
            }

            object[] feats = features as object[] ?? [];
            int[] codes = errorCodes as int[] ?? [];
            bool[] warns = warnings as bool[] ?? [];
            sb.AppendLine($"What's Wrong: {feats.Length} 项");
            for (int i = 0; i < feats.Length; i++)
            {
                string fname = feats[i] is IFeature ff ? SafeGet(() => ff.Name) ?? "?" : "?";
                string code = i < codes.Length ? codes[i].ToString() : "?";
                string kind = i < warns.Length && warns[i] ? "警告" : "错误";
                sb.AppendLine($"  [{kind} #{code}] {fname}");
            }
            return sb.ToString();
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return "未检测到运行中的 SolidWorks。请先启动 SolidWorks。";
        }
        catch (Exception ex)
        {
            return $"重建检查失败: {ex.GetType().Name}: {ex.Message}";
        }
    }

    [McpServerTool, Description("截取 SolidWorks 当前文档的模型视图，返回 PNG 图片（AI 可直接查看）并保存到指定路径。使用 SW 内部离屏渲染（SaveAs 导出 PNG），与窗口状态无关——即使 SW 被遮挡或最小化也能截到完整模型。这是后台调试时的推荐方式")]
    public static CallToolResult Screenshot(
        [Description("图片保存路径，默认 %TEMP% 下 sw_screenshot.png")] string? savePath = null)
    {
        try
        {
            ISldWorks swApp = ComHelper.GetRunningSwApp();
            IModelDoc2 model = (IModelDoc2)swApp.ActiveDoc;
            if (model == null)
                return TextError("当前没有打开的文档，无法渲染模型视图。请先打开一个零件/装配体/工程图。");

            string path = savePath ?? Path.Combine(Path.GetTempPath(), "sw_screenshot.png");
            EnsureParentDirectory(path);
            // SaveAs 导出 PNG：SW 内部渲染（离屏），与窗口状态无关。实测 SW 最小化时依然成功（2897x1827）
            int errors = 0, warnings = 0;
            bool ok = model.Extension.SaveAs(path, 0, (int)SolidWorks.Interop.swconst.swSaveAsOptions_e.swSaveAsOptions_Silent,
                null, ref errors, ref warnings);
            if (!ok || !File.Exists(path))
                return TextError($"SaveAs PNG 导出失败: errors={errors} warnings={warnings}（路径: {path}）");

            var fi = new FileInfo(path);
            string base64 = Convert.ToBase64String(File.ReadAllBytes(path));

            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = $"模型截图已保存: {path}（{fi.Length:N0} 字节，离屏渲染）" },
                    new ImageContentBlock
                    {
                        Data = new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(base64)),
                        MimeType = "image/png"
                    }
                ]
            };
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return TextError("未检测到运行中的 SolidWorks。请先启动 SolidWorks。");
        }
        catch (Exception ex)
        {
            return TextError($"截图失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [McpServerTool, Description("截取 SolidWorks 主窗口的画面（含特征树/菜单/对话框等 UI），返回 PNG。使用 PrintWindow 捕获，即使 SW 被其他窗口遮挡也能截到。注意：SW 最小化时此方式失效（GPU 不渲染最小化窗口），此时请用 screenshot（离屏渲染模型）")]
    public static CallToolResult ScreenshotWindow(
        [Description("图片保存路径，默认 %TEMP% 下 sw_window.png")] string? savePath = null)
    {
        try
        {
            using Process? sw = SwProcess.TryGetFirst();
            if (sw == null || sw.MainWindowHandle == IntPtr.Zero)
                return TextError("未找到 SolidWorks 主窗口（进程不存在或窗口不可见）。");

            IntPtr hWnd = sw.MainWindowHandle;
            if (!Win32.GetWindowRect(hWnd, out Win32.RECT rc))
                return TextError("获取窗口矩形失败。");
            int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
            if (w <= 0 || h <= 0)
                return TextError($"窗口尺寸无效 ({w}x{h})，可能已最小化。建议改用 screenshot（离屏渲染模型）。");

            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr hdc = g.GetHdc();
                try
                {
                    // PW_RENDERFULLCONTENT = 2：让 DWM 渲染完整窗口内容，支持硬件加速/被遮挡窗口
                    bool ok = Win32.PrintWindow(hWnd, hdc, 2);
                    if (!ok)
                        return TextError("PrintWindow 调用失败（返回 false）。");
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            string path = savePath ?? Path.Combine(Path.GetTempPath(), "sw_window.png");
            EnsureParentDirectory(path);
            bmp.Save(path, ImageFormat.Png);
            string base64 = Convert.ToBase64String(File.ReadAllBytes(path));

            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = $"窗口截图已保存: {path}（{w}x{h}）" },
                    new ImageContentBlock
                    {
                        Data = new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(base64)),
                        MimeType = "image/png"
                    }
                ]
            };
        }
        catch (COMException ex) when (ex.HResult == SwHResults.MkEUNAVAILABLE)
        {
            return TextError("未检测到运行中的 SolidWorks。请先启动 SolidWorks。");
        }
        catch (Exception ex)
        {
            return TextError($"窗口截图失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static CallToolResult TextError(string message) => new()
    {
        Content = [new TextContentBlock { Text = message }],
        IsError = true
    };

    /// <summary>确保输出文件的父目录存在（SaveAs/Save 不会自动创建目录）。</summary>
    private static void EnsureParentDirectory(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    /// <summary>安全执行 COM 调用：异常时返回默认值（避免单个特征异常中断整个遍历）。</summary>
    private static T SafeGet<T>(Func<T> getter, T fallback = default!)
    {
        try { return getter(); }
        catch { return fallback; }
    }

    /// <summary>读取文本文件，兼容 UTF-8(BOM)/UTF-16 与 GBK（VBA 写的日志常用 ANSI/GBK），过长时截断。</summary>
    private static string SafeReadText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string text;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        else
        {
            try
            {
                // 先按 UTF-8 严格解码（纯 UTF-8 文本；BOM 在下面统一剥离）
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                text = utf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                // UTF-8 非法 → 按 GBK(936) 解码
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                text = Encoding.GetEncoding(936).GetString(bytes);
            }
        }
        text = text.TrimStart('\uFEFF');
        const int MaxChars = 64 * 1024;
        if (text.Length > MaxChars)
            text = text[..MaxChars] + $"\n（日志过长，已截断至前 {MaxChars / 1024} KB 字符，完整内容见文件）";
        return text;
    }
}

/// <summary>RunMacro2 错误码解读（数值来源: _api-docs/swconst/swRunMacroError_e）。</summary>
internal static class MacroErrors
{
    private static readonly Dictionary<int, string> Descriptions = new()
    {
        [1] = "参数无效 (InvalidArg)",
        [2] = "宏被禁用 (MacrosAreDisabled) — SW 宏安全设置禁止运行宏",
        [3] = "不在设计模式 (NotInDesignMode)",
        [4] = "仅限代码模块 (OnlyCodeModules)",
        [5] = "内存不足 (OutOfMemory)",
        [6] = "过程名无效 (InvalidProcname)",
        [7] = "属性类型无效 (InvalidPropertyType)",
        [8] = "需要 Sub 或 Function (SuborfuncExpected)",
        [9] = "参数数量错误 (BadParmCount)",
        [10] = "变量类型错误 (BadVarType)",
        [11] = "用户中断 (UserInterrupt) — 留空模块名/过程名时 SW 自动发现入口的已知现象：宏通常已执行",
        [12] = "异常 (Exception)",
        [13] = "溢出 (Overflow)",
        [14] = "类型不匹配 (TypeMismatch)",
        [15] = "参数非可选 (ParmNotOptional)",
        [16] = "未知 LCID (UnknownLcid)",
        [17] = "SW 忙 (Busy)",
        [18] = "连接终止 (ConnectionTerminated)",
        [19] = "调用被拒绝 (CallRejected)",
        [20] = "调用失败 (CallFailed)",
        [21] = "宏僵尸化 (Zombied)",
        [22] = "索引无效 (Invalidindex)",
        [23] = "无权限 (NoPermission)",
        [24] = "已还原 (Reverted)",
        [25] = "打开文件过多 (TooManyOpenFiles)",
        [26] = "磁盘错误 (DiskError)",
        [27] = "无法保存 (CantSave)",
        [28] = "打开文件失败 (OpenFileFailed)",
    };

    public static string Describe(int code) =>
        Descriptions.TryGetValue(code, out string? desc) ? desc : $"未知错误码 {code}";

    public static string? Hint(int code) => code switch
    {
        2 => "在 SW 的 工具→宏→安全性 中启用宏，或检查宏文件是否被标记为不可信。",
        6 or 8 or 9 or 10 or 14 => "入口过程名或参数有问题。可先用 get_macro_methods 列出可用入口，或留空模块/过程名让 SW 自动发现。",
        11 => "若宏内有 MsgBox/对话框则可能被阻塞；建议宏改用日志文件输出（run_macro 的 logFilePath 参数），避免模态对话框。",
        21 => "SW 中的宏状态异常，尝试重启 SolidWorks。",
        _ => null
    };
}

/// <summary>常用 COM HRESULT 常量。</summary>
internal static class SwHResults
{
    /// <summary>MK_E_UNAVAILABLE — GetActiveObject 在 ROT 中找不到对象（SW 未运行）。</summary>
    public const int MkEUNAVAILABLE = unchecked((int)0x800401E3);
}

/// <summary>
/// COM 运行实例获取。
/// 注意: Marshal.GetActiveObject 是 .NET Framework 专属 API，.NET 9 不存在；
/// 官方文档建议 P/Invoke oleaut32 的 GetActiveObject（行为与 VBA 的 GetObject(, ProgId) 一致）。
/// CLSIDFromProgID 必须用 CharSet=Unicode 封送（COM API 期望宽字符，默认 ANSI 会解析失败 0x800401F3）。
/// </summary>
internal static class ComHelper
{
    [DllImport("ole32.dll", EntryPoint = "CLSIDFromProgID", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string progId, out Guid clsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(
        ref Guid clsid, IntPtr pUnkOuter,
        [MarshalAs(UnmanagedType.IUnknown)] out object activeObject);

    /// <summary>获取已运行的 SolidWorks 应用对象（未运行则抛 COMException(0x800401E3)，等价于 VBA GetObject 的 429）。</summary>
    public static ISldWorks GetRunningSwApp()
    {
        int hr = CLSIDFromProgID("SldWorks.Application", out Guid clsid);
        if (hr < 0)
            throw new COMException($"CLSIDFromProgID 失败，HRESULT={hr}", hr);

        hr = GetActiveObject(ref clsid, IntPtr.Zero, out object activeObject);
        if (hr < 0)
            throw new COMException($"GetActiveObject 失败，HRESULT={hr}", hr);
        return (ISldWorks)activeObject;
    }
}

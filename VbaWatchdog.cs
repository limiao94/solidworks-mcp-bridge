using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

/// <summary>
/// VBA 错误对话框 watchdog。
///
/// 背景：宏在 SW 中运行时若抛出未处理的 VBA 错误（如 438/13/6），会弹出一个
/// 模态对话框（类名 #32770，标题 "Microsoft Visual Basic"），阻塞整个自动化——
/// RunMacro2 调用会一直挂起直到有人工点掉对话框。
///
/// 方案：
///   1. 后台 watchdog（Start 后 Timer 周期性扫描）：发现 VBA 错误框自动点"结束"按钮，
///      并把错误信息写入日志文件（%TEMP%\sw_vba_watchdog.log）。
///   2. dismiss_dialogs 工具：立即扫描一次并报告结果。
///   3. get_vba_errors 工具：读取 watchdog 捕获的错误历史。
///
/// 注意：只处理标题为 "Microsoft Visual Basic" 的 #32770 框（= VBA 运行时错误），
/// 不碰宏里主动 MsgBox 弹的框（那是业务逻辑，应留给 agent/用户判断）。
/// </summary>
[McpServerToolType]
public static class VbaWatchdog
{
    private const string LogFile = "sw_vba_watchdog.log";
    private static readonly string _logPath = Path.Combine(Path.GetTempPath(), LogFile);
    private static Timer? _timer;
    private static readonly object LockObj = new();
    private static int _scanning;

    /// <summary>启动后台 watchdog（每 1 秒扫描一次）。</summary>
    public static void Start()
    {
        _timer ??= new Timer(_ => ScanOnce(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    [McpServerTool, Description("立即扫描 SolidWorks 进程，自动关闭 VBA 错误对话框（宏运行错误弹窗）并返回错误信息。后台 watchdog 也会自动做这件事，此工具用于手动触发/诊断")]
    public static string DismissDialogs()
    {
        using Process? sw = SwProcess.TryGetFirst();
        if (sw == null)
            return "SolidWorks 进程未运行，无需清理。";

        var (count, errors) = ScanSwProcess((uint)sw.Id);
        var sb = new StringBuilder();
        if (count == 0)
        {
            sb.AppendLine("扫描完成：未发现 VBA 错误对话框（或已被后台 watchdog 处理）。");
        }
        else
        {
            sb.AppendLine($"扫描完成：自动关闭 {count} 个 VBA 错误对话框。");
            if (errors.Count > 0)
            {
                sb.AppendLine("捕获的错误信息：");
                foreach (var e in errors) sb.AppendLine($"  {e}");
            }
        }
        sb.AppendLine($"错误历史日志：{_logPath}");
        return sb.ToString();
    }

    [McpServerTool, Description("读取 watchdog 自动关闭 VBA 错误对话框时捕获的错误历史日志")]
    public static string GetVbaErrors()
    {
        if (!File.Exists(_logPath))
            return "暂无 VBA 错误记录（watchdog 尚未启动或未捕获到错误）。";
        string content;
        lock (LockObj)
        {
            using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            content = sr.ReadToEnd();
        }
        if (string.IsNullOrWhiteSpace(content))
            return "watchdog 日志为空，尚无 VBA 错误。";
        return content.TrimStart('\uFEFF');
    }

    /// <summary>Timer 回调：扫描 SW 进程并清理 VBA 错误框（防重入）。</summary>
    private static void ScanOnce()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            using Process? sw = SwProcess.TryGetFirst();
            if (sw == null) return;
            var (count, errors) = ScanSwProcess((uint)sw.Id);
            if (count > 0)
            {
                lock (LockObj)
                {
                    var line = $"[{DateTime.Now:HH:mm:ss}] 自动关闭 {count} 个 VBA 错误对话框: {string.Join(" | ", errors)}";
                    File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
        }
        catch
        {
            // watchdog 不能崩溃：吞掉异常
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
    }

    /// <summary>扫描指定进程的窗口，关闭 VBA 错误对话框，返回 (关闭数, 错误信息列表)。</summary>
    private static (int, List<string>) ScanSwProcess(uint swPid)
    {
        int dismissed = 0;
        var errors = new List<string>();

        Win32.EnumWindows((hWnd, lParam) =>
        {
            if (Win32.GetWindowThreadProcessId(hWnd, out uint pid) == 0 || pid != swPid || !Win32.IsWindowVisible(hWnd))
                return true;

            string cls = Win32.GetWindowClass(hWnd);
            if (cls != "#32770")  // 标准对话框（VBA 错误框/MsgBox 都属于此类）
                return true;

            string title = Win32.GetWindowTitle(hWnd);
            // 只处理 VBA 运行时错误框（标题固定为 "Microsoft Visual Basic"），不碰业务 MsgBox
            if (!title.Contains("Microsoft Visual Basic", StringComparison.OrdinalIgnoreCase))
                return true;

            // 在对话框子窗口中收集错误文本（可能有多段 Static）并寻找"结束"按钮
            var texts = new List<string>();
            IntPtr endButton = IntPtr.Zero;
            Win32.EnumChildWindows(hWnd, (child, _) =>
            {
                string ccls = Win32.GetWindowClass(child);
                string ctitle = Win32.GetWindowTitle(child);
                if (ccls == "Static" && !string.IsNullOrWhiteSpace(ctitle))
                {
                    string line = ctitle.Trim();
                    if (!texts.Contains(line)) texts.Add(line);
                }
                if (IsEndButton(ctitle))
                    endButton = child;
                return true;
            }, IntPtr.Zero);

            // 点击"结束"按钮关闭对话框（BM_CLICK = 0x00F5）；用 PostMessage 避免阻塞扫描线程
            if (endButton != IntPtr.Zero)
            {
                Win32.PostMessage(endButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                dismissed++;
                if (texts.Count > 0) errors.Add(string.Join(" / ", texts));
            }
            return true;
        }, IntPtr.Zero);

        return (dismissed, errors);
    }

    /// <summary>按钮文案兼容中文"结束"与英文"End"（忽略助记符 &）。</summary>
    private static bool IsEndButton(string title)
    {
        string t = title.Replace("&", "").Trim();
        return t.StartsWith("结束", StringComparison.Ordinal)
            || t.Equals("End", StringComparison.OrdinalIgnoreCase);
    }
}

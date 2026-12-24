using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

/// <summary>
/// SW 窗口/对话框检测工具。
/// 用途：agent 判断是否有模态对话框阻塞了自动化（如 VBA 错误对话框、SW 弹窗）。
/// 只做"检测+报告"，不自动关闭（自动关闭仅限 watchdog 的 VBA 运行时错误框，避免误关用户对话框）。
/// </summary>
[McpServerToolType]
public static class WindowTools
{
    [McpServerTool, Description("列出 SolidWorks 进程的所有可见顶层窗口（标题/类名/句柄/尺寸），用于判断是否有模态对话框阻塞宏执行")]
    public static string ListWindows()
    {
        try
        {
            using Process? sw = SwProcess.TryGetFirst();
            if (sw == null)
                return "SolidWorks 进程未运行。";

            var windows = new List<string>();
            uint targetPid = (uint)sw.Id;

            Win32.EnumWindows((hWnd, lParam) =>
            {
                if (Win32.GetWindowThreadProcessId(hWnd, out uint pid) != 0 && pid == targetPid && Win32.IsWindowVisible(hWnd))
                {
                    string title = Win32.GetWindowTitle(hWnd);
                    string cls = Win32.GetWindowClass(hWnd);
                    Win32.GetWindowRect(hWnd, out Win32.RECT rc);
                    int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
                    bool modal = cls.Contains("dialog", StringComparison.OrdinalIgnoreCase)
                              || cls.Contains("#32770", StringComparison.OrdinalIgnoreCase);
                    windows.Add($"{(modal ? "[模态]" : "[普通]")} {cls} | 标题=[{title}] | {w}x{h} | 句柄=0x{hWnd:X}");
                }
                return true;
            }, IntPtr.Zero);

            if (windows.Count == 0)
                return "SolidWorks 进程在运行，但未发现可见顶层窗口（可能最小化或尚未加载完）。";

            var sb = new StringBuilder();
            sb.AppendLine($"SolidWorks (PID {sw.Id}) 的可见顶层窗口，共 {windows.Count} 个:");
            foreach (var w in windows) sb.AppendLine($"  {w}");
            sb.AppendLine();
            sb.AppendLine("提示: 若存在 [模态] 对话框，宏可能被阻塞。VBA 错误对话框类名通常是 #32770（标准对话框）。");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"列窗口失败: {ex.GetType().Name}: {ex.Message}";
        }
    }
}

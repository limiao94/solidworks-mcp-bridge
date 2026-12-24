using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>
/// 共享 Win32 P/Invoke 与进程辅助。
/// 之前 RECT/EnumWindows 等在 Program.cs、WindowTools.cs、VbaWatchdog.cs 重复定义，且默认 ANSI 封送；
/// 这里统一为 Unicode 封送并集中提供窗口标题/类名读取。
/// </summary>
internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rc);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string GetWindowClass(IntPtr hWnd)
    {
        var sb = new StringBuilder(128);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}

/// <summary>查找 SolidWorks 进程，并释放 GetProcessesByName 返回的其余 Process 句柄。</summary>
internal static class SwProcess
{
    public const string ProcessName = "SLDWORKS";

    /// <summary>返回第一个同名的 SolidWorks 进程；调用方负责 Dispose。未运行时返回 null。</summary>
    public static Process? TryGetFirst()
    {
        Process[] all = Process.GetProcessesByName(ProcessName);
        if (all.Length == 0) return null;
        Process first = all[0];
        for (int i = 1; i < all.Length; i++)
            all[i].Dispose();
        return first;
    }
}

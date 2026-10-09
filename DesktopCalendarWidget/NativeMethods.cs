using System.Runtime.InteropServices;

namespace DesktopCalendarWidget;

/// <summary>
/// 只放窗口摆位要用的那一条 Win32 调用。判断「窗口所在那块屏有多高」需要
/// GetMonitorInfo：SystemParameters.VirtualScreenHeight 给的是几块屏拼起来的总高，
/// 上下拼 1440 和 1080 时是 2520，拿它当上限会让窗口下半截掉到屏幕外面。
/// </summary>
internal static class NativeMethods
{
    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    /// <summary>取离给定点最近那块显示器的工作区，也就是去掉任务栏后的可用区域。</summary>
    internal static bool TryGetWorkingArea(double x, double y, out ScreenRect area)
    {
        area = default;
        try
        {
            var point = new POINT { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
            var monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return false;
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info)) return false;
            var work = info.rcWork;
            area = new ScreenRect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top);
            return true;
        }
        catch (DllNotFoundException)
        {
            // 非 Windows 或裁剪过的运行时：拿不到就由调用方退回虚拟屏幕总高。
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int value);

    private const int GwlExStyle = -20;

    /// <summary>分层窗口。鼠标穿透必须配它，否则 WS_EX_TRANSPARENT 不生效。</summary>
    internal const long WsExLayered = 0x00080000L;

    /// <summary>鼠标穿透：命中测试直接跳过这个窗口。</summary>
    internal const long WsExTransparent = 0x00000020L;

    /// <summary>
    /// 工具窗口：不进任务栏，也不进 ALT+TAB 切换列表（MSDN 对该样式有明文）。
    ///
    /// 注意 <c>Window.ShowInTaskbar = false</c> **并不**设这一位，它只是清掉 WS_EX_APPWINDOW，
    /// 结果是任务栏按钮没了、Alt+Tab 里照样在。要让两者都消失必须显式补上。
    /// </summary>
    internal const long WsExToolWindow = 0x00000080L;

    /// <summary>
    /// 读窗口的扩展样式。取不到时返回 0，调用方照常写回只会把样式清空，
    /// 所以失败时直接返回 false 让调用方别动窗口。
    /// </summary>
    internal static bool TryGetExtendedStyle(IntPtr handle, out long style)
    {
        style = IntPtr.Size == 8 ? GetWindowLongPtr(handle, GwlExStyle).ToInt64() : GetWindowLong32(handle, GwlExStyle);
        return handle != IntPtr.Zero;
    }

    /// <summary>往扩展样式里并上或清掉若干位。</summary>
    internal static bool UpdateExtendedStyle(IntPtr handle, long add, long remove)
    {
        if (handle == IntPtr.Zero || !TryGetExtendedStyle(handle, out var style)) return false;
        style |= add;
        style &= ~remove;
        if (IntPtr.Size == 8) SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style));
        else SetWindowLong32(handle, GwlExStyle, (int)style);
        return true;
    }

    /// <summary>
    /// 系统光标位置（屏幕坐标）。
    ///
    /// 判断指针还在不在窗口里必须用它，不能靠 WPF 的 Mouse.DirectlyOver：触摸抬起时
    /// WPF 已经把悬停状态清掉了，问它只得到 null，分不出「还在窗口上」和「已经移开」。
    /// </summary>
    internal static bool TryGetCursorPosition(out double x, out double y)
    {
        x = 0;
        y = 0;
        try
        {
            if (!GetCursorPos(out var point)) return false;
            x = point.X;
            y = point.Y;
            return true;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }
}

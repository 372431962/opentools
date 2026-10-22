using System.Runtime.InteropServices;
using System.Windows;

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

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>取显示器"实际生效"的缩放，也就是 WPF 用来算 DIP 的那个值。</summary>
    private const int MonitorDpiEffective = 0;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;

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

    /// <summary>
    /// 离给定点最近那块屏的缩放倍数：100% 是 1，150% 是 1.5。
    /// 换算光标坐标要用它——<c>GetCursorPos</c> 是物理像素，<c>Window.Left</c> 是 DIP。
    /// </summary>
    internal static bool TryGetMonitorScale(double x, double y, out double scale)
    {
        scale = 1;
        try
        {
            var point = new POINT { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
            var monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return false;
            // GetDpiForMonitor 返回 HRESULT，0 才是 S_OK。
            if (GetDpiForMonitor(monitor, MonitorDpiEffective, out var dpiX, out _) != 0) return false;
            scale = dpiX / 96d;
            return scale > 0 && double.IsFinite(scale);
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

    /// <summary>
    /// 虚拟屏幕原点，物理像素。
    ///
    /// 不能直接拿 <c>SystemParameters.VirtualScreenLeft</c> 跟 <c>GetCursorPos</c> 的读数作差：
    /// 前者是 DIP、后者是像素，缩放不是 100% 时差值本身就错。两边都得用物理原点起算，
    /// 再把差除以缩放换回 DIP。
    /// </summary>
    internal static bool TryGetPhysicalVirtualScreen(out double left, out double top)
    {
        left = 0;
        top = 0;
        try
        {
            left = GetSystemMetrics(SmXVirtualScreen);
            top = GetSystemMetrics(SmYVirtualScreen);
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

    /// <summary>
    /// 光标位置与它所在那块屏的工作区，一律换成 DIP。
    ///
    /// <c>GetCursorPos</c> / <c>GetMonitorInfo</c> 给的都是物理像素，<c>Window.Left</c> 是 DIP；
    /// 150% 缩放下两边直接作差，光标明明在窗口里也会被判成「已经离开」，窗口随即自己收起。
    /// </summary>
    internal static bool TryGetCursorDip(out double x, out double y, out ScreenRect workArea)
    {
        x = 0;
        y = 0;
        workArea = default;
        if (!TryGetCursorPosition(out var physicalX, out var physicalY)) return false;
        var scale = TryGetMonitorScale(physicalX, physicalY, out var detected) ? detected : 1;
        if (!TryGetPhysicalVirtualScreen(out var originX, out var originY))
        {
            // 拿不到物理原点就按 DIP 原点乘缩放推一个：单屏是准的，多屏混缩放可能偏，
            // 但偏了也还在屏内——落位与判定最后都有夹取兜底。
            originX = SystemParameters.VirtualScreenLeft * scale;
            originY = SystemParameters.VirtualScreenTop * scale;
        }
        x = CursorPlacement.ToDip(physicalX, originX, SystemParameters.VirtualScreenLeft, scale);
        y = CursorPlacement.ToDip(physicalY, originY, SystemParameters.VirtualScreenTop, scale);
        if (TryGetWorkingArea(physicalX, physicalY, out var physical))
        {
            workArea = new ScreenRect(
                CursorPlacement.ToDip(physical.Left, originX, SystemParameters.VirtualScreenLeft, scale),
                CursorPlacement.ToDip(physical.Top, originY, SystemParameters.VirtualScreenTop, scale),
                physical.Width / scale,
                physical.Height / scale);
        }
        return true;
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

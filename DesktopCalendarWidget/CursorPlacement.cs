namespace DesktopCalendarWidget;

/// <summary>
/// 速译浮层的落位。卡片要开在光标旁边，而这里有两个坑：
/// 一是 <c>GetCursorPos</c> 给的是物理像素、<c>Window.Left/Top</c> 是 WPF 的 DIP，
/// 125%/150% 缩放上不换算就会偏出一截；二是光标紧贴屏幕右边缘时，
/// 往右下开等于把卡片开出屏外，用户看到的就是"按了热键什么都没发生"。
///
/// 只做纯数学：取 DPI、取工作区这些要碰 Win32 的活留在 <see cref="NativeMethods"/>，
/// 这样两条规则都能脱离真实屏幕在测试里跑。
/// </summary>
internal static class CursorPlacement
{
    /// <summary>
    /// 物理像素换成 DIP。<paramref name="scale"/> 取不到（非 Windows、裁剪过的运行时）
    /// 就按 100% 原样返回，坐标照样能用，只是不换算。
    /// </summary>
    internal static double ToDip(double physical, double physicalOrigin, double dipOrigin, double scale)
    {
        if (!double.IsFinite(physical)) return dipOrigin;
        if (scale <= 0 || !double.IsFinite(scale)) return physical;
        return dipOrigin + (physical - physicalOrigin) / scale;
    }

    /// <summary>
    /// 卡片离光标右下多远。太挤会盖住指针本身，也盖住刚复制的那段文字。
    /// </summary>
    internal const double DefaultGap = 14;

    /// <summary>
    /// 光标旁边的落位：默认开在右下，哪一侧放不下就翻到对面去，最后仍夹进工作区。
    /// 工作区尺寸不合法（拿不到显示器信息）时原样返回光标坐标，宁可怕一点也别丢到屏外。
    /// </summary>
    internal static (double Left, double Top) Near(
        double cursorX, double cursorY, double width, double height, ScreenRect work, double gap = DefaultGap)
    {
        if (work.Width <= 0 || work.Height <= 0) return (cursorX, cursorY);
        var left = cursorX + gap;
        var top = cursorY + gap;
        // 右边放不下就翻到光标左侧：贴右边缘时只有翻过去才可能整块显示。
        if (left + width > work.Right) left = cursorX - gap - width;
        // 下面放不下同理翻到上面，任务栏在底部时这一条几乎必走。
        if (top + height > work.Bottom) top = cursorY - gap - height;
        return (
            WindowPlacement.ClampPosition(left, work.Left, work.Width, width, 0),
            WindowPlacement.ClampPosition(top, work.Top, work.Height, height, 0));
    }
}

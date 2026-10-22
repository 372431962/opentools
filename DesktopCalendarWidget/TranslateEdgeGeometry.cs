namespace DesktopCalendarWidget;

/// <summary>翻译窗贴边的方向。</summary>
internal enum DockEdge
{
    None,
    Left,
    Right,
    Top,
    Bottom
}

/// <summary>贴齐之后的边与位置。</summary>
internal readonly record struct DockHit(DockEdge Edge, double Left, double Top);

/// <summary>
/// 翻译窗贴边自动隐藏的几何。抽出来是为了能脱离 WPF 窗口直接测：四条边的吸附判定、
/// 对齐后的落位、收起与还原时窄边条的位置都在这里算完，TranslateWindow 只负责把结果套到窗口上。
///
/// 坐标一律用工作区（去掉任务栏）而不是整块屏幕，窄边条才不会躲在任务栏后面。
/// </summary>
internal static class TranslateEdgeGeometry
{
    /// <summary>
    /// 拖动时距离边缘多少像素以内算贴边。越过边缘（负距离）不受这个数限制、一律算贴上，
    /// 所以这里只管"还没碰到边"的那一侧。
    ///
    /// 20px 太窄：2560 宽的屏上 20px 只占 0.8%，往边上甩的时候手停在离边三五十像素最常见，
    /// 用户看着觉得"已经贴到边上了"，判定却说没到，于是同一动作时灵时不灵。
    /// 48px 在 1080p 上是 2.5%、4K 宽屏上是 1%，都还是"奔着边去"的那一下。
    /// </summary>
    internal const double SnapDistance = 48;

    /// <summary>
    /// 收起后留在屏幕边缘的胶囊厚度。
    ///
    /// 原来是 20px：那时靠鼠标滑上去就展开，条越细越不容易误触发。现在改成点一下才展开，
    /// 20px 就成了难点中的目标——手指点在触屏上至少要 30px 以上才算稳，40px 连鼠标划过都够宽。
    /// </summary>
    internal const double HiddenThickness = 40;

    /// <summary>胶囊沿边方向的长度。放得下「译」字加一条高亮，又不至于挡住半条边。</summary>
    internal const double TabLength = 160;

    /// <summary>
    /// 拖完判断要不要贴边。取最近的那条边，近到 <see cref="SnapDistance"/> 以内、
    /// 或者已经越过那条边才贴，否则返回 None —— 窗口摆在桌面中间时不该莫名其妙地粘到边上。
    ///
    /// 越过边缘必须算贴上：`DragMove` 走的是系统那套移动循环，窗口能被甩到边外面去，
    /// 而甩到边外比稳稳停在 20px 以内常见得多。判据一旦取绝对值，越是用力往边上甩越不吸，
    /// 正好是最该有的那次没反应。
    /// </summary>
    public static DockHit Snap(double left, double top, double width, double height, ScreenRect work)
    {
        if (!Usable(left, top, width, height, work)) return default;
        var edge = Closest(left, top, width, height, work, out var distance);
        if (edge == DockEdge.None || distance > SnapDistance) return default;
        return Aligned(edge, work, left, top, width, height);
    }

    /// <summary>
    /// 不管离多远都贴到最近的那条边。顶栏的「⇥」按钮走这条：点了就该有反应，
    /// 不该因为窗口此刻摆在桌面正中间就什么都不发生。
    /// </summary>
    public static DockHit Nearest(double left, double top, double width, double height, ScreenRect work)
    {
        if (!Usable(left, top, width, height, work)) return default;
        var edge = Closest(left, top, width, height, work, out _);
        return edge == DockEdge.None
            ? default
            : Aligned(edge, work, left, top, width, height);
    }

    private static bool Usable(double left, double top, double width, double height, ScreenRect work) =>
        work.Width > 0 && work.Height > 0 && width > 0 && height > 0 &&
        double.IsFinite(left) && double.IsFinite(top);

    /// <summary>
    /// 最近的那条边。判定顺序即优先级：同距离时靠前的先赢，左右边排在上下边之前——
    /// 竖着贴省下的是宽度，横着贴省下的是高度，而窗口本来就是宽大于高，竖贴更划算。
    /// </summary>
    private static DockEdge Closest(
        double left, double top, double width, double height, ScreenRect work, out double distance)
    {
        var best = DockEdge.None;
        var bestDistance = double.MaxValue;
        Consider(DockEdge.Left, left - work.Left, ref best, ref bestDistance);
        Consider(DockEdge.Right, work.Right - (left + width), ref best, ref bestDistance);
        Consider(DockEdge.Top, top - work.Top, ref best, ref bestDistance);
        Consider(DockEdge.Bottom, work.Bottom - (top + height), ref best, ref bestDistance);
        distance = bestDistance;
        return best;
    }

    private static void Consider(DockEdge edge, double distance, ref DockEdge best, ref double bestDistance)
    {
        if (distance >= bestDistance) return;
        best = edge;
        bestDistance = distance;
    }

    /// <summary>
    /// 按贴边方向对齐：贴齐的那条轴直接落到工作区边缘，垂直于它的坐标只夹进工作区。
    /// 收起前后的展开位置因此永远是同一个点，来回切换不会漂。
    /// </summary>
    public static DockHit Aligned(DockEdge edge, ScreenRect work, double left, double top, double width, double height)
    {
        switch (edge)
        {
            case DockEdge.Left:
                return new DockHit(edge, work.Left, Clamp(top, work.Top, work.Bottom - height));
            case DockEdge.Right:
                return new DockHit(edge, work.Right - width, Clamp(top, work.Top, work.Bottom - height));
            case DockEdge.Top:
                return new DockHit(edge, Clamp(left, work.Left, work.Right - width), work.Top);
            case DockEdge.Bottom:
                return new DockHit(edge, Clamp(left, work.Left, work.Right - width), work.Bottom - height);
            default:
                return new DockHit(DockEdge.None, left, top);
        }
    }

    /// <summary>
    /// 收起后窄边条的落位。left/top 传的是 <see cref="Aligned"/> 对齐后的展开位置，
    /// 贴边的那一侧因此始终咬在工作区边缘上，横贴竖贴都不差一像素。
    /// 沿边方向居中在展开窗口的中心，再夹进工作区，免得窄条跑到屏幕外抓不到。
    /// </summary>
    public static ScreenRect Collapsed(
        DockEdge edge, ScreenRect work, double left, double top, double expandedWidth, double expandedHeight)
    {
        switch (edge)
        {
            case DockEdge.Left:
                return new ScreenRect(left, TabTop(top, expandedHeight, work), HiddenThickness, TabLength);
            case DockEdge.Right:
                return new ScreenRect(
                    left + expandedWidth - HiddenThickness, TabTop(top, expandedHeight, work),
                    HiddenThickness, TabLength);
            case DockEdge.Top:
                return new ScreenRect(TabLeft(left, expandedWidth, work), top, TabLength, HiddenThickness);
            case DockEdge.Bottom:
                return new ScreenRect(
                    TabLeft(left, expandedWidth, work), top + expandedHeight - HiddenThickness,
                    TabLength, HiddenThickness);
            default:
                return new ScreenRect(left, top, expandedWidth, expandedHeight);
        }
    }

    /// <summary>
    /// 该不该收起。光标位置是唯一判据，鼠标事件只负责把「可能出错了」通知进来。
    ///
    /// 事件本身不可信：展开动画期间胶囊是 Stretch 铺满整个窗口的，窗口在光标底下撑开的一瞬间
    /// 命中测试落到胶囊上，正文会抛一次 MouseLeave —— 那时光标明明还在窗口里，
    /// 只听事件的话窗口会在 400 毫秒后无缘无故塌掉。
    ///
    /// <paramref name="typing"/> 是最后一道闸：正在敲字时不收起。
    /// 人往往把鼠标挪开到别处（翻参考、拖选原文）再接着打，光标判定会以为要走，
    /// 收走的却是正在输入的窗口。注意它表示的是「最近真的敲过键」，不是「输入框还拿着焦点」——
    /// 后者会在点过输入框之后一直为真，贴边窗口就再也不会自动收了。
    /// </summary>
    public static bool ShouldAutoHide(bool docked, bool pointerDown, bool pointerInside, bool typing) =>
        docked && !pointerDown && !pointerInside && !typing;

    /// <summary>
    /// 收展动画用的缩放比例：窄条相对展开窗口在两条轴上的占比。
    ///
    /// 竖贴时 X 是厚度比、Y 是长度比，横贴则反过来，两轴不能共用一个数。
    /// 动画终点必须正好等于这个比例，正文淡出时才会和窄条严丝合缝地对上；
    /// 写死一个常数的话，窗口尺寸一变（比如用户把窗口拉宽）就对不齐了。
    /// </summary>
    public static (double ScaleX, double ScaleY) CollapsedScale(
        DockEdge edge, double expandedWidth, double expandedHeight)
    {
        // 竖贴：窄条 X 方向是厚度、Y 方向是长度。横贴则两条轴对调。
        var thicknessX = Ratio(HiddenThickness, expandedWidth);
        var lengthY = Ratio(TabLength, expandedHeight);
        var lengthX = Ratio(TabLength, expandedWidth);
        var thicknessY = Ratio(HiddenThickness, expandedHeight);
        return edge is DockEdge.Top or DockEdge.Bottom
            ? (lengthX, thicknessY)
            : (thicknessX, lengthY);
    }

    /// <summary>窗口尺寸非正或窄条比窗口还大时比例会失去意义，一律退回 0 免得缩放翻转。</summary>
    private static double Ratio(double small, double large) =>
        large > 0 ? Math.Clamp(small / large, 0, 1) : 0;

    /// <summary>
    /// <see cref="Collapsed"/> 的反函数：把窄条还原成展开窗口。贴边那一侧照旧咬在原处，
    /// 沿边方向退回展开窗口的中心。
    ///
    /// 单独记一份展开矩形其实更稳（见 TranslateWindow.expandedRect），这里留给「直接拖窄条
    /// 搬家」那条路径用：用户把窄条拖到哪，窗口就从哪展开，而不是弹回原来那条边。
    /// </summary>
    public static ScreenRect ExpandedFromTab(
        DockEdge edge, ScreenRect work, ScreenRect tab, double width, double height)
    {
        switch (edge)
        {
            case DockEdge.Left:
                return new ScreenRect(tab.Left, Untab(tab.Top, height, work.Top, work.Bottom), width, height);
            case DockEdge.Right:
                return new ScreenRect(tab.Right - width, Untab(tab.Top, height, work.Top, work.Bottom), width, height);
            case DockEdge.Top:
                return new ScreenRect(Untab(tab.Left, width, work.Left, work.Right), tab.Top, width, height);
            case DockEdge.Bottom:
                return new ScreenRect(Untab(tab.Left, width, work.Left, work.Right), tab.Bottom - height, width, height);
            default:
                return new ScreenRect(tab.Left, tab.Top, width, height);
        }
    }

    /// <summary>竖贴时窄条沿竖直方向居中在展开窗口的中心。</summary>
    private static double TabTop(double top, double expandedHeight, ScreenRect work) =>
        Clamp(top + (expandedHeight - TabLength) / 2, work.Top, work.Bottom - TabLength);

    /// <summary>横贴时窄条沿水平方向居中在展开窗口的中心。</summary>
    private static double TabLeft(double left, double expandedWidth, ScreenRect work) =>
        Clamp(left + (expandedWidth - TabLength) / 2, work.Left, work.Right - TabLength);

    /// <summary>
    /// 把居中过的窄条坐标还原回展开窗口那一侧的起始坐标。min/max 是那条轴上的工作区范围，
    /// 竖贴传上下、横贴传左右——传反了窗口就会顺着错误的方向偏出去。
    /// </summary>
    private static double Untab(double position, double expandedExtent, double min, double max) =>
        Clamp(position - (expandedExtent - TabLength) / 2, min, Math.Max(min, max - expandedExtent));

    private static double Clamp(double value, double min, double max) =>
        double.IsFinite(value) ? Math.Clamp(value, min, Math.Max(min, max)) : min;
}

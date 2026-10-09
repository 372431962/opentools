using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Animatable = System.Windows.Media.Animation.Animatable;
using System.Windows.Threading;
using DesktopCalendarWidget.Translate;

namespace DesktopCalendarWidget;

/// <summary>
/// 中英互译小窗。输入停止 400ms 后自动翻译，Ctrl+Enter 立即翻译；
/// 可置顶到桌面所有窗口之上（WS_EX_TOPMOST），设置会记住窗口位置与置顶状态。
/// 拖到屏幕边缘会贴边并收成一条窄边条，鼠标滑上去再展开。
/// </summary>
public partial class TranslateWindow : Window
{
    /// <summary>停止输入多久后自动翻译。</summary>
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>“已复制”按钮文案保持多久。</summary>
    private static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(1.2);

    /// <summary>鼠标滑上窄边条后等这么久才展开。滑动误触靠这段挡住，太长则会觉得迟钝。</summary>
    private static readonly TimeSpan HoverRevealDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>鼠标离开窗口后等这么久才收起。留一点余量，免得路过时抖一下就没了。</summary>
    private static readonly TimeSpan MouseLeaveHideDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>展开动画时长。比收起略长：展开是用户主动要的，回弹慢一点更跟手。</summary>
    private static readonly TimeSpan RevealDuration = TimeSpan.FromMilliseconds(180);

    /// <summary>收起动画时长。用户没主动要求，让它快点让路。</summary>
    private static readonly TimeSpan CollapseDuration = TimeSpan.FromMilliseconds(140);

    private readonly SettingsService settingsService;
    private WidgetSettings settings;
    private readonly TranslateService translateService;
    private readonly DispatcherTimer debounceTimer;
    private CancellationTokenSource? pending;
    private DispatcherTimer? copyTimer;
    private bool restoringState;
    private bool skipSettingsSaveOnClose;
    private TranslateOutcome? lastOutcome;

    // ---- 贴边自动隐藏 ----
    private readonly DispatcherTimer revealTimer;
    private readonly DispatcherTimer hideTimer;
    /// <summary>当前贴在哪条边，None 表示普通窗口。</summary>
    private DockEdge dockEdge = DockEdge.None;
    /// <summary>
    /// 展开态的矩形。必须单独记着，不能拿窄条的位置反推：左右贴边时窄条是沿竖直方向
    /// 居中摆的，从它反算展开位置每来回一次就偏 TabLength 与窗口高差的一半，窗口会越飘越远。
    /// </summary>
    private ScreenRect expandedRect;
    private bool collapsedToTab;
    private double bodyMinWidth;
    private double bodyMinHeight;
    private ResizeMode bodyResizeMode;
    /// <summary>动画终态。收尾时用它们把窗口写实，不必重新算一遍几何。</summary>
    private ScreenRect pendingTarget;
    private bool pendingCollapsed;
    /// <summary>动画起点尺寸。缩放比例按它算，窗口大小变了比例也得跟着变。</summary>
    private ScreenRect pendingRect;
    /// <summary>动画是否在跑。悬停计时靠它避让：动画途中再排一次就会打断自己。</summary>
    private bool transitioning;
    /// <summary>触摸/鼠标按下之后到抬起之前不启动收起计时：手指还按着就把窗口抽走最烦人。</summary>
    private bool pointerDown;

    public TranslateWindow(WidgetSettings settings, SettingsService settingsService)
    {
        InitializeComponent();
        this.settings = settings;
        this.settingsService = settingsService;
        // 翻译逻辑与 UI 解耦：服务只认字符串与取消令牌，可被测试工程直接链接。
        translateService = new TranslateService(
            System.IO.Path.Combine(settingsService.DataFolder, "translate-cache.json"),
            TranslateDictionary.LoadEmbedded());

        Left = settings.TranslateLeft;
        Top = settings.TranslateTop;
        Width = Math.Max(420, settings.TranslateWidth);
        Height = Math.Max(300, settings.TranslateHeight);
        expandedRect = new ScreenRect(Left, Top, Width, Height);
        bodyMinWidth = MinWidth;
        bodyMinHeight = MinHeight;
        bodyResizeMode = ResizeMode;
        TopmostToggle.IsChecked = settings.TranslateTopmost;
        Topmost = settings.TranslateTopmost;

        revealTimer = new DispatcherTimer { Interval = HoverRevealDelay };
        revealTimer.Tick += (_, _) =>
        {
            revealTimer.Stop();
            Reveal();
        };
        hideTimer = new DispatcherTimer { Interval = MouseLeaveHideDelay };
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            Collapse();
        };

        RestoreDockEdge();
        UpdateDirection(null);
        UpdateCharCount();
        UpdateHints();

        debounceTimer = new DispatcherTimer { Interval = DebounceInterval };
        debounceTimer.Tick += (_, _) =>
        {
            debounceTimer.Stop();
            _ = RunAsync();
        };
        // 任务栏与 Alt+Tab 都不出现。XAML 里的 ShowInTaskbar="False" 只负责前者：
        // 它清掉的是 WS_EX_APPWINDOW，而 Alt+Tab 的过滤看的是 WS_EX_TOOLWINDOW，
        // 所以必须在这里补上，否则窗口照样能从 Alt+Tab 切进来。
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            NativeMethods.UpdateExtendedStyle(handle, add: NativeMethods.WsExToolWindow, remove: 0);
        };
        Closing += TranslateWindow_Closing;
    }

    /// <summary>
    /// 记住上次贴在哪条边：只对齐位置，不收起——每次打开都是展开的，鼠标滑到才收。
    /// </summary>
    private void RestoreDockEdge()
    {
        dockEdge = ParseDockEdge(settings.TranslateDockEdge);
        if (dockEdge == DockEdge.None) return;
        var aligned = TranslateEdgeGeometry.Aligned(dockEdge, WorkArea(), Left, Top, Width, Height);
        Left = aligned.Left;
        Top = aligned.Top;
        expandedRect = new ScreenRect(aligned.Left, aligned.Top, Width, Height);
    }

    /// <summary>认不出来的配置值一律当普通窗口，别让一个坏字符串把窗口卡在屏幕外。</summary>
    private static DockEdge ParseDockEdge(string? value) => value switch
    {
        nameof(DockEdge.Left) => DockEdge.Left,
        nameof(DockEdge.Right) => DockEdge.Right,
        nameof(DockEdge.Top) => DockEdge.Top,
        nameof(DockEdge.Bottom) => DockEdge.Bottom,
        _ => DockEdge.None
    };

    /// <summary>
    /// 贴的是工作区而不是整块屏幕，窄边条才不会躲到任务栏后面去。
    /// 取不到就退回虚拟屏幕：横竖双屏拼起来的总尺寸虽然不精确，好过不贴。
    /// </summary>
    private ScreenRect WorkArea() => NativeMethods.TryGetWorkingArea(Left, Top, out var area)
        ? area
        : new ScreenRect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);

    /// <summary>主窗口换过配置对象后同步引用，避免关闭时把旧配置写回去覆盖新设置。</summary>
    public void UpdateSettings(WidgetSettings settings) => this.settings = settings;

    /// <summary>重建静态 XAML 文案，同时保留用户当前的翻译与窗口状态。</summary>
    public TranslateWindow RecreateForNewLanguage()
    {
        var resumeTranslation = (pending is not null || debounceTimer.IsEnabled) &&
            !string.IsNullOrWhiteSpace(InputBox.Text);
        // 新实例构造时会加载磁盘缓存快照；必须先把本实例的内存缓存落盘，
        // 否则两个实例各持一份新旧快照，之后写盘互相覆盖会丢词条。
        translateService.Flush();
        // 收起状态下 Left/Top 是窄条的位置，直接搬过去新窗口就只有窄条那么大。
        // 这里搬的是展开态的位置：切换语言不该把窗口缩掉。
        if (collapsedToTab) FinishTransition();
        var replacement = new TranslateWindow(settings, settingsService)
        {
            Left = expandedRect.Left,
            Top = expandedRect.Top,
            Width = expandedRect.Width,
            Height = expandedRect.Height,
            Topmost = Topmost
        };
        replacement.TopmostToggle.IsChecked = Topmost;
        replacement.restoringState = true;
        replacement.InputBox.Text = InputBox.Text;
        if (lastOutcome is not null && !resumeTranslation) replacement.ApplyOutcome(lastOutcome);
        else replacement.ResultBox.Text = ResultBox.Text;
        replacement.restoringState = false;
        replacement.UpdateCharCount();
        replacement.UpdateHints();
        replacement.UpdateDetectedLanguage();
        skipSettingsSaveOnClose = true;
        Close();
        replacement.Show();
        if (resumeTranslation) replacement.debounceTimer.Start();
        return replacement;
    }

    /// <summary>没有标题栏，顶栏空白处就是拖动区。拖完顺手看看是不是该贴边。</summary>
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        TryDock();
    }

    /// <summary>
    /// 展开态的矩形。展开中就用窗口此刻的真实位置——用户可能拖过、缩过，
    /// 记一份快照会在下次保存时把这些改动抹掉；只有收起来了才得回退去读记下的那份。
    /// </summary>
    private ScreenRect ExpandedRect() =>
        collapsedToTab ? expandedRect : new ScreenRect(Left, Top, Width, Height);

    /// <summary>窗口在屏幕上是不是真的露着脸。隐藏或最小化时别去动它的几何。</summary>
    private bool OnScreen => IsVisible && WindowState == WindowState.Normal;

    /// <summary>
    /// 窄条上按下：先展开再拖。
    ///
    /// 触屏上根本没有 MouseEnter，只靠悬停等于永远展不开，所以触摸直接当作展开意图。
    /// 展开完窗口就变大了，DragMove 会从窄条当前的位置起拖，正好是用户手指按下的地方。
    /// </summary>
    private void DockTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        // 先展开再拖：窄条只有 20px 宽，DragMove 从这个尺寸起拖会让整块 500px 窗口跟着手抖。
        if (collapsedToTab) Reveal();
        DragMove();
        expandedRect = TranslateEdgeGeometry.ExpandedFromTab(
            dockEdge, WorkArea(), new ScreenRect(Left, Top, Width, Height), expandedRect.Width, expandedRect.Height);
        // 先解除再展开：还挂着旧边的话，展开时会被 Align 拉回原来那条边，拖了个寂寞。
        Undock();
        Reveal();
        TryDock();
    }

    /// <summary>触屏点窄条：不等悬停那 120ms，碰一下就展开。</summary>
    private void DockTab_TouchDown(object sender, TouchEventArgs e)
    {
        pointerDown = true;
        if (collapsedToTab) Reveal();
        e.Handled = true;
    }

    /// <summary>正文里按下（触摸或鼠标）先按住不收起，等抬起再开始计时。</summary>
    private void BodyHost_TouchDown(object sender, TouchEventArgs e) => pointerDown = true;

    /// <summary>窄条被按住时也记一笔：展开之后手指还没松，此时窗口不该再收。</summary>
    private void DockTab_TouchMove(object sender, TouchEventArgs e) => pointerDown = true;

    /// <summary>抬起才真正开始算「离开了」。</summary>
    private void Window_PreviewTouchUp(object sender, TouchEventArgs e)
    {
        pointerDown = false;
        // 触摸没有悬停，指尖移出窗口不会触发 MouseLeave，展开后就再也不会收起来。
        // 这里补一次判定：光标已经不在窗口里才排收起计时，否则抬手就把窗口抽走了。
        if (!collapsedToTab && dockEdge != DockEdge.None && !IsPointerInsideWindow()) hideTimer.Start();
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e) => pointerDown = false;

    /// <summary>
    /// 光标此刻是否落在窗口矩形内。
    ///
    /// 用系统光标位置而不是 <c>Mouse.DirectlyOver</c>：触摸抬起时 WPF 已经把「悬停」状态
    /// 清掉了，直接问它只会得到 null，分不出「还在窗口上」和「已经移开」。
    /// </summary>
    private bool IsPointerInsideWindow() =>
        NativeMethods.TryGetCursorPosition(out var x, out var y) &&
        x >= Left && x < Left + Width &&
        y >= Top && y < Top + Height;

    /// <summary>顶栏按钮：贴到离得最近的那条边并收起，不管此刻离边多远。</summary>
    private void DockButton_Click(object sender, RoutedEventArgs e) => TryDock(force: true);

    /// <summary>拖完（或点了贴边按钮）判断要不要贴边。离得够近就贴上并收起，否则解除贴边。</summary>
    private void TryDock(bool force = false)
    {
        if (!OnScreen) return;
        var work = WorkArea();
        var hit = force
            ? TranslateEdgeGeometry.Nearest(Left, Top, Width, Height, work)
            : TranslateEdgeGeometry.Snap(Left, Top, Width, Height, work);
        if (hit.Edge == DockEdge.None)
        {
            Undock();
            return;
        }
        dockEdge = hit.Edge;
        settings.TranslateDockEdge = hit.Edge.ToString();
        settingsService.Save(settings);
        Collapse();
    }

    /// <summary>解除贴边，回到普通窗口。位置照旧，不动。</summary>
    private void Undock()
    {
        if (dockEdge == DockEdge.None) return;
        dockEdge = DockEdge.None;
        settings.TranslateDockEdge = nameof(DockEdge.None);
        settingsService.Save(settings);
    }

    /// <summary>
    /// 收成窄边条，几何与淡化一起动画过去。
    ///
    /// MinWidth/MinHeight 得先松掉：XAML 里写的 420/300 会让窗口根本缩不到窄条那么小，
    /// ResizeMode 也得关掉，否则 6px 的缩放热区会跟只有 20px 宽的窄条抢鼠标。
    ///
    /// collapsedToTab 在动画开始时就置位而不是结束时：动画途中鼠标又滑回来，
    /// Reveal 得能接得上，否则会在窄条已经缩到 20px 时突然跳成完整窗口。
    /// </summary>
    private void Collapse()
    {
        if (dockEdge == DockEdge.None || collapsedToTab) return;
        revealTimer.Stop();

        var work = WorkArea();
        // 还在展开动画中途就收到收起指令时，窗口尺寸是动画中间值，得用记下的展开矩形算落点。
        var from = ExpandedRect();
        var aligned = TranslateEdgeGeometry.Aligned(dockEdge, work, from.Left, from.Top, from.Width, from.Height);
        expandedRect = new ScreenRect(aligned.Left, aligned.Top, from.Width, from.Height);
        var rect = TranslateEdgeGeometry.Collapsed(
            dockEdge, work, expandedRect.Left, expandedRect.Top, expandedRect.Width, expandedRect.Height);

        MinWidth = 0;
        MinHeight = 0;
        ResizeMode = ResizeMode.NoResize;
        collapsedToTab = true;

        // 竖贴时把「译」字转 90°，不然一个横着的字会被压成一条。
        DockTabGlyph.RenderTransform = new RotateTransform(
            dockEdge is DockEdge.Left or DockEdge.Right ? 90 : 0);
        // 两块内容都要在动画前就位：WPF 不给 Collapsed 的元素测起点，中途切可见会闪一下。
        BodyHost.Visibility = Visibility.Visible;
        DockTab.Visibility = Visibility.Visible;
        // 收起时窄条就是全部界面，得能点。展开时相反，见 Reveal。
        DockTab.IsHitTestVisible = true;

        StartTransition(rect, collapsed: true);
    }

    /// <summary>从窄边条展开回完整窗口。译文、输入、状态都还在，只是被收起来过。</summary>
    private void Reveal()
    {
        if (!collapsedToTab) return;
        hideTimer.Stop();
        // 换过屏或挪过任务栏之后，记下的展开位置可能已经跑到屏幕外，夹回工作区再显示。
        var work = WorkArea();
        var spot = TranslateEdgeGeometry.Aligned(
            dockEdge, work, expandedRect.Left, expandedRect.Top, expandedRect.Width, expandedRect.Height);
        expandedRect = new ScreenRect(spot.Left, spot.Top, expandedRect.Width, expandedRect.Height);

        MinWidth = bodyMinWidth;
        MinHeight = bodyMinHeight;
        ResizeMode = bodyResizeMode;
        collapsedToTab = false;
        BodyHost.Visibility = Visibility.Visible;
        DockTab.Visibility = Visibility.Visible;
        // 根因就在这：窄条是 Stretch 铺满窗口的，展开动画期间它压在正文上面。
        // 窗口在光标底下撑开的一瞬间命中测试落到窄条上，正文会抛一次 MouseLeave，
        // 收起计时随之开跑 —— 于是往顶栏移鼠标窗口就塌。展开时窄条正在淡出，没人需要点它，
        // 直接让它不参与命中测试，正文才拿得到鼠标。
        DockTab.IsHitTestVisible = false;

        StartTransition(expandedRect, collapsed: false);
    }

    /// <summary>
    /// 收展动画。窗口几何与两块内容的缩放、淡化在同一条时间线上跑，动画结束后落一次终态。
    ///
    /// 几何用 <see cref="Window.Left"/> 等属性的动画而不是 LayoutTransform 平移：窗口本身要真的
    /// 变大变小，否则收起到的那 20px 窄条会是一块挡在屏幕上的透明死区，鼠标进不来。
    /// </summary>
    private void StartTransition(ScreenRect target, bool collapsed)
    {
        // 先摘掉上一轮还挂着的动画：它带着旧的终值继续按住属性，新动画就压不上去。
        StopTransition();
        pendingTarget = target;
        pendingCollapsed = collapsed;
        pendingRect = expandedRect;
        transitioning = true;
        var duration = collapsed ? CollapseDuration : RevealDuration;
        // 展开用减速进场：起步快、收尾慢，手指离开窗口时动画已经基本走完，不会看着窗口还在追。
        var easing = new CubicEase { EasingMode = collapsed ? EasingMode.EaseIn : EasingMode.EaseOut };

        // 逐条 BeginAnimation，不灌进 Storyboard。Storyboard 靠名字找目标，
        // 上一轮动画还按着同一个属性时，新一轮 Begin 会因名字失效而静默不动，窗口僵在中间尺寸；
        // 逐条挂则各管各的，中途反向能立刻从当前值接管。
        Animate(this, Window.LeftProperty, target.Left, duration, easing);
        Animate(this, Window.TopProperty, target.Top, duration, easing);
        Animate(this, Window.WidthProperty, target.Width, duration, easing);
        Animate(this, Window.HeightProperty, target.Height, duration, easing);
        // 正文缩到窄条的比例并淡出，窄条反向。不设 From，由 WPF 取当前值，
        // 这样动画途中反向时是从当前值接续，而不是从端点跳回去。
        var scale = TranslateEdgeGeometry.CollapsedScale(
            dockEdge, pendingRect.Width, pendingRect.Height);
        Animate(BodyScale, ScaleTransform.ScaleXProperty, collapsed ? scale.ScaleX : 1d, duration, easing);
        Animate(BodyScale, ScaleTransform.ScaleYProperty, collapsed ? scale.ScaleY : 1d, duration, easing);
        Animate(BodyHost, UIElement.OpacityProperty, collapsed ? 0d : 1d, duration, easing);
        Animate(DockTabScale, ScaleTransform.ScaleXProperty, collapsed ? 1d : 1d / scale.ScaleX, duration, easing);
        Animate(DockTabScale, ScaleTransform.ScaleYProperty, collapsed ? 1d : 1d / scale.ScaleY, duration, easing);
        Animate(DockTab, UIElement.OpacityProperty, collapsed ? 1d : 0d, duration, easing, FinishTransition);
    }

    /// <summary>
    /// 在 <paramref name="element"/> 的一个属性上挂一条动画。
    /// 不设 From，WPF 会取属性当前值作起点，中途反向时因此从动画当前位置接续而不会跳。
    /// </summary>
    private static void Animate(
        object element, DependencyProperty property, double to,
        TimeSpan duration, IEasingFunction easing, Action? completed = null)
    {
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = duration,
            EasingFunction = easing,
            // FillBehavior.Stop：动画完就把控制权还给代码。留着 HoldEnd 的话，
            // 被中途打断的旧动画会继续按住同一个属性，窗口会僵在中间尺寸。
            FillBehavior = FillBehavior.Stop
        };
        if (completed is not null) animation.Completed += (_, _) => completed();
        switch (element)
        {
            case UIElement ui:
                ui.BeginAnimation(property, animation);
                break;
            case Animatable animatable:
                animatable.BeginAnimation(property, animation);
                break;
        }
    }

    /// <summary>
    /// 把还挂在身上的属性动画全部摘掉，回到代码直接赋值的状态。
    ///
    /// 同一个属性连摘两次是有原因的：<c>BeginAnimation(prop, null)</c> 只停掉该属性上
    /// 最靠前的那一条动画，中途反向时遗留的旧动画仍会继续按住属性，后面的赋值就被无视，
    /// 窗口会僵在中间尺寸。两轮足以清掉一次反向留下的残留。
    /// </summary>
    private void StopTransition()
    {
        foreach (var property in AnimatedProperties)
        {
            BeginOne(this, property);
            foreach (var element in new UIElement[] { BodyHost, DockTab }) BeginOne(element, property);
            foreach (var transform in new ScaleTransform[] { BodyScale, DockTabScale }) BeginOne(transform, property);
        }
    }

    /// <summary>
    /// 摘掉一个对象某个属性上的动画，摘两次。
    ///
    /// UIElement 与 Animatable 是两条独立的继承线（窗口、Border 走前者，两个 ScaleTransform 走后者），
    /// 各自定义了 BeginAnimation，没有公共基类能一次遍历，所以这里分派。
    /// 连摘两次是因为单次只停掉最靠前的那一条动画，中途反向留下的旧动画仍会按住属性。
    /// </summary>
    private static void BeginOne(object element, DependencyProperty property)
    {
        switch (element)
        {
            case UIElement ui:
                ui.BeginAnimation(property, null);
                ui.BeginAnimation(property, null);
                break;
            case Animatable animatable:
                animatable.BeginAnimation(property, null);
                animatable.BeginAnimation(property, null);
                break;
        }
    }

    private static readonly DependencyProperty[] AnimatedProperties =
    {
        Window.LeftProperty, Window.TopProperty, Window.WidthProperty, Window.HeightProperty,
        UIElement.OpacityProperty, ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty
    };

    /// <summary>动画收尾：把终态写实，顺手把不参与动画的元素收干净。</summary>
    private void FinishTransition()
    {
        transitioning = false;
        StopTransition();
        var target = pendingTarget;
        Width = target.Width;
        Height = target.Height;
        Left = target.Left;
        Top = target.Top;

        var scale = TranslateEdgeGeometry.CollapsedScale(dockEdge, pendingRect.Width, pendingRect.Height);
        BodyScale.ScaleX = pendingCollapsed ? scale.ScaleX : 1d;
        BodyScale.ScaleY = pendingCollapsed ? scale.ScaleY : 1d;
        DockTabScale.ScaleX = pendingCollapsed ? 1d : 1d / scale.ScaleX;
        DockTabScale.ScaleY = pendingCollapsed ? 1d : 1d / scale.ScaleY;
        BodyHost.Opacity = pendingCollapsed ? 0d : 1d;
        DockTab.Opacity = pendingCollapsed ? 1d : 0d;
        // 收起后正文彻底摘掉，免得它以全不透明挡在窄条底下继续吃鼠标。
        if (pendingCollapsed)
        {
            BodyHost.Visibility = Visibility.Collapsed;
            DockTab.IsHitTestVisible = true;
        }
        else
        {
            DockTab.Visibility = Visibility.Collapsed;
            // 展开到位后窄条虽然看不见了，仍要保持不参与命中测试：
            // 它是 Stretch 的，哪天又被摆成 Visible 就会重新盖住整窗抢鼠标。
            DockTab.IsHitTestVisible = false;
        }
    }

    private void DockTab_MouseEnter(object sender, MouseEventArgs e)
    {
        // 动画途中不排下一次：鼠标在收起过程中扫过窄条会立刻打断动画，来回抖。
        if (collapsedToTab && !transitioning) revealTimer.Start();
    }

    private void DockTab_MouseLeave(object sender, MouseEventArgs e) => revealTimer.Stop();

    private void BodyHost_MouseEnter(object sender, MouseEventArgs e) => hideTimer.Stop();

    /// <summary>
    /// 离开窗口才收起。事件只是提示，判断依据是光标此刻的真实位置。
    ///
    /// 之前只听 MouseLeave，结果往顶栏移鼠标窗口也会收：展开动画期间窄条 Stretch 铺满窗口，
    /// 撑开的瞬间命中测试落到窄条上，正文抛了一次假的 MouseLeave。
    /// 那时窄条已经 IsHitTestVisible=false 挡住了，判据也换成了光标位置，两道保险。
    /// </summary>
    private void BodyHost_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!ShouldAutoHide()) return;
        hideTimer.Start();
    }

    /// <summary>窗口该收起吗。收起中不算，按住不算，光标还在窗口里也不算。</summary>
    private bool ShouldAutoHide() =>
        TranslateEdgeGeometry.ShouldAutoHide(
            docked: dockEdge != DockEdge.None && !collapsedToTab,
            pointerDown: pointerDown,
            pointerInside: IsPointerInsideWindow());

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TranslateWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        debounceTimer.Stop();
        revealTimer.Stop();
        hideTimer.Stop();
        // 动画正跑到一半就关窗的话，终态得先落定，否则会把中间尺寸存进配置。
        if (transitioning) FinishTransition();
        CancelPending();
        if (!skipSettingsSaveOnClose)
        {
            // 存展开态：收起时 Width/Height 是窄条的大小，写进去下次开出来就只剩一条边了。
            var spot = ExpandedRect();
            settings.TranslateLeft = spot.Left;
            settings.TranslateTop = spot.Top;
            settings.TranslateWidth = spot.Width;
            settings.TranslateHeight = spot.Height;
            settings.TranslateTopmost = Topmost;
            settings.TranslateDockEdge = dockEdge.ToString();
            settingsService.Save(settings);
        }
        translateService.Flush();
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (restoringState) return;
        debounceTimer.Stop();
        CancelPending();
        lastOutcome = null;
        ResultBox.Text = "";
        StatusText.Text = "";
        copyTimer?.Stop();
        CopyButton.Content = Loc.TranslateCopy;
        UpdateCharCount();
        UpdateHints();
        UpdateDetectedLanguage();
        // 输入变化即废弃旧译文，请求只在停止输入 400ms 后发送。
        debounceTimer.Start();
    }

    private void UpdateDetectedLanguage()
    {
        var text = InputBox.Text.Trim();
        if (text.Length > TranslateService.MaxLength) text = text[..TranslateService.MaxLength];
        UpdateDirection(LanguageDetector.TargetOf(text));
        if (LanguageDetector.Detect(text) == TextLanguage.Mixed)
            DetectText.Text = Loc.TranslateMixedText;
    }

    /// <summary>译文是代码写进去的，只用来收放占位提示。</summary>
    private void ResultBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateHints();

    private void UpdateHints()
    {
        InputHint.Visibility = InputBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultHint.Visibility = ResultBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            debounceTimer.Stop();
            _ = RunAsync();
            e.Handled = true;
        }
    }

    private void RunButton_Click(object sender, RoutedEventArgs e)
    {
        debounceTimer.Stop();
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        CancelPending();
        ResultBox.Text = "";
        lastOutcome = null;
        var text = InputBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            ResultBox.Text = "";
            StatusText.Text = Loc.TranslateEmpty;
            UpdateDirection(null);
            return;
        }

        var cancellation = new CancellationTokenSource();
        pending = cancellation;
        StatusText.Text = Loc.TranslateBusy;
        try
        {
            var outcome = await translateService.TranslateAsync(
                text, settings.TranslateProvider, settings.TranslateOfflineFallback, cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            ApplyOutcome(outcome);
        }
        catch (OperationCanceledException)
        {
            // 新输入取代了本次请求，静默丢弃。
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested)
            {
                ResultBox.Text = "";
                StatusText.Text = $"{Loc.TranslateFailed}: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(pending, cancellation)) pending = null;
            cancellation.Dispose();
        }
    }

    private void CancelPending()
    {
        pending?.Cancel();
        pending = null;
    }

    private void ApplyOutcome(TranslateOutcome outcome)
    {
        UpdateDirection(outcome.Target);
        lastOutcome = outcome;
        switch (outcome.Status)
        {
            case TranslateStatus.Empty:
                ResultBox.Text = "";
                StatusText.Text = Loc.TranslateEmpty;
                return;
            case TranslateStatus.Unsupported:
                ResultBox.Text = "";
                StatusText.Text = Loc.TranslateUnsupported;
                return;
            case TranslateStatus.Failed:
                ResultBox.Text = "";
                StatusText.Text = Loc.TranslateFailed;
                return;
        }

        ResultBox.Text = outcome.Text ?? "";
        if (outcome.FromCache)
        {
            StatusText.Text = Loc.TranslateCached;
        }
        else if (outcome.IsOffline)
        {
            StatusText.Text = Loc.Fmt(Loc.TranslateStatusFormat, Loc.TranslateOfflineNote, outcome.ElapsedMs);
        }
        else
        {
            StatusText.Text = Loc.Fmt(Loc.TranslateStatusFormat, outcome.Source.ToString(), outcome.ElapsedMs);
        }
        if (outcome.Truncated) StatusText.Text = $"{StatusText.Text} · {Loc.Fmt(Loc.TranslateTooLong, TranslateService.MaxLength)}";
    }

    /// <summary>顶栏方向指示。方向永远是自动检测出来的，交换按钮只是把译文送回输入框再翻一次。</summary>
    private void UpdateDirection(TranslateTarget? target)
    {
        // target 为空表示还没识别出方向，默认按中译英显示。
        var targetIsEnglish = target != TranslateTarget.Chinese;
        var sourceName = targetIsEnglish ? Loc.TranslateLangChinese : Loc.TranslateLangEnglish;
        var targetName = targetIsEnglish ? Loc.TranslateLangEnglish : Loc.TranslateLangChinese;
        DirectionText.Text = Loc.Fmt(Loc.TranslateDirectionFormat, sourceName, targetName);
        DetectText.Text = target is null ? "" : Loc.Fmt(Loc.TranslateDetectFormat, targetName);
    }

    private void UpdateCharCount() =>
        CharCountText.Text = Loc.Fmt(Loc.TranslateCharCountFormat, InputBox.Text.Length, TranslateService.MaxLength);

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ResultBox.Text)) return;
        InputBox.Text = ResultBox.Text;
        debounceTimer.Stop();
        _ = RunAsync();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ResultBox.Text)) return;
        try
        {
            Clipboard.SetText(ResultBox.Text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板被别的进程占住，直接放弃提示，不打断用户。
            return;
        }
        CopyButton.Content = Loc.TranslateCopied;
        copyTimer?.Stop();
        copyTimer = new DispatcherTimer { Interval = CopiedFeedback };
        copyTimer.Tick += (_, _) =>
        {
            copyTimer.Stop();
            CopyButton.Content = Loc.TranslateCopy;
        };
        copyTimer.Start();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        CancelPending();
        lastOutcome = null;
        InputBox.Text = "";
        debounceTimer.Stop();
        ResultBox.Text = "";
        StatusText.Text = "";
        UpdateDirection(null);
    }

    /// <summary>置顶开关：Topmost 即 WS_EX_TOPMOST，天然显示在普通窗口之上。</summary>
    private void TopmostToggle_Click(object sender, RoutedEventArgs e)
    {
        Topmost = TopmostToggle.IsChecked == true;
        settings.TranslateTopmost = Topmost;
        settingsService.Save(settings);
    }
}

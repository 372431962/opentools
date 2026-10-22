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
/// 拖到屏幕边缘会贴边并收成一块胶囊，点胶囊才展开（鼠标滑过只高亮，不再自己弹开）；
/// 更快的入口是 Ctrl+Alt+T：直接把剪贴板译掉，结果开成光标旁边一张小卡。
/// </summary>
public partial class TranslateWindow : Window
{
    /// <summary>停止输入多久后自动翻译。</summary>
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>“已复制”按钮文案保持多久。</summary>
    private static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(1.2);

    /// <summary>鼠标离开窗口后等这么久才收起。留一点余量，免得路过时抖一下就没了。</summary>
    private static readonly TimeSpan MouseLeaveHideDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>贴边展开时多久复核一次光标位置，作为 MouseLeave 失灵时的兜底。</summary>
    private static readonly TimeSpan PresenceCheckInterval = TimeSpan.FromMilliseconds(300);

    /// <summary>最后一次敲键之后多久内算「正在输入」。停手超过这么久，贴边窗口就该让路。</summary>
    private const long TypingGraceMs = 3000;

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
    private readonly DispatcherTimer hideTimer;
    /// <summary>
    /// 展开后盯着光标还在不在窗口里。MouseLeave 只是提示，不是保证——窗口被搬动、
    /// 收展动画把命中对象换掉、或干脆丢了那条事件时，光靠它就永远等不到收起。
    /// 只在「贴边 + 展开 + 光标进来过」时跑。
    /// </summary>
    private readonly DispatcherTimer presenceTimer;
    /// <summary>这次展开后光标有没有真的进过窗口。没进来过就不替用户收——人家可能还在托盘那儿。</summary>
    private bool pointerEntered;
    /// <summary>当前贴在哪条边，None 表示普通窗口。</summary>
    private DockEdge dockEdge = DockEdge.None;
    /// <summary>
    /// 展开态的矩形。必须单独记着，不能拿胶囊的位置反推：左右贴边时胶囊是沿竖直方向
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
    /// <summary>动画是否在跑。收起计时靠它避让：动画途中再排一次就会打断自己。</summary>
    private bool transitioning;
    /// <summary>触摸/鼠标按下之后到抬起之前不启动收起计时：手指还按着就把窗口抽走最烦人。</summary>
    private bool pointerDown;
    /// <summary>最后一次真正敲键的时刻（Environment.TickCount64）。只用来判断「是不是正在输入」。</summary>
    private long lastTypingTick;

    // ---- 正文拖动 ----
    /// <summary>按下时记下的起点，DIP。移动超过系统拖拽阈值才真的接管窗口。</summary>
    private Point dragStart;
    /// <summary>按下了但还没跨过拖拽阈值。这段时间里窗口不能被动一下就被拖走。</summary>
    private bool dragPending;

    public TranslateWindow(WidgetSettings settings, SettingsService settingsService)
    {
        InitializeComponent();
        this.settings = settings;
        this.settingsService = settingsService;
        // 翻译逻辑与 UI 解耦：服务只认字符串与取消令牌，可被测试工程直接链接。
        translateService = new TranslateService(
            System.IO.Path.Combine(settingsService.DataFolder, "translate-cache.json"),
            TranslateDictionary.LoadEmbedded());

        Width = Math.Max(420, settings.TranslateWidth);
        Height = Math.Max(300, settings.TranslateHeight);
        // 上次可能停在另一块已经拔掉的屏幕上，或配置里留着屏幕外坐标；
        // 直接照搬会让窗口“打开”在看不见的地方（用户表现为点了没反应）。
        var restored = ClampIntoVirtualScreen(settings.TranslateLeft, settings.TranslateTop, Width, Height);
        Left = restored.Left;
        Top = restored.Top;
        expandedRect = new ScreenRect(Left, Top, Width, Height);
        bodyMinWidth = MinWidth;
        bodyMinHeight = MinHeight;
        bodyResizeMode = ResizeMode;
        TopmostToggle.IsChecked = settings.TranslateTopmost;
        Topmost = settings.TranslateTopmost;

        hideTimer = new DispatcherTimer { Interval = MouseLeaveHideDelay };
        hideTimer.Tick += (_, _) =>
        {
            hideTimer.Stop();
            // 计时途中光标回来了、或者用户又开始敲字，就别收。
            if (ShouldAutoHide()) Collapse();
        };
        presenceTimer = new DispatcherTimer { Interval = PresenceCheckInterval };
        presenceTimer.Tick += (_, _) => CheckAutoHide();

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
    /// 把窗口送到用户眼前，供「⋯」菜单与托盘菜单的「翻译」调用。
    ///
    /// 光 <c>Show()</c> + <c>Activate()</c> 不够：点菜单项时本进程通常不是前台程序，
    /// Windows 的前台锁会让 Activate 什么也不做，窗口就留在挂件背后 —— 而翻译窗从 1.9.1 起
    /// 既不在任务栏也不在 Alt+Tab 里（默认位置还整个落在挂件矩形内），压在下面等于没打开。
    /// 临时置顶那一下走的是 SetWindowPos，不需要前台资格，Z 序一定抬得起来，抬完按原样退回。
    ///
    /// 已经开着的那个实例也要走这里：它可能停在已经拔掉的屏上，或者被收成了窄边条。
    /// </summary>
    public void Present()
    {
        if (!IsVisible) Show();
        // Reveal 内部会按当前工作区把展开位置对齐回去，窄条状态先还原成完整窗口。
        if (collapsedToTab) Reveal();
        else
        {
            var spot = ClampIntoVirtualScreen(Left, Top, Width, Height);
            if (Math.Abs(spot.Left - Left) > 0.5 || Math.Abs(spot.Top - Top) > 0.5)
            {
                Left = spot.Left;
                Top = spot.Top;
                expandedRect = new ScreenRect(Left, Top, Width, Height);
            }
        }
        // 从菜单/托盘打开是明确的「给我看」：光标这会儿多半还在托盘上，
        // 不能按上一次「进过窗口」的旧状态把它立刻收掉。等用户真移进来再重新监护。
        pointerEntered = false;
        presenceTimer.Stop();
        var wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = wasTopmost;
    }

    /// <summary>
    /// 把一块矩形的位置夹回虚拟屏幕，保证窗口至少整个露在屏内。
    /// 换显示器、拔掉副屏、配置里残留屏幕外坐标，都会让窗口开在看不见的地方。
    /// </summary>
    private static (double Left, double Top) ClampIntoVirtualScreen(double left, double top, double width, double height) =>
        (
            WindowPlacement.ClampPosition(left, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenWidth, width, 120),
            WindowPlacement.ClampPosition(top, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenHeight, height, 120)
        );

    /// <summary>
    /// 速译（Ctrl+Alt+T 走这里）：借本窗口的 TranslateService 发一次请求，
    /// 不碰输入框，也不打断窗口里在途的那次翻译。
    ///
    /// 之所以复用翻译窗的服务而不是另建一个：缓存只该有一份，两个实例各持一份内存快照，
    /// 落盘时会互相覆盖（见 <see cref="RecreateForNewLanguage"/>）。热键翻过的句子，
    /// 回头在窗口里翻同一句会直接命中缓存。服务里的缓存与熔断本来就是并发安全的。
    /// </summary>
    public Task<TranslateOutcome> QuickTranslateAsync(string text, CancellationToken token) =>
        translateService.TranslateAsync(text, settings.TranslateProvider, settings.TranslateOfflineFallback, token);

    /// <summary>把速译卡片上的原文交给输入框，后面交给既有的防抖与翻译流程。</summary>
    public void LoadSource(string text)
    {
        InputBox.Text = text;
        InputBox.Focus();
        InputBox.CaretIndex = InputBox.Text.Length;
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

    /// <summary>
    /// 没有标题栏，正文里所有不属于自己的地方都是拖动区；拖完顺手看看是不是该贴边。
    ///
    /// 挂在 BodyHost 上而不是顶栏上：顶栏只有 30px，用户凭手感往边上甩时经常抓到卡片、
    /// 留白或标签文字那里，那些地方拖不动窗口，表现就是"拖到边上不吸"。按下事件从子元素
    /// 冒泡到这里，输入框、按钮、开关这些控件会自己把 MouseLeftButtonDown 标成已处理，
    /// 所以点它们照常是选字和按压，不会被当成拖窗口。
    /// </summary>
    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        SettleTransition();
        // 不立刻 DragMove：正文整块都能拖之后，按住卡片留白、按住标签文字这些"只是想停一下"
        // 的动作也会拖走窗口。先记下起点并捕获鼠标，等真的拖过系统阈值再接管。
        dragStart = e.GetPosition(this);
        dragPending = true;
        // 捕到 BodyHost 而不是按下的那个子元素：移动事件都汇聚到这块拖动区上，
        // 判定只需要看一处，也不会因为起点是标签文字还是卡片留白而表现不一致。
        Mouse.Capture(BodyHost);
    }

    /// <summary>跨过系统拖拽阈值才算拖窗口；没跨过就是一次普通按压。</summary>
    private void DragArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (!dragPending || e.LeftButton != MouseButtonState.Pressed) return;
        var now = e.GetPosition(this);
        if (Math.Abs(now.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        EndDragCapture();
        TryDrag();
    }

    /// <summary>松手时还带着捕获就必须放掉，否则整窗的鼠标事件都会被判到这一块上。</summary>
    private void DragArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndDragCapture();

    private void EndDragCapture()
    {
        if (!dragPending) return;
        dragPending = false;
        if (Mouse.Captured == BodyHost) Mouse.Capture(null);
    }

    /// <summary>
    /// 接管窗口移动。
    ///
    /// <c>DragMove</c> 只允许在按住左键的按下/移动序列里调用，捕获刚放掉的这一瞬间正好满足；
    /// 但万一状态不巧（比如另一处已经先一步松开了捕获），它会抛 InvalidOperationException，
    /// 而不是安静地什么都不做。拖窗口失败不该让整个界面报错，这里吞掉。
    /// </summary>
    private void TryDrag()
    {
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        TryDock();
    }

    /// <summary>
    /// 拖动开始前沿用收展动画的终态把几何写实。
    ///
    /// <c>DragMove</c> 里 WPF 照旧跑嵌套的消息循环，动画一帧都没停：它每帧都在重写
    /// <c>Left/Top/Width/Height</c>，把窗口往动画目标拽。于是按住正在收放的窗口拖动会明显跟不住手，
    /// 松手后 <c>TryDock</c> 读到的还是动画那一刻的位置而不是用户的落点——吸边判定因此判错，
    /// 表现为同一套动作有时吸有时不吸。
    /// </summary>
    private void SettleTransition()
    {
        if (transitioning) FinishTransition();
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
    /// 胶囊上按下：只做一件事——展开。
    ///
    /// 1.9.7 在这里先展开再调 <c>DragMove</c>，结束时又走一遍 <c>TryDock</c>：窗口刚还原、
    /// 还咬在原边上，吸边判定立刻把它收回胶囊，表现就是点一下闪一下、根本展不开。
    /// 拖动留给展开后的正文（DragArea_*）：那里有系统拖拽阈值，判定也比 40px 宽的胶囊好做。
    /// 触屏没有 MouseEnter，这条路径同样承担「碰一下就展开」。
    /// </summary>
    private void DockTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // MouseLeftButtonDown 本来就是左键按下才会发的事件，不再二次检查 e.LeftButton：
        // 那一句只会让测试里 raise 的事件进不来，真鼠标上从来没有过区别。
        ExpandFromTab();
        e.Handled = true;
    }

    /// <summary>触屏点胶囊：不等别的，碰一下就展开。</summary>
    private void DockTab_TouchDown(object sender, TouchEventArgs e)
    {
        pointerDown = true;
        ExpandFromTab();
        e.Handled = true;
    }

    /// <summary>
    /// 从胶囊展开，并接上展开态的自动收起监护。
    /// 光标此刻就在胶囊上，所以直接算「进过窗口」——不用等一个可能不会来的 MouseEnter。
    /// </summary>
    private void ExpandFromTab()
    {
        Reveal();
        pointerEntered = true;
        presenceTimer.Start();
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
        // 这里补一次判定，判据与鼠标那条路径完全同一套（见 ShouldAutoHide）。
        if (ShouldAutoHide()) hideTimer.Start();
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e) => pointerDown = false;

    /// <summary>
    /// 光标此刻是否落在窗口矩形内。
    ///
    /// 用系统光标位置而不是 <c>Mouse.DirectlyOver</c>：触摸抬起时 WPF 已经把「悬停」状态
    /// 清掉了，直接问它只会得到 null，分不出「还在窗口上」和「已经移开」。
    /// 位置先换算成 DIP 再和窗口矩形比——系统给的是物理像素，不换算的话 150% 缩放下
    /// 光标明明在窗口里也会被判成离开，窗口随即自己收起。
    /// </summary>
    private bool IsPointerInsideWindow() =>
        NativeMethods.TryGetCursorDip(out var x, out var y, out _) &&
        x >= Left && x < Left + Width &&
        y >= Top && y < Top + Height;

    /// <summary>
    /// 顶栏「⇥」是明确的贴边动作：不管此刻离边多远，贴到最近的那条边并收成胶囊。
    /// 拖到边上自动吸附只是加速器，够不着边时这个按钮负责把事办成。
    ///
    /// 已经贴着边时这一按改成解除：原来点在胶囊状态下什么也不发生，
    /// 按钮看着就像坏了——贴边与解除本来就该是同一个开关的两面。
    /// </summary>
    private void DockButton_Click(object sender, RoutedEventArgs e)
    {
        if (dockEdge != DockEdge.None)
        {
            Undock();
            Reveal();
            return;
        }
        TryDock(force: true);
    }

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
    /// 收成边缘胶囊，几何与淡化一起动画过去。
    ///
    /// MinWidth/MinHeight 得先松掉：XAML 里写的 420/300 会让窗口根本缩不到胶囊那么小，
    /// ResizeMode 也得关掉，否则 6px 的缩放热区会跟只有 40px 宽的胶囊抢鼠标。
    ///
    /// collapsedToTab 在动画开始时就置位而不是结束时：动画途中鼠标又滑回来，
    /// Reveal 得能接得上，否则会在胶囊已经缩到 40px 时突然跳成完整窗口。
    /// </summary>
    private void Collapse()
    {
        if (dockEdge == DockEdge.None || collapsedToTab) return;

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
        // 收起来之后没有「光标离开」这回事了，监护停掉；等下次展开再重新接上。
        presenceTimer.Stop();
        hideTimer.Stop();

        // 竖贴时把「译」字转 90°，不然一个横着的字会被压成一条。
        DockTabGlyph.RenderTransform = new RotateTransform(
            dockEdge is DockEdge.Left or DockEdge.Right ? 90 : 0);
        // 两块内容都要在动画前就位：WPF 不给 Collapsed 的元素测起点，中途切可见会闪一下。
        BodyHost.Visibility = Visibility.Visible;
        DockTab.Visibility = Visibility.Visible;
        // 收起时胶囊就是全部界面，得能点。展开时相反，见 Reveal。
        DockTab.IsHitTestVisible = true;
        DockTabHover.Visibility = Visibility.Collapsed;

        StartTransition(rect, collapsed: true);
    }

    /// <summary>从边缘胶囊展开回完整窗口。译文、输入、状态都还在，只是被收起来过。</summary>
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
        // 换了块界面，「进过窗口」要重新算：Present 从托盘展开时光标可能还在屏幕另一头，
        // 这时候不能替用户把刚打开、他还没看的窗口收掉。
        pointerEntered = false;
        presenceTimer.Stop();
        BodyHost.Visibility = Visibility.Visible;
        DockTab.Visibility = Visibility.Visible;
        // 根因就在这：胶囊是 Stretch 铺满窗口的，展开动画期间它压在正文上面。
        // 窗口在光标底下撑开的一瞬间命中测试落到胶囊上，正文会抛一次 MouseLeave，
        // 收起计时随之开跑 —— 于是往顶栏移鼠标窗口就塌。展开时胶囊正在淡出，没人需要点它，
        // 直接让它不参与命中测试，正文才拿得到鼠标。
        DockTab.IsHitTestVisible = false;
        DockTabHover.Visibility = Visibility.Collapsed;

        StartTransition(expandedRect, collapsed: false);
    }

    /// <summary>
    /// 收展动画。窗口几何与两块内容的缩放、淡化在同一条时间线上跑，动画结束后落一次终态。
    ///
    /// 几何用 <see cref="Window.Left"/> 等属性的动画而不是 LayoutTransform 平移：窗口本身要真的
    /// 变大变小，否则收起到的那块 40px 胶囊会是一块挡在屏幕上的透明死区，鼠标进不来。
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

    /// <summary>
    /// 鼠标滑过胶囊只高亮，不再自动展开。
    ///
    /// 原来是悬停 120ms 就弹开：路过屏幕边缘（拖别的窗口、全屏看视频、鼠标甩到边角）
    /// 都会让翻译窗自己糊满半屏，而那时 20px 的目标本身也难命中。现在胶囊加宽到 40px，
    /// 点一下就是明确意图，高亮只负责告诉用户"这个能点"。
    /// </summary>
    private void DockTab_MouseEnter(object sender, MouseEventArgs e)
    {
        // 收起动画还在跑就别亮：中途扫过胶囊，亮一下又缩回去，看着像抽风。
        if (collapsedToTab && !transitioning) DockTabHover.Visibility = Visibility.Visible;
    }

    private void DockTab_MouseLeave(object sender, MouseEventArgs e) =>
        DockTabHover.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 鼠标回到正文就取消在跑的收起计时。离开只是「可能要收」，400ms 内又回来就不等了。
    /// 同时记下「光标进过窗口」，并接上展开态的存在性监护（见 CheckAutoHide）。
    /// </summary>
    private void BodyHost_MouseEnter(object sender, MouseEventArgs e)
    {
        hideTimer.Stop();
        if (dockEdge == DockEdge.None || collapsedToTab) return;
        pointerEntered = true;
        presenceTimer.Start();
    }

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

    /// <summary>
    /// 展开态的存在性监护，每 300ms 一次。
    ///
    /// 收起原来只听 BodyHost 的 MouseLeave：窗口搬动、命中对象被收展动画换掉、事件本身丢了，
    /// 都让窗口永远等不到收起，用户看到的就是「贴边了却不会自动缩回去」。
    /// 这里拿真实光标位置复核；MouseLeave 仍保留，作为少等 300ms 的快路径。
    /// </summary>
    private void CheckAutoHide()
    {
        if (dockEdge == DockEdge.None || collapsedToTab)
        {
            presenceTimer.Stop();
            return;
        }
        // 动画途中不判：几何还在变，光标坐标和窗口矩形对不上。
        if (transitioning || !pointerEntered) return;
        if (!ShouldAutoHide())
        {
            hideTimer.Stop();
            return;
        }
        if (!hideTimer.IsEnabled) hideTimer.Start();
    }

    /// <summary>窗口该收起吗。收起中不算，按住不算，光标还在窗口里不算，正在打字也不算。</summary>
    private bool ShouldAutoHide() =>
        TranslateEdgeGeometry.ShouldAutoHide(
            docked: dockEdge != DockEdge.None && !collapsedToTab,
            pointerDown: pointerDown,
            pointerInside: IsPointerInsideWindow(),
            typing: IsTypingRecently);

    /// <summary>
    /// 最近几秒真敲过键、且输入框还拿着焦点，才算「正在输入」。
    ///
    /// 1.9.7 用的是「输入框拿着焦点就绝不收起」。点一下输入框，焦点会一直留在那儿，
    /// 鼠标挪开、人已经去看别的窗口，窗口仍然赖在边上不收——用户看到的就是「没有自动收缩」。
    /// 改成看最近一次输入：停手超过 <see cref="TypingGraceMs"/> 毫秒，就让路。
    /// </summary>
    private bool IsTypingRecently =>
        InputBox.IsKeyboardFocused &&
        lastTypingTick != 0 &&
        Environment.TickCount64 - lastTypingTick < TypingGraceMs;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TranslateWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        debounceTimer.Stop();
        hideTimer.Stop();
        presenceTimer.Stop();
        // 动画正跑到一半就关窗的话，终态得先落定，否则会把中间尺寸存进配置。
        if (transitioning) FinishTransition();
        CancelPending();
        if (!skipSettingsSaveOnClose)
        {
            // 存展开态：收起时 Width/Height 是胶囊的大小，写进去下次开出来就只剩一条边了。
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
        // 真正动过输入框才算「正在输入」。刷新界面时的回填不算（见 restoringState）。
        lastTypingTick = Environment.TickCount64;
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

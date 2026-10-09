using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

    /// <summary>鼠标滑上窄边条后等这么久才展开。</summary>
    private static readonly TimeSpan HoverRevealDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>鼠标离开窗口后等这么久才收起。留一点余量，免得路过时抖一下就没了。</summary>
    private static readonly TimeSpan MouseLeaveHideDelay = TimeSpan.FromMilliseconds(400);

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
        var spot = ExpandedRect();
        var replacement = new TranslateWindow(settings, settingsService)
        {
            Left = spot.Left,
            Top = spot.Top,
            Width = spot.Width,
            Height = spot.Height,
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

    /// <summary>窄条上直接拖：拖到哪就从哪展开，再看落点要不要继续贴边。</summary>
    private void DockTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        expandedRect = TranslateEdgeGeometry.ExpandedFromTab(
            dockEdge, WorkArea(), new ScreenRect(Left, Top, Width, Height), expandedRect.Width, expandedRect.Height);
        // 先解除再展开：还挂着旧边的话，展开时会被 Align 拉回原来那条边，拖了个寂寞。
        Undock();
        Reveal();
        TryDock();
    }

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
    /// 收成窄边条。先按边对齐再缩小，贴住的那一侧因此始终咬在屏幕边缘上。
    ///
    /// MinWidth/MinHeight 得先松掉：XAML 里写的 420/300 会让窗口根本缩不到窄条那么小，
    /// ResizeMode 也得关掉，否则 6px 的缩放热区会跟只有 20px 宽的窄条抢鼠标。
    /// </summary>
    private void Collapse()
    {
        if (dockEdge == DockEdge.None || collapsedToTab) return;
        revealTimer.Stop();

        var work = WorkArea();
        var aligned = TranslateEdgeGeometry.Aligned(
            dockEdge, work, Left, Top, Width, Height);
        expandedRect = new ScreenRect(aligned.Left, aligned.Top, Width, Height);
        var rect = TranslateEdgeGeometry.Collapsed(
            dockEdge, work, expandedRect.Left, expandedRect.Top, expandedRect.Width, expandedRect.Height);

        MinWidth = 0;
        MinHeight = 0;
        ResizeMode = ResizeMode.NoResize;
        Width = rect.Width;
        Height = rect.Height;
        // 尺寸改完再落位：靠右边/下边锚定时，先缩尺寸会顺带把那一侧也拽走。
        Left = rect.Left;
        Top = rect.Top;

        BodyHost.Visibility = Visibility.Collapsed;
        DockTab.Visibility = Visibility.Visible;
        // 竖贴时把「译」字转 90°，不然一个横着的字会被压成一条。
        DockTabGlyph.RenderTransform = new RotateTransform(
            dockEdge is DockEdge.Left or DockEdge.Right ? 90 : 0);
        collapsedToTab = true;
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

        DockTab.Visibility = Visibility.Collapsed;
        BodyHost.Visibility = Visibility.Visible;
        MinWidth = bodyMinWidth;
        MinHeight = bodyMinHeight;
        ResizeMode = bodyResizeMode;
        collapsedToTab = false;
        // 尺寸、位置和最小尺寸的恢复顺序不能换：MinWidth 还压着的时候先改 Width 会被弹回去，
        // collapsedToTab 也得先落false，否则下面读窗口真实位置时拿到的还是窄条。
        Width = expandedRect.Width;
        Height = expandedRect.Height;
        Left = expandedRect.Left;
        Top = expandedRect.Top;
    }

    private void DockTab_MouseEnter(object sender, MouseEventArgs e)
    {
        if (collapsedToTab) revealTimer.Start();
    }

    private void DockTab_MouseLeave(object sender, MouseEventArgs e) => revealTimer.Stop();

    private void BodyHost_MouseLeave(object sender, MouseEventArgs e)
    {
        // 没贴边的窗口没什么可收的，别白跑一个计时器。
        if (collapsedToTab || dockEdge == DockEdge.None) return;
        hideTimer.Start();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TranslateWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        debounceTimer.Stop();
        revealTimer.Stop();
        hideTimer.Stop();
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

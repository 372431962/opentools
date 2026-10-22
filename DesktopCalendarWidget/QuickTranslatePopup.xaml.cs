using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace DesktopCalendarWidget;

/// <summary>
/// Ctrl+Alt+T 的结果卡：贴在光标旁边的一张小卡片，读完自己淡走。
///
/// 它不是翻译窗的缩小版，只承担「看一眼」这一件事。要改原文、要留着对照，
/// 都交给点击展开的翻译窗——所以这里没有输入框，也不参与 Alt+Tab 和任务栏。
/// </summary>
public partial class QuickTranslatePopup : Window
{
    /// <summary>译文出来后卡片停留多久。读一段话要两三秒，再短就变成靠运气看清。</summary>
    private static readonly TimeSpan ResultVisible = TimeSpan.FromSeconds(6);

    /// <summary>空剪贴板这类没内容可读的消息，早点让路。</summary>
    private static readonly TimeSpan MessageVisible = TimeSpan.FromSeconds(3);

    /// <summary>等结果的上限。在线接口单个最坏 5 秒，两个依次降级再加裕量；超过就当它不会来了。</summary>
    private static readonly TimeSpan BusyDeadline = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(160);

    /// <summary>「已复制」文案保持多久。</summary>
    private static readonly TimeSpan CopiedFeedback = TimeSpan.FromSeconds(1.2);

    private readonly DispatcherTimer dismissTimer;
    private DispatcherTimer? copyTimer;

    /// <summary>当前这张卡片是译文还是提示，决定移开鼠标后站多久。</summary>
    private bool hasResult;

    private string lastTranslation = "";

    /// <summary>卡片所在那块屏的工作区（DIP）。结果出来后卡片会长高，靠它把越界的一截夹回来。</summary>
    private ScreenRect work;

    private bool dismissing;

    /// <summary>淡出开始了但还没关窗。这段时间里卡片还算 IsVisible，调用方得能分辨出来。</summary>
    public bool IsDismissing => dismissing;

    /// <summary>卡片上正在展示的原文。决定「再按一次热键」要不要带着这句话去开翻译窗。</summary>
    public string SourceText { get; private set; } = "";

    /// <summary>点卡片正文：把原文交给调用方去展开完整窗口。按钮自己吃掉点击，不会走到这里。</summary>
    public event Action<string>? ExpandRequested;

    public QuickTranslatePopup()
    {
        InitializeComponent();
        dismissTimer = new DispatcherTimer();
        dismissTimer.Tick += (_, _) =>
        {
            dismissTimer.Stop();
            FadeOut();
        };
        // 卡片不抢激活（ShowActivated=false），键盘焦点多半还留在别的应用里，
        // 所以 Esc 只在卡片被点过、拿到焦点之后才收得到——它是补充出口，不是主出口。
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Dismiss();
        };
        // 热键弹出来的一张卡片不该能从 Alt+Tab 切进来。ShowInTaskbar=false 只清 WS_EX_APPWINDOW，
        // Alt+Tab 看的是 WS_EX_TOOLWINDOW，得显式补上，原因同 TranslateWindow。
        SourceInitialized += (_, _) => NativeMethods.UpdateExtendedStyle(
            new WindowInteropHelper(this).Handle, add: NativeMethods.WsExToolWindow, remove: 0);
    }

    /// <summary>
    /// 先把卡片亮出来、状态写着「翻译中」，再等结果。
    ///
    /// 等在线接口返回才显示看着更干净，但最坏那 5 秒里屏幕上什么都没有，
    /// 用户得到的体验就是「热键按了没反应」——这正是翻译窗刚踩过的坑。
    /// </summary>
    public void Present(string source)
    {
        SourceText = source;
        SourceLine.Text = source;
        ResultText.Text = "";
        StatusText.Text = Loc.TranslateBusy;
        CopyButton.Visibility = Visibility.Collapsed;
        ResultScroll.Visibility = Visibility.Collapsed;
        CopyButton.Content = Loc.TranslateCopy;
        dismissing = false;
        hasResult = false;
        Opacity = 0;
        Place();
        Show();
        // 卡片高度是 SizeToContent 出来的，只有实测才知道；先按量到的尺寸摆一次。
        // 这一帧还是全透明，修正过程看不见。
        UpdateLayout();
        Place();
        FadeIn();
        StartDismiss(BusyDeadline);
    }

    /// <summary>译文出来了。status 是「离线词典 · 3ms」这类来源说明，复用翻译窗那一套文案。</summary>
    public void ShowResult(string translated, string status)
    {
        lastTranslation = translated;
        hasResult = true;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        ResultText.Text = translated;
        StatusText.Text = status;
        ResultScroll.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        UpdateLayout();
        ClampIntoWorkArea();
        // 鼠标已经停在卡片上准备读，就别再倒计时，等人移开再说。
        if (!Card.IsMouseOver) StartDismiss(ResultVisible);
    }

    /// <summary>没得译的情形：剪贴板是空的、或读不到。用正文字号但压成灰色，它不是译文。</summary>
    public void ShowMessage(string message)
    {
        lastTranslation = "";
        hasResult = false;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "MutedInk");
        ResultText.Text = message;
        StatusText.Text = "";
        ResultScroll.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Collapsed;
        UpdateLayout();
        ClampIntoWorkArea();
        if (!Card.IsMouseOver) StartDismiss(MessageVisible);
    }

    /// <summary>立刻收掉，不播淡出。展开成完整窗口时用：旧卡片还杵在那儿会像开了两个东西。</summary>
    public void Dismiss()
    {
        if (dismissing) return;
        dismissing = true;
        dismissTimer.Stop();
        Close();
    }

    private void FadeOut()
    {
        if (dismissing) return;
        dismissing = true;
        var animation = new DoubleAnimation(0d, FadeDuration) { FillBehavior = FillBehavior.Stop };
        animation.Completed += (_, _) =>
        {
            Opacity = 0;
            Close();
        };
        BeginAnimation(OpacityProperty, animation);
    }

    private void FadeIn()
    {
        var animation = new DoubleAnimation(1d, FadeDuration) { FillBehavior = FillBehavior.Stop };
        animation.Completed += (_, _) => Opacity = 1;
        BeginAnimation(OpacityProperty, animation);
    }

    private void StartDismiss(TimeSpan interval)
    {
        dismissTimer.Interval = interval;
        dismissTimer.Stop();
        dismissTimer.Start();
    }

    /// <summary>
    /// 落位。光标坐标与那块屏的工作区都得先从物理像素换成 DIP，
    /// 150% 缩放上不换算会偏出小半屏；读不到光标（非 Windows，或测试里根本没有指针）
    /// 就退回工作区右下角，卡片照样完整可见。
    /// </summary>
    private void Place()
    {
        double x;
        double y;
        if (NativeMethods.TryGetCursorDip(out var cursorX, out var cursorY, out var area))
        {
            x = cursorX;
            y = cursorY;
            work = area.Width > 0 && area.Height > 0 ? area : SystemWorkArea();
        }
        else
        {
            work = SystemWorkArea();
            x = work.Right - CursorPlacement.DefaultGap - Width;
            y = work.Bottom - CursorPlacement.DefaultGap - Height;
        }
        var spot = CursorPlacement.Near(
            x, y,
            ActualWidth > 0 ? ActualWidth : Width,
            ActualHeight > 0 ? ActualHeight : Height,
            work);
        Left = spot.Left;
        Top = spot.Top;
    }

    /// <summary>结果出来后卡片长高了，只在真要越界时把越出去那一截夹回来，不重算落点。</summary>
    private void ClampIntoWorkArea()
    {
        if (work.Width <= 0 || work.Height <= 0) return;
        Left = WindowPlacement.ClampPosition(Left, work.Left, work.Width, ActualWidth, 0);
        Top = WindowPlacement.ClampPosition(Top, work.Top, work.Height, ActualHeight, 0);
    }

    private static ScreenRect SystemWorkArea()
    {
        var area = SystemParameters.WorkArea;
        return new ScreenRect(area.X, area.Y, area.Width, area.Height);
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(lastTranslation)) return;
        try
        {
            Clipboard.SetText(lastTranslation);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板被别的进程占住：不弹错，用户再按一次热键就是。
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

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Dismiss();

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        ExpandRequested?.Invoke(SourceText);

    private void Card_MouseEnter(object sender, MouseEventArgs e) => dismissTimer.Stop();

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        if (dismissing) return;
        StartDismiss(hasResult ? ResultVisible : MessageVisible);
    }
}

using DesktopCalendarWidget;
using DesktopCalendarWidget.Translate;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

/// <summary>
/// 窗口级冒烟：XAML 里的 StaticResource 和自定义模板是运行时才解析的，
/// 编译通过不代表窗口能建起来。这里把设置窗、翻译窗和主挂件真正实例化并跑一轮布局，
/// 设置窗还要逐个切页，确保每个分组的内容都能加载。
/// </summary>
internal static class WindowSmoke
{
    internal static void Run(Action<string, Action> run, Application app)
    {
        run("settings window loads every section", () =>
        {
            var window = new SettingsWindow(new WidgetSettings(), [], null)
            {
                Left = -4000,
                Top = -4000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                var tabs = FindDescendants<TabControl>(window).FirstOrDefault();
                Program.Require(tabs is not null, "settings window has no section navigation");
                Program.Require(tabs!.Items.Count >= 9, $"settings window only has {tabs.Items.Count} sections");
                // 每个分组切过去时顺手收集，最后停在「本地数据」页时那里本来就没有下拉框。
                var combos = new List<ComboBox>();
                for (var i = 0; i < tabs.Items.Count; i++)
                {
                    tabs.SelectedIndex = i;
                    window.UpdateLayout();
                    Program.Require(tabs.SelectedIndex == i, $"could not select settings section {i}");
                    combos.AddRange(FindDescendants<ComboBox>(window));
                    if (i == 2)
                    {
                        // 天气页内容最长，顺便验证内容区确实可滚、滚轮行为已挂上。
                        var scroller = FindDescendants<ScrollViewer>(window).FirstOrDefault();
                        Program.Require(scroller is not null, "settings section has no scroll viewer");
                        Program.Require(SmoothScroll.GetIsEnabled(scroller!), "settings scroll viewer is not using smooth scrolling");
                        Program.Require(scroller!.ScrollableHeight > 0, "weather section should be taller than its viewport");
                        scroller.ScrollToVerticalOffset(60);
                        window.UpdateLayout();
                        Program.Require(scroller.VerticalOffset > 0, "settings section did not scroll");
                    }
                }
                Program.Require(combos.Count > 0, "settings window rendered no combo boxes");
                Program.Require(combos.All(c => c.Template is not null), "a combo box fell back to the default template");
                // 模板里少一个 PART_ 或 Popup 名字拼错，只有真正展开时才会暴露。
                var combo = combos[0];
                combo.IsDropDownOpen = true;
                window.UpdateLayout();
                Program.Require(combo.Template.FindName("PART_Popup", combo) is System.Windows.Controls.Primitives.Popup,
                    "the combo box template has no PART_Popup");
                combo.IsDropDownOpen = false;
            }
            finally
            {
                window.Close();
            }
        });

        run("the widget renders a month without text shadow effects", () =>
        {
            var window = new MainWindow();
            try
            {
                // Loaded 会读磁盘、拉天气、注册托盘，测试里不能 Show；直接驱动私有渲染方法。
                var render = typeof(MainWindow).GetMethod("RenderCalendar",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Program.Require(render is not null, "RenderCalendar method is missing");
                render!.Invoke(window, [false]);
                window.Measure(new Size(640, 940));
                window.Arrange(new Rect(0, 0, 640, 940));
                window.UpdateLayout();

                var grid = (Grid)window.FindName("CalendarGrid")!;
                Program.Require(grid.Children.Count >= 28, $"calendar only rendered {grid.Children.Count} cells");
                var memories = FindDescendants<System.Windows.FrameworkElement>(grid)
                    .Select(e => e.Effect).OfType<System.Windows.Media.Effects.DropShadowEffect>().Count();
                Program.Require(memories == 0, $"{memories} calendar elements still carry a per-text drop shadow");
            }
            finally
            {
                // 不 Close：MainWindow_Closing 会把 Left/Top（从未显示时是 NaN）写进用户配置。
                // 这个窗口自始至终没有 Show，不占用桌面资源。
            }
        });

        run("date picker exposes the parts WPF looks up by name", () =>
        {
            var host = new Window
            {
                Width = 320,
                Height = 200,
                Left = -4000,
                Top = -4000,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = new DatePicker { Width = 170, SelectedDate = new DateTime(2026, 10, 21) }
            };
            try
            {
                host.Show();
                host.UpdateLayout();
                var picker = (DatePicker)host.Content;
                Program.Require(picker.Template.FindName("PART_TextBox", picker) is System.Windows.Controls.Primitives.DatePickerTextBox,
                    "the date picker template has no PART_TextBox");
                Program.Require(picker.Template.FindName("PART_Button", picker) is Button,
                    "the date picker template has no PART_Button");
                Program.Require(picker.Template.FindName("PART_Popup", picker) is System.Windows.Controls.Primitives.Popup,
                    "the date picker template has no PART_Popup");
                picker.IsDropDownOpen = true;
                host.UpdateLayout();
                Program.Require(picker.IsDropDownOpen, "the date picker calendar did not open");
            }
            finally
            {
                host.Close();
            }
        });

        run("translate window loads and avoids off-screen saved positions", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke");
            var settings = new WidgetSettings { TranslateLeft = -4000, TranslateTop = -4000 };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowInTaskbar = false,
                ShowActivated = false
            };
            try
            {
                // 构造函数必须把屏幕外的存档位置夹回可见区域，否则用户会以为窗口没打开。
                var left = SystemParameters.VirtualScreenLeft;
                var top = SystemParameters.VirtualScreenTop;
                var right = left + SystemParameters.VirtualScreenWidth;
                var bottom = top + SystemParameters.VirtualScreenHeight;
                Program.Require(window.Left >= left - 0.5 && window.Left + window.Width <= right + 0.5,
                    $"translate window restored horizontally off-screen at {window.Left}");
                Program.Require(window.Top >= top - 0.5 && window.Top + window.Height <= bottom + 0.5,
                    $"translate window restored vertically off-screen at {window.Top}");

                // 验证模板时仍然把测试窗口挪到屏幕外，避免在用户桌面上闪一下。
                window.Left = -4000;
                window.Top = -4000;
                window.Show();
                window.UpdateLayout();
                var input = (TextBox)window.FindName("InputBox")!;
                var run = (Button)window.FindName("RunButton")!;
                Program.Require(input.Template is not null, "translate input has no template");
                Program.Require(Equals(run.Style, window.TryFindResource("PrimaryButton")),
                    "the run button is not using PrimaryButton");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("present raises the translate window over the widget", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-present");
            var widget = new Window
            {
                Left = -4000,
                Top = -4000,
                Width = 640,
                Height = 940,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            // 贴左边并收成过窄条的情形：Present 得先还原成完整窗口，只把 20px 边条抬起来等于没开。
            // DockEdge 是 app 内部的枚举，测试程序集看不到，这里按 ParseDockEdge 认的字符串写。
            var settings = new WidgetSettings
            {
                TranslateLeft = -3900,
                TranslateTop = -3900,
                TranslateDockEdge = "Left"
            };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                // Present 会把屏幕外的位置夹回屏内，这是要验的行为本身，改不了。
                // 所以让窗口全透明：Z 序照样排，但不会在用户桌面上拍出一块窗口。
                Opacity = 0
            };
            try
            {
                widget.Show();
                window.Show();
                widget.UpdateLayout();
                window.UpdateLayout();
                var widgetHandle = new WindowInteropHelper(widget).Handle;
                var windowHandle = new WindowInteropHelper(window).Handle;
                Program.Require(widgetHandle != System.IntPtr.Zero && windowHandle != System.IntPtr.Zero,
                    "test windows have no handle yet");

                // 复刻点「翻译」那一刻的层序：前台是挂件，翻译窗压在它底下。
                SetWindowPos(widgetHandle, System.IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
                Program.Require(ZRank(widgetHandle) < ZRank(windowHandle),
                    "fixture could not put the widget above the translate window");

                window.Present();
                Program.Require(ZRank(windowHandle) < ZRank(widgetHandle),
                    "Present() left the translate window behind the widget, so the user sees nothing");

                typeof(TranslateWindow).GetMethod("Collapse", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null);
                window.Present();
                var stillCollapsed = (bool)typeof(TranslateWindow)
                    .GetField("collapsedToTab", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(window)!;
                Program.Require(!stillCollapsed, "Present() left a docked window as the edge tab");
            }
            finally
            {
                window.Close();
                widget.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("hovering the collapsed pill only highlights it", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-pill");
            var settings = new WidgetSettings
            {
                TranslateLeft = -3900,
                TranslateTop = -3900,
                TranslateDockEdge = "Left"
            };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                Invoke(window, "Collapse");
                Invoke(window, "FinishTransition");
                // 收起把窗口搬回了真实屏幕边上，立刻按回屏幕外，别在桌面上留一块按不动的死区。
                window.Left = -4000;
                window.Top = -4000;

                var pill = (FrameworkElement)window.FindName("DockTab")!;
                var hover = (FrameworkElement)window.FindName("DockTabHover")!;
                Program.Require(hover.Visibility == Visibility.Collapsed, "the pill starts out already highlighted");

                // 悬停是 direct event，测试里只可能自己 raise：真鼠标不会去划用户的屏幕边缘。
                Hover(pill, UIElement.MouseEnterEvent);
                Program.Require(hover.Visibility == Visibility.Visible, "sliding over the pill gave no feedback at all");
                Program.Require((bool)Field(window, "collapsedToTab"),
                    "sliding over the pill expanded the window — the exact old behaviour this replaces");
                Hover(pill, UIElement.MouseLeaveEvent);
                Program.Require(hover.Visibility == Visibility.Collapsed, "the highlight stayed on after leaving the pill");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("the dock button is a two-way switch", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-dock");
            var settings = new WidgetSettings { TranslateLeft = -4000, TranslateTop = -4000 };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                var dock = (Button)window.FindName("DockButton")!;

                // 顶栏那颗 ⇥ 是明确意图：窗口摆在哪儿都该贴上去，不该因为离边远就毫无反应。
                Click(dock);
                var edge = Field(window, "dockEdge").ToString();
                Program.Require(edge != "None", "the dock button did nothing from the middle of the desk");
                Program.Require((bool)Field(window, "collapsedToTab"), "docking left the window expanded");
                Program.Require(settings.TranslateDockEdge == edge,
                    $"the new edge was not persisted (settings say {settings.TranslateDockEdge})");
                Invoke(window, "FinishTransition");
                window.Left = -4000;
                window.Top = -4000;

                // 已经贴着边时再按一次改成解除。收起状态下原来的实现什么都不做，按钮看着像坏了。
                Click(dock);
                Program.Require(Field(window, "dockEdge").ToString() == "None", "the second press did not undock");
                Program.Require(!(bool)Field(window, "collapsedToTab"), "undock left the window as a pill");
                Program.Require(settings.TranslateDockEdge == "None", "undock left the edge in the settings");
                Invoke(window, "FinishTransition");
                window.Left = -4000;
                window.Top = -4000;
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("quick translate borrows the window's service and leaves its boxes alone", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-quick");
            // 离线词典结果确定，测试绝不碰网络。
            var settings = new WidgetSettings
            {
                TranslateProvider = "offline",
                TranslateOfflineFallback = false
            };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Left = -4000;
                window.Top = -4000;
                window.Show();
                window.UpdateLayout();
                var outcome = Await(window.QuickTranslateAsync("你好", CancellationToken.None));
                Program.Require(outcome.Status == TranslateStatus.Ok, $"quick translate returned {outcome.Status}");
                Program.Require(outcome.Text == "hello", $"the offline dictionary said \"{outcome.Text}\"");
                Program.Require(outcome.IsOffline, "an offline result has to be marked offline for the card's wording");

                // 热键借用的是这个窗口唯一的翻译服务，但用户桌上的输入框和译文不能跟着被顶掉。
                Program.Require(string.IsNullOrEmpty(((TextBox)window.FindName("InputBox")!).Text),
                    "quick translate wrote into the input box");
                Program.Require(string.IsNullOrEmpty(((TextBox)window.FindName("ResultBox")!).Text),
                    "quick translate wrote into the result box");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("a quick card hands its source text to the input box", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-source");
            var settings = new WidgetSettings { TranslateProvider = "offline" };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Left = -4000;
                window.Top = -4000;
                window.Show();
                window.UpdateLayout();
                window.LoadSource("please read this back to me");
                var input = (TextBox)window.FindName("InputBox")!;
                Program.Require(input.Text == "please read this back to me", "the source text never reached the input box");
                // 光标停在末尾：接着补一句话是 expand 之后最常见动作，还得自己拖到结尾就白展开了。
                Program.Require(input.CaretIndex == input.Text.Length, $"the caret stopped at {input.CaretIndex}");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("the quick card fills both states and hands the text back on click", () =>
        {
            var card = new QuickTranslatePopup
            {
                Left = -4000,
                Top = -4000,
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                card.Show();
                card.UpdateLayout();
                var result = (TextBlock)card.FindName("ResultText")!;
                var status = (TextBlock)card.FindName("StatusText")!;
                var body = (ScrollViewer)card.FindName("ResultScroll")!;
                var copy = (Button)card.FindName("CopyButton")!;

                // 这里不跑 Present()：它按真实光标落位，会在用户桌面上开出一张真卡片。
                // 位置因此留在屏幕外，卡片长高时 ClampIntoWorkArea 也因为没记住工作区而原样不动。
                card.ShowMessage("剪贴板里没有文本");
                Program.Require(result.Text == "剪贴板里没有文本", "the note did not reach the card");
                Program.Require(status.Text.Length == 0, "a note should not carry a provider status line");
                Program.Require(copy.Visibility == Visibility.Collapsed, "nothing is copyable yet but the copy button shows");
                Program.Require(body.Visibility == Visibility.Visible, "the note has nowhere to render");

                card.ShowResult("hello", "离线词典 · 1 ms");
                Program.Require(result.Text == "hello", "the translation did not reach the card");
                Program.Require(status.Text == "离线词典 · 1 ms", "the card lost where the translation came from");
                Program.Require(copy.Visibility == Visibility.Visible, "a finished translation has no copy button");

                // 点卡片 = 展开成完整窗口，交回去的必须是原文。SourceText 只有 Present 会写，
                // 而 Present 不能在这里跑，所以把这一格按内部状态摆好，再验点击那条线。
                Set(card, "SourceText", "你好");
                string? handed = null;
                card.ExpandRequested += source => handed = source;
                PressUp((FrameworkElement)card.FindName("Card")!);
                Program.Require(handed == "你好", $"clicking the card handed over \"{handed}\"");

                card.Dismiss();
                Program.Require(card.IsDismissing, "a dismissed card still reports itself as live");
            }
            finally
            {
                // Dismiss 已经关过窗了，别再 Close 第二次。
                if (card.IsVisible) card.Close();
            }
        });

        run("the pill silhouette is a capsule with real transparency behind it", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-capsule");
            var window = new TranslateWindow(new WidgetSettings(), new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                // 1.9.7 把窗口底色画到了整个矩形上，圆角只在内层 Border 上：外形还是方的。
                // 胶囊要真的透出桌面，窗口本身必须是分层透明的。
                Program.Require(window.AllowsTransparency,
                    "the window is opaque, so its corners fill the pill into a square again");
                Program.Require(window.Background is SolidColorBrush { Color.A: 0 },
                    $"the window still paints a background ({window.Background})");

                var pill = (Border)window.FindName("DockTab")!;
                // 40px 宽的胶囊，半径必须到一半才收得出半圆端头。
                Program.Require(Math.Abs(pill.CornerRadius.TopLeft - 20) < 0.01,
                    $"the pill radius is {pill.CornerRadius.TopLeft}, expected 20");
                var hover = (Border)window.FindName("DockTabHover")!;
                Program.Require(Math.Abs(hover.CornerRadius.TopLeft - 19) < 0.01,
                    $"the hover layer radius is {hover.CornerRadius.TopLeft}, expected 19");

                // 换成分层窗口之后，WindowChrome 的缩放热区还在不在，下一项单独用 WM_NCHITTEST 验。
                var chrome = WindowChrome.GetWindowChrome(window);
                Program.Require(chrome is not null, "the window lost its WindowChrome");
                Program.Require(chrome!.ResizeBorderThickness.Left >= 4, "the window lost its resize grip");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("clicking the collapsed pill expands instead of bouncing back", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-expand");
            var settings = new WidgetSettings { TranslateLeft = -3900, TranslateTop = -3900, TranslateDockEdge = "Left" };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                Invoke(window, "Collapse");
                Invoke(window, "FinishTransition");
                window.Left = -4000;
                window.Top = -4000;

                var pill = (FrameworkElement)window.FindName("DockTab")!;
                pill.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent
                });
                Program.Require(!(bool)Field(window, "collapsedToTab"),
                    "clicking the pill did not start an expansion");

                // 直接落到动画终态，别让存在性监护插手；这里验的是「展开后没有被 TryDock 立刻吸回去」。
                Invoke(window, "FinishTransition");
                Program.Require(!(bool)Field(window, "collapsedToTab"),
                    "the window collapsed again right after the click — the flash this fixes");
                Program.Require(Field(window, "dockEdge").ToString() == "Left",
                    "a plain click on the pill should not undock or re-dock it");
                Program.Require(Math.Abs(window.Width - 500) < 0.5 && Math.Abs(window.Height - 396) < 0.5,
                    $"the expanded window is {window.Width}x{window.Height}");
                Program.Require(((FrameworkElement)window.FindName("BodyHost")!).Visibility == Visibility.Visible,
                    "the expanded body is not visible");
                window.Left = -4000;
                window.Top = -4000;
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("a docked window collapses itself once the pointer is gone", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-autohide");
            var settings = new WidgetSettings { TranslateLeft = -3900, TranslateTop = -3900, TranslateDockEdge = "Left" };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                window.Left = -4000;
                window.Top = -4000;

                // ExpandFromTab 同时记下「光标进过窗口」并启动存在性监护（鼠标点击走同一条路）。
                // 窗口已经被搬到屏幕外，真实光标必然在外：不再依赖 MouseLeave 也会收。
                // 这里窗口本来就是展开态，Reveal 会原样返回，不要顺手 FinishTransition——
                // 没有在跑的动画时它会把默认的 pendingTarget 写成窗口几何。
                Invoke(window, "ExpandFromTab");
                Pump(TimeSpan.FromMilliseconds(1200));

                Program.Require((bool)Field(window, "collapsedToTab"),
                    "the pointer was far away but the docked window never collapsed");
                Program.Require(Math.Abs(window.Width - 40) < 0.5 && Math.Abs(window.Height - 160) < 0.5,
                    $"the auto-collapsed window is {window.Width}x{window.Height}");
                window.Left = -4000;
                window.Top = -4000;
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("the transparent window still answers the resize border", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-hit");
            var settings = new WidgetSettings { TranslateLeft = 200, TranslateTop = 200 };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                var handle = new WindowInteropHelper(window).Handle;
                Program.Require(GetWindowRect(handle, out var rect), "could not read the window rectangle");
                var middleY = rect.Top + (rect.Bottom - rect.Top) / 2;
                var middleX = rect.Left + (rect.Right - rect.Left) / 2;

                // 分层窗口上 WindowChrome 的 WM_NCHITTEST 钩子要还在，否则窗口四边再也拉不动。
                var left = HitTest(handle, rect.Left + 2, middleY);
                Program.Require(left == HtLeft, $"the left edge returned {left}, expected HTLEFT (10)");
                var top = HitTest(handle, middleX, rect.Top + 2);
                Program.Require(top == HtTop, $"the top edge returned {top}, expected HTTOP (12)");
                var center = HitTest(handle, middleX, middleY);
                Program.Require(center == HtClient, $"the middle returned {center}, expected HTCLIENT (1)");
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });

        run("collapsing really shrinks the window down to the pill", () =>
        {
            var dataFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dcw-window-smoke-shrink");
            var settings = new WidgetSettings
            {
                TranslateLeft = -3900,
                TranslateTop = -3900,
                TranslateDockEdge = "Left"
            };
            var window = new TranslateWindow(settings, new SettingsService(dataFolder))
            {
                ShowActivated = false,
                Opacity = 0
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
                Console.WriteLine($"    scale={dpi.DpiScaleX} expanded={window.Width}x{window.Height} at {window.Left},{window.Top}");
                Invoke(window, "Collapse");
                // 真跑动画：不再手动 FinishTransition，先看窗口自己收不收得到胶囊那么大。
                Pump(TimeSpan.FromSeconds(1));
                var shrinking = (bool)Field(window, "transitioning");
                Console.WriteLine($"    collapsed={window.Width}x{window.Height} at {window.Left},{window.Top} transitioning={shrinking}");
                Program.Require(!shrinking, "the collapse animation never finished on its own");
                Program.Require(Math.Abs(window.Width - 40) < 0.5, $"the collapsed window is {window.Width}px wide");
                Program.Require(Math.Abs(window.Height - 160) < 0.5, $"the collapsed window is {window.Height}px tall");
                window.Left = -4000;
                window.Top = -4000;
            }
            finally
            {
                window.Close();
                try { System.IO.Directory.Delete(dataFolder, recursive: true); } catch { }
            }
        });
    }

    private const int WmNcHitTest = 0x0084;
    private const int HtClient = 1;
    private const int HtLeft = 10;
    private const int HtTop = 12;

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WindowRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>直接把 WM_NCHITTEST 发给窗口，不碰真实鼠标。坐标是屏幕物理像素。</summary>
    private static IntPtr HitTest(IntPtr handle, int x, int y) =>
        SendMessage(handle, WmNcHitTest, IntPtr.Zero, (IntPtr)((y << 16) | (x & 0xFFFF)));

    /// <summary>把消息循环空转一段时间：动画和计时器都靠它推进。</summary>
    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>
    /// 调私有方法。贴边收起那套状态机是窗口的内部实现，测试进不去就只能从这里进。
    /// </summary>
    private static void Invoke(object target, string name) =>
        (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{target.GetType().Name} is missing {name}()"))
        .Invoke(target, null);

    /// <summary>读私有字段，如 dockEdge、collapsedToTab。</summary>
    private static object Field(object target, string name) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{target.GetType().Name} is missing the {name} field"))
        .GetValue(target) ?? throw new InvalidOperationException($"{name} is null");

    /// <summary>写只有内部赋值的公开属性，如 <see cref="QuickTranslatePopup.SourceText"/>。</summary>
    private static void Set(object target, string name, object value) =>
        (target.GetType().GetProperty(name)?.GetSetMethod(nonPublic: true)
            ?? throw new InvalidOperationException($"{target.GetType().Name} is missing the {name} setter"))
        .Invoke(target, [value]);

    private static void Hover(UIElement element, RoutedEvent routed) =>
        element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = routed });

    private static void PressUp(UIElement element) =>
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent
        });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    /// <summary>
    /// 在 STA 测试线程上等一个异步结果。
    ///
    /// 直接 <c>Wait()</c> 会把自己锁死：结果的延续要回到这个线程的调度器，而线程正被 Wait 占着。
    /// 这里照 WPF 自己的办法压一层消息循环，等的时候照常跑消息。20 秒兜底——接口再怎么卡，
    /// 也不该把整套测试挂在那儿，超时算失败。
    /// </summary>
    private static T Await<T>(Task<T> task)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var result = default(T)!;
        Exception? failure = null;
        var deadline = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        deadline.Tick += (_, _) =>
        {
            failure ??= new TimeoutException("the translate request never came back");
            frame.Continue = false;
        };
        deadline.Start();
        task.ContinueWith(done =>
        {
            try
            {
                if (done.IsFaulted) throw done.Exception!;
                result = done.Result;
            }
            catch (Exception ex)
            {
                failure = ex.GetBaseException();
            }
            dispatcher.BeginInvoke(new Action(() => frame.Continue = false));
        });
        Dispatcher.PushFrame(frame);
        deadline.Stop();
        if (failure is not null) throw failure;
        if (!task.IsCompleted) throw new InvalidOperationException("the quick translate pump stopped early");
        return result;
    }

    private const uint SwpNoSize = 0x1;
    private const uint SwpNoMove = 0x2;
    private const uint SwpNoActivate = 0x10;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr context);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr context);

    /// <summary>
    /// 顶层窗口从最前到最后的序号，取不到就是 int.MaxValue。
    /// EnumWindows 本身就是按 Z 序给的，所以这个序号直接对应「谁压着谁」。
    /// </summary>
    private static int ZRank(IntPtr target)
    {
        var rank = 0;
        var found = int.MaxValue;
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == target)
            {
                found = rank;
                return false;
            }
            rank++;
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var found in FindDescendants<T>(child)) yield return found;
        }
    }
}

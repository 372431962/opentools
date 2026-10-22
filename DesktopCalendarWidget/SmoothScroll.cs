using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DesktopCalendarWidget;

/// <summary>
/// 滚轮平滑滚动。WPF 的 ScrollViewer 每收到一格滚轮就整块跳 48 像素，
/// 在分层透明窗口上看起来就是一顿一顿的。这里把一次滚动摊到 120ms 的 ease-out 曲线上，
/// 并顺手接管一个很常见的误操作：鼠标停在 ComboBox 上滚滚轮时，
/// 默认行为是直接换选项而不是滚页面。
/// </summary>
public static class SmoothScroll
{
    private const double AnimationMilliseconds = 120;
    /// <summary>一格滚轮大约滚多少像素。WPF 默认 48，这里略放大一点，长设置页少滚几次。</summary>
    private const double PixelsPerLine = 52;

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new();

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    static SmoothScroll()
    {
        // ComboBox 关闭时会吞掉滚轮并顺手改选项。整类拦下来，把滚轮让给页面。
        EventManager.RegisterClassHandler(typeof(ComboBox), UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnComboBoxWheel));
    }

    private sealed class ScrollState
    {
        public EventHandler? Tick;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        if ((bool)e.NewValue)
        {
            element.Loaded += OnLoaded;
            if (element.IsLoaded) Attach(element);
        }
        else
        {
            element.Loaded -= OnLoaded;
            element.PreviewMouseWheel -= OnPreviewMouseWheel;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Attach((FrameworkElement)sender);

    private static void Attach(FrameworkElement element)
    {
        // 重复挂会重复滚动，先摘掉再挂。
        element.PreviewMouseWheel -= OnPreviewMouseWheel;
        element.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not FrameworkElement element) return;
        var viewer = Resolve(element);
        if (viewer is null || viewer.ScrollableHeight <= 0) return;
        ScrollBy(viewer, e.Delta);
        e.Handled = true;
    }

    /// <summary>
    /// ComboBox 的滚轮只允许在下拉已经打开时生效（那时用户在挑选项）。
    /// 关闭状态下滚轮一律交给所在页面的 ScrollViewer，不能再偷偷改值。
    /// </summary>
    private static void OnComboBoxWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ComboBox combo || combo.IsDropDownOpen) return;
        var viewer = FindAncestor<ScrollViewer>(combo);
        if (viewer is not null && viewer.ScrollableHeight > 0) ScrollBy(viewer, e.Delta);
        e.Handled = true;
    }

    private static void ScrollBy(ScrollViewer viewer, int wheelDelta)
    {
        var notches = wheelDelta / (double)Mouse.MouseWheelDeltaForOneLine;
        var lines = SystemParameters.WheelScrollLines;
        var distance = lines > 0 ? lines * PixelsPerLine : viewer.ViewportHeight * 0.9;
        var target = Math.Clamp(viewer.VerticalOffset - notches * distance, 0, viewer.ScrollableHeight);
        AnimateTo(viewer, target);
    }

    private static void AnimateTo(ScrollViewer viewer, double target)
    {
        var state = States.GetOrCreateValue(viewer);
        if (state.Tick is not null)
        {
            CompositionTarget.Rendering -= state.Tick;
            state.Tick = null;
        }

        var from = viewer.VerticalOffset;
        if (Math.Abs(target - from) < 0.5)
        {
            viewer.ScrollToVerticalOffset(target);
            return;
        }

        var start = Stopwatch.GetTimestamp();
        EventHandler tick = null!;
        tick = (_, _) =>
        {
            var elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            var progress = Math.Min(1, elapsed / AnimationMilliseconds);
            // ease-out cubic：起步快、收尾稳，跟侧栏卡片和抽屉的节奏一致。
            var eased = 1 - Math.Pow(1 - progress, 3);
            viewer.ScrollToVerticalOffset(from + (target - from) * eased);
            if (progress < 1) return;
            CompositionTarget.Rendering -= tick;
            if (ReferenceEquals(state.Tick, tick)) state.Tick = null;
        };

        state.Tick = tick;
        CompositionTarget.Rendering += tick;
    }

    private static ScrollViewer? Resolve(FrameworkElement element) =>
        element as ScrollViewer ?? FindDescendant<ScrollViewer>(element);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}

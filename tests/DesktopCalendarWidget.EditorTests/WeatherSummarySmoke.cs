using DesktopCalendarWidget;
using DesktopCalendarWidget.Weather;
using System.Reflection;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

internal static class WeatherSummarySmoke
{
    internal static void Run(Action<string, Action> run)
    {
        run("weather summary collapses when disabled", () =>
        {
            var view = new WeatherSummaryView();
            view.Update(Snapshot(Today()), true, false);
            Program.Require(view.Visibility == Visibility.Visible, "enabled summary is hidden");
            view.Update(null, false, false);
            Program.Require(view.Visibility == Visibility.Collapsed, "disabled summary still occupies layout");
            Program.Require(!Part<Popup>(view, "DetailsPopup").IsOpen, "disabled summary left details open");
        });

        run("weather summary with no snapshot offers refresh", () =>
        {
            var view = new WeatherSummaryView();
            view.Update(null, true, false);
            Program.Require(view.Visibility == Visibility.Visible, "missing snapshot hid the refresh entry");
            Program.Require(Part<TextBlock>(view, "EmptyMessage").Visibility == Visibility.Visible &&
                Part<TextBlock>(view, "EmptyMessage").Text.Length > 0, "no useful empty guidance");
            var requests = 0;
            view.RefreshRequested += (_, _) => requests++;
            var refresh = Part<Button>(view, "RefreshButton");
            Program.Require(refresh.IsEnabled, "refresh is disabled without a snapshot");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Program.Require(requests == 1, "refresh did not raise its public event");
            Program.Require(Part<WrapPanel>(view, "MetricsPanel").Children.Count == 0, "missing metrics became zeros");
            view.Update(null, true, false, loading: true);
            Program.Require(!refresh.IsEnabled, "loading allows duplicate refresh requests");
        });

        run("weather summary retains valid zero observations", () =>
        {
            var day = Today();
            day.CurrentTemperature = 0;
            day.CurrentFeelsLike = 0;
            day.CurrentHumidity = 0;
            day.CurrentUvIndex = 0;
            day.CurrentPrecipitationProbability = 0;
            day.CurrentWindSpeed = 0;
            day.CurrentAqi = 0;
            day.CurrentAqiScale = "US";
            var view = new WeatherSummaryView();
            view.Update(Snapshot(day), true, false);
            var metrics = Part<WrapPanel>(view, "MetricsPanel");
            Program.Require(metrics.Children.Count == 6, $"zero values dropped: only {metrics.Children.Count} metrics");
            var values = metrics.Children.OfType<StackPanel>()
                .Select(panel => ((TextBlock)panel.Children[1]).Text).ToArray();
            Program.Require(values.Contains("0°C") && values.Count(value => value == "0%") == 2 &&
                values.Contains("0 km/h") && values.Count(value => value == "0") == 2, "zero metric formatting changed");
            var secondary = Part<TextBlock>(view, "SummarySecondary").Text;
            Program.Require(secondary.Contains("💧 0%") && secondary.Contains("AQI (US) 0") && secondary.Contains("UV 0"),
                "compact strip omitted humidity, AQI standard or UV zeros");
            Program.Require(Part<Button>(view, "SummaryButton").ToolTip?.ToString()?.Contains(secondary) == true,
                "tooltip lost the untrimmed secondary line");
        });

        run("weather summary filters five real dates starting today", () =>
        {
            var snapshot = Snapshot();
            snapshot.Days = Enumerable.Range(-1, 8).Reverse().Select(offset => new WeatherDay
            {
                Date = DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd"),
                Condition = WeatherCondition.Clear,
                TempMax = 20 + offset, TempMin = 10 + offset
            }).ToList();
            snapshot.Days.Add(new WeatherDay { Date = "invalid" });
            snapshot.Days.Add(Today());
            var view = new WeatherSummaryView();
            view.Update(snapshot, true, false);
            var rows = Part<StackPanel>(view, "ForecastPanel").Children.OfType<Grid>().ToArray();
            Program.Require(rows.Length == 5, $"forecast has {rows.Length} rows");
            Program.Require(((TextBlock)rows[0].Children[0]).Text == Localized("TodayButton"), "today was excluded or ordering changed");
            Program.Require(((TextBlock)rows[4].Children[0]).Text == DateTime.Today.AddDays(4).ToString("M/d ddd", UiCulture),
                "forecast did not stop at today plus four");
            snapshot.Days = [Today()];
            view.Update(snapshot, true, false);
            Program.Require(Part<StackPanel>(view, "ForecastPanel").Children.Count == 1, "missing forecast dates were fabricated");
        });

        run("stale weather retains snapshot city source and local fetched time", () =>
        {
            var snapshot = Snapshot(Today());
            snapshot.City = "Cached district";
            snapshot.FetchedAtUtc = new DateTime(2026, 1, 2, 3, 4, 0, DateTimeKind.Utc);
            var view = new WeatherSummaryView();
            view.Update(snapshot, true, true);
            Program.Require(Part<TextBlock>(view, "DetailsCity").Text == snapshot.City &&
                Part<TextBlock>(view, "SummaryPrimary").Text.Contains(snapshot.City), "cached city was relabeled");
            Program.Require(Part<TextBlock>(view, "SourceText").Text.Contains(snapshot.Provider), "source was lost");
            Program.Require(Part<TextBlock>(view, "FetchedText").Text.Contains(snapshot.FetchedAtUtc.ToLocalTime().ToString("g", UiCulture)),
                "fetch timestamp was not converted to local time");
            Program.Require(Part<TextBlock>(view, "StatusText").Text.Contains(Localized("WeatherStaleNote")), "stale status is missing");
            Program.Require(Part<TextBlock>(view, "SummarySecondary").Text.StartsWith(Localized("WeatherStaleNote")),
                "stale warning is hidden after metrics in the trimmed strip");
        });

        run("weather summary resolves the theme with a solid scrollable popup", () =>
        {
            var view = new WeatherSummaryView();
            view.Update(Snapshot(Today()), true, false);
            view.Measure(new Size(380, 50));
            view.Arrange(new Rect(0, 0, 380, 50));
            view.UpdateLayout();
            var button = Part<Button>(view, "SummaryButton");
            Program.Require(button.Style == view.FindResource("WidgetButton") && button.Focusable,
                "strip is not a keyboard accessible widget button");
            Program.Require(button.ActualHeight <= 50, "strip exceeds its compact height");
            var surface = Part<Border>(view, "DetailsSurface");
            Program.Require(surface.Background is SolidColorBrush brush && brush.Color.A == 255,
                "details surface is translucent");
            Program.Require(surface.Background == view.FindResource("PanelBackground"), "popup ignored theme surface");
            Program.Require(!Part<Popup>(view, "DetailsPopup").StaysOpen, "popup does not close on outside click");
            Program.Require(Part<ScrollViewer>(view, "DetailsScroll").VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "popup cannot scroll on short screens");
            view.CloseDetails();
        });
    }

    internal static void RenderPreview(string directory)
    {
        Directory.CreateDirectory(directory);
        var day = Today();
        day.CurrentTemperature = 24;
        day.CurrentFeelsLike = 25;
        day.CurrentHumidity = 68;
        day.CurrentUvIndex = 2;
        day.CurrentPrecipitationProbability = 20;
        day.CurrentWindSpeed = 12;
        day.CurrentAqi = 42;
        day.CurrentAqiScale = "CN";
        day.CurrentIsDay = true;
        day.PrecipitationProbability = 35;
        var snapshot = Snapshot(day);
        snapshot.City = "广州 · 天河区";
        snapshot.Provider = "Preview fixture";
        for (var index = 1; index < 5; index++)
            snapshot.Days.Add(new WeatherDay
            {
                Date = DateTime.Today.AddDays(index).ToString("yyyy-MM-dd"),
                Condition = index % 2 == 0 ? WeatherCondition.Rain : WeatherCondition.PartlyCloudy,
                TempMax = 27 + index, TempMin = 19 + index, PrecipitationProbability = index * 15
            });
        var view = new WeatherSummaryView();
        view.Update(snapshot, true, false);
        var strip = new Border
        {
            Width = 380, Background = (Brush)view.FindResource("WidgetSurface"), Child = view
        };
        Render(strip, 380, 50, Path.Combine(directory, "weather-strip.png"));
        var surface = Part<Border>(view, "DetailsSurface");
        surface.MaxHeight = 620;
        Render(surface, 380, 620, Path.Combine(directory, "weather-popup.png"));

        // Do not Show or Close MainWindow: Loaded/Closing read and write user settings.
        var window = new MainWindow();
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var month = new DateTime(2026, 8, 1); // Saturday start: six calendar rows.
        typeof(MainWindow).GetField("displayedMonth", flags)!.SetValue(window, month);
        typeof(MainWindow).GetField("holidays", flags)!.SetValue(window, new List<HolidayEntry>
        {
            new() { Date = "2026-08-01", Name = "测试节日" }
        });
        typeof(MainWindow).GetField("scheduleItems", flags)!.SetValue(window, Enumerable.Range(0, 31)
            .Select(offset => new ScheduleItem
            {
                Kind = ScheduleKind.Course, Title = "语文课·数学课", Date = month.AddDays(offset),
                StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(10, 0)
            }).ToList());
        var map = Enumerable.Range(0, 31).ToDictionary(offset => month.AddDays(offset), offset => new WeatherDay
        {
            Date = month.AddDays(offset).ToString("yyyy-MM-dd"), Condition = WeatherCondition.PartlyCloudy,
            TempMax = 30, TempMin = 23
        });
        var service = new WeatherService(Path.Combine(directory, "unused-preview-cache.json"));
        typeof(WeatherService).GetProperty("Map")!.SetValue(service, map);
        typeof(MainWindow).GetField("weatherService", flags)!.SetValue(window, service);
        typeof(MainWindow).GetMethod("RenderCalendar", flags)!.Invoke(window, [false]);
        ((WeatherSummaryView)window.FindName("WeatherSummary")!).Update(snapshot, true, false);
        window.Width = 640;
        window.Height = 940;
        window.Measure(new Size(640, 940));
        window.Arrange(new Rect(0, 0, 640, 940));
        window.UpdateLayout();
        var root = (FrameworkElement)window.Content;
        Render(root, 640, 940, Path.Combine(directory, "weather-widget-six-rows.png"));
        var calendar = (Grid)window.FindName("CalendarGrid")!;
        var cells = calendar.Children.OfType<Button>().ToArray();
        var maxOverflow = cells.Select(cell => cell.Content is FrameworkElement content
            ? Math.Max(0, content.DesiredSize.Height - content.RenderSize.Height) : 0).DefaultIfEmpty().Max();
        Console.WriteLine($"Weather preview: widget={root.ActualWidth:0.##}x{root.ActualHeight:0.##}, strip={((WeatherSummaryView)window.FindName("WeatherSummary")!).ActualHeight:0.##}, calendar={calendar.ActualWidth:0.##}x{calendar.ActualHeight:0.##}, rows={calendar.RowDefinitions.Count}, cells={cells.Length}, maxContentOverflow={maxOverflow:0.##}");
        Program.Require(calendar.RowDefinitions.Count == 7 && cells.Length == 31, "preview did not produce a six-row month");
        Program.Require(maxOverflow <= .5, $"weather cell content overflows by {maxOverflow}px");
    }

    private static void Render(FrameworkElement element, double width, double height, string path)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, Math.Min(height, element.DesiredSize.Height)));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static Type LocType => typeof(WeatherSummaryView).Assembly.GetType("DesktopCalendarWidget.Loc")!;
    private static CultureInfo UiCulture => (CultureInfo)LocType.GetProperty("CurrentCulture")!.GetValue(null)!;
    private static string Localized(string name) => (string)LocType.GetProperty(name)!.GetValue(null)!;

    private static WeatherDay Today() => new()
    {
        Date = DateTime.Today.ToString("yyyy-MM-dd"), Condition = WeatherCondition.Clear,
        TempMax = 20, TempMin = 10
    };

    private static WeatherSnapshot Snapshot(params WeatherDay[] days) => new()
    {
        City = "Test district", Provider = "Test source", FetchedAtUtc = DateTime.UtcNow, Days = days.ToList()
    };

    private static T Part<T>(WeatherSummaryView view, string name) where T : class =>
        typeof(WeatherSummaryView).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            ?.GetValue(view) as T ?? view.FindName(name) as T ??
        throw new InvalidOperationException($"Missing weather part {name}");
}

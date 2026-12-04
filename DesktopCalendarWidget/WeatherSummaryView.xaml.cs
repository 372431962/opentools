using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using DesktopCalendarWidget.Weather;

namespace DesktopCalendarWidget;

/// <summary>A passive weather view. Fetching and cache policy belong to its host.</summary>
public partial class WeatherSummaryView : UserControl
{
    public event EventHandler? RefreshRequested;

    public WeatherSummaryView()
    {
        InitializeComponent();
    }

    public void Update(WeatherSnapshot? snapshot, bool enabled, bool stale, bool loading = false)
    {
        Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!enabled)
        {
            CloseDetails();
            return;
        }

        var today = DateTime.Today;
        var days = (snapshot?.Days ?? [])
            .Where(day => day is not null && day.DateValue >= today && day.DateValue < today.AddDays(5))
            .GroupBy(day => day.DateValue).Select(group => group.First())
            .OrderBy(day => day.DateValue).Take(5).ToList();
        var current = days.FirstOrDefault(day => day.DateValue == today);
        var city = string.IsNullOrWhiteSpace(snapshot?.City) ? Loc.SectionWeather : snapshot.City;
        var currentParts = new List<string>();
        if (current is not null)
        {
            var condition = current.CurrentCondition ?? current.Condition;
            var icon = WeatherCodes.Icon(condition, current.CurrentIsDay);
            if (condition != WeatherCondition.Unknown)
                currentParts.Add($"{icon} {WeatherCodes.Label(condition)}".Trim());
            if (Finite(current.CurrentTemperature) is double temperature)
                currentParts.Add(Loc.Fmt(Loc.WeatherNowFormat, Number(temperature)));
        }

        var currentText = currentParts.Count > 0 ? string.Join(" · ", currentParts) : Loc.WeatherTodayUnavailable;
        SummaryPrimary.Text = $"{city} · {currentText}";
        var secondary = new List<string>();
        if (current is not null)
        {
            if (double.IsFinite(current.TempMax)) secondary.Add(Loc.Fmt(Loc.WeatherHighFormat, Number(current.TempMax)));
            if (double.IsFinite(current.TempMin)) secondary.Add(Loc.Fmt(Loc.WeatherLowFormat, Number(current.TempMin)));
            if (Finite(current.CurrentFeelsLike) is double feels)
                secondary.Add(Loc.Fmt(Loc.WeatherFeelsLikeFormat, Number(feels)));
            if (current.CurrentHumidity is int humidity) secondary.Add($"💧 {humidity}%");
            if (current.CurrentAqi is int aqi) secondary.Add($"{AqiLabel(current.CurrentAqiScale)} {aqi}");
            if (Finite(current.CurrentUvIndex) is double uv) secondary.Add($"UV {Number(uv)}");
        }
        if (stale && snapshot is not null) secondary.Insert(0, Loc.WeatherStaleNote);
        if (loading) secondary.Insert(0, Loc.WeatherUpdating);
        if (secondary.Count == 0) secondary.Add(snapshot is null ? Loc.WeatherNoDataHint : Loc.WeatherDetailsTip);
        SummarySecondary.Text = string.Join(" · ", secondary);
        SummaryButton.ToolTip = $"{SummaryPrimary.Text}\n{SummarySecondary.Text}\n{Loc.WeatherDetailsTip}";
        AutomationProperties.SetName(SummaryButton, $"{SummaryPrimary.Text}. {SummarySecondary.Text}. {Loc.WeatherDetailsTip}");

        DetailsCity.Text = city;
        DetailsCurrent.Text = currentText;
        DetailsTodayRange.Inlines.Clear();
        if (current is not null) AddRange(DetailsTodayRange, current);
        DetailsTodayRange.Visibility = DetailsTodayRange.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Visibility = snapshot is null || current is null ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = snapshot is null ? Loc.WeatherNoDataHint : Loc.WeatherTodayUnavailable;
        RefreshButton.Content = loading ? Loc.WeatherUpdating : Loc.WeatherRefreshButton;
        RefreshButton.IsEnabled = !loading;

        MetricsPanel.Children.Clear();
        if (current is not null)
        {
            AddMetric(Loc.WeatherFeelsLikeLabel, Finite(current.CurrentFeelsLike) is double feels ? $"{Number(feels)}°C" : null);
            AddMetric(Loc.WeatherHumidityLabel, current.CurrentHumidity is int humidity ? $"{humidity}%" : null);
            AddMetric(Loc.WeatherUvLabel, Finite(current.CurrentUvIndex) is double uv ? Number(uv) : null);
            AddMetric(Loc.WeatherHourlyPrecipLabel, current.CurrentPrecipitationProbability is int precip ? $"{precip}%" : null);
            var wind = new List<string>();
            if (!string.IsNullOrWhiteSpace(current.CurrentWindDescription)) wind.Add(current.CurrentWindDescription);
            if (Finite(current.CurrentWindSpeed) is double speed) wind.Add($"{Number(speed)} km/h");
            AddMetric(Loc.WeatherWindLabel, wind.Count > 0 ? string.Join(" · ", wind) : null);
            // Standards are displayed, never inferred as an air-quality category.
            AddMetric(AqiLabel(current.CurrentAqiScale), current.CurrentAqi?.ToString(Loc.CurrentCulture));
        }
        MetricsPanel.Visibility = MetricsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ForecastPanel.Children.Clear();
        foreach (var day in days) AddForecastDay(day, today);
        ForecastHeading.Visibility = days.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SourceText.Text = string.IsNullOrWhiteSpace(snapshot?.Provider) ? "" : Loc.Fmt(Loc.WeatherSourceFormat, snapshot.Provider);
        SourceText.Visibility = SourceText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FetchedText.Text = snapshot is not null && snapshot.FetchedAtUtc != default
            ? Loc.Fmt(Loc.WeatherFetchedFormat, LocalFetchTime(snapshot.FetchedAtUtc).ToString("g", Loc.CurrentCulture)) : "";
        FetchedText.Visibility = FetchedText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = string.Join(" · ", new[]
        {
            loading ? Loc.WeatherUpdating : "",
            stale && snapshot is not null ? Loc.WeatherStaleNote : ""
        }.Where(text => text.Length > 0));
        StatusText.Visibility = StatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void CloseDetails() => DetailsPopup.IsOpen = false;

    private static double? Finite(double? value) => value is double number && double.IsFinite(number) ? number : null;
    private static string Number(double value) => value.ToString("0.#", Loc.CurrentCulture);
    private static string AqiLabel(string? value)
    {
        var scale = value?.Trim().ToUpperInvariant();
        return scale is "CN" or "US" ? $"AQI ({scale})" : "AQI";
    }
    private static DateTime LocalFetchTime(DateTime utc) => utc.Kind == DateTimeKind.Local
        ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

    private void AddMetric(string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var panel = new StackPanel { Width = 155, Margin = new Thickness(0, 0, 8, 10) };
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 10.5, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("MutedInk")
        });
        panel.Children.Add(new TextBlock
        {
            Text = value, FontSize = 13, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0)
        });
        MetricsPanel.Children.Add(panel);
    }

    private void AddRange(TextBlock text, WeatherDay day)
    {
        if (double.IsFinite(day.TempMax))
            text.Inlines.Add(new Run(Loc.Fmt(Loc.WeatherHighFormat, Number(day.TempMax)))
            { Foreground = (Brush)FindResource("Accent") });
        if (double.IsFinite(day.TempMin))
        {
            if (text.Inlines.Count > 0) text.Inlines.Add(new Run("   "));
            text.Inlines.Add(new Run(Loc.Fmt(Loc.WeatherLowFormat, Number(day.TempMin)))
            { Foreground = (Brush)FindResource("WeatherCoolInk") });
        }
    }

    private void AddForecastDay(WeatherDay day, DateTime today)
    {
        var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var date = new TextBlock
        {
            Text = day.DateValue == today ? Loc.TodayButton : day.DateValue.ToString("M/d ddd", Loc.CurrentCulture),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(date);
        var detail = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        detail.Children.Add(new TextBlock
        {
            Text = $"{WeatherCodes.Icon(day.Condition)} {WeatherCodes.Label(day.Condition)}".Trim(),
            FontSize = 12, TextWrapping = TextWrapping.Wrap
        });
        if (day.PrecipitationProbability is int precip)
            detail.Children.Add(new TextBlock
            {
                Text = Loc.Fmt(Loc.WeatherDailyPrecipFormat, precip), FontSize = 10.5,
                Foreground = (Brush)FindResource("MutedInk"), TextWrapping = TextWrapping.Wrap
            });
        Grid.SetColumn(detail, 1);
        row.Children.Add(detail);
        var range = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        AddRange(range, day);
        Grid.SetColumn(range, 2);
        row.Children.Add(range);
        ForecastPanel.Children.Add(row);
    }

    private void OnSummaryClick(object sender, RoutedEventArgs e)
    {
        if (DetailsPopup.IsOpen) CloseDetails();
        else
        {
            var screenWidth = SystemParameters.WorkArea.Width;
            var screenHeight = SystemParameters.WorkArea.Height;
            var anchor = SummaryButton.PointToScreen(new Point(0, 0));
            if (NativeMethods.TryGetWorkingArea(anchor.X, anchor.Y, out var work))
            {
                var dpi = VisualTreeHelper.GetDpi(SummaryButton);
                screenWidth = work.Width / dpi.DpiScaleX;
                screenHeight = work.Height / dpi.DpiScaleY;
            }
            DetailsSurface.MaxHeight = Math.Max(1, Math.Min(620, screenHeight * .75));
            DetailsSurface.Width = Math.Max(1, Math.Min(380, screenWidth - 24));
            DetailsPopup.IsOpen = true;
        }
        e.Handled = true;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void OnDetailsOpened(object? sender, EventArgs e)
    {
        DetailsScroll.ScrollToTop();
        if (RefreshButton.IsEnabled) RefreshButton.Focus();
        else DetailsScroll.Focus();
        AutomationProperties.SetHelpText(SummaryButton, Loc.WeatherDetailsTip);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !DetailsPopup.IsOpen) return;
        CloseDetails();
        SummaryButton.Focus();
        e.Handled = true;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => CloseDetails();
}

using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace DesktopCalendarWidget.Weather;

/// <summary>天气数据源。返回 null 或空列表表示该源不可用，由 WeatherService 切下一个。</summary>
public interface IWeatherProvider
{
    string Name { get; }

    Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token);
}

/// <summary>一次天气拉取的输入。坐标为 null 时由源自己按城市名解析（或直接拒绝）。</summary>
public readonly record struct WeatherQuery(string City, double? Latitude, double? Longitude);

/// <summary>共用的天气 HTTP 设施。</summary>
internal static class WeatherHttp
{
    public static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<string> GetStringAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        HttpSupport.ApplyUserAgent(request);
        using var response = await Client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token);
    }
}

/// <summary>
/// Open-Meteo 免费预报接口（无需 API Key）。一天一次请求可拿到多天数据，
/// 是首选数据源；需要先把城市名解析成经纬度。
/// </summary>
public sealed class OpenMeteoWeatherProvider : IWeatherProvider
{
    /// <summary>回看天数。覆盖“查看上个月”时月初那些格子。</summary>
    public const int PastDays = 28;

    /// <summary>预报天数。免费版上限就是 16 天，再远的日期只能空着。</summary>
    public const int ForecastDays = 16;

    public string Name => "Open-Meteo";

    /// <summary>纯函数：构造请求 URL，便于不联网的回归测试。</summary>
    public static string BuildUrl(double latitude, double longitude) =>
        "https://api.open-meteo.com/v1/forecast" +
        $"?latitude={latitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
        $"&longitude={longitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
        // current 要带上 temperature_2m：只有 weather_code 的话，「今天」那格只能显示
        // 当日最高温（36℃），而此刻体感 30℃，用户会以为数据不准。
        "&current=weather_code,temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,wind_direction_10m,is_day" +
        // 全量 hourly 保留与 daily 相同的历史范围；必须用完整日期和小时匹配，不能按小时下标。
        "&hourly=precipitation_probability,uv_index&wind_speed_unit=kmh" +
        "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
        $"&timezone=auto&past_days={PastDays}&forecast_days={ForecastDays}";

    /// <summary>纯函数：解析响应。结构不对时返回 null。</summary>
    public static List<WeatherDay>? ParseResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("daily", out var daily) || daily.ValueKind != JsonValueKind.Object)
                return null;
            if (!daily.TryGetProperty("time", out var times) || times.ValueKind != JsonValueKind.Array) return null;

            var codes = ArrayProperty(daily, "weather_code");
            var maxes = ArrayProperty(daily, "temperature_2m_max");
            var mins = ArrayProperty(daily, "temperature_2m_min");
            var precip = ArrayProperty(daily, "precipitation_probability_max");
            var current = document.RootElement.TryGetProperty("current", out var currentObject) &&
                currentObject.ValueKind == JsonValueKind.Object ? currentObject : (JsonElement?)null;
            var currentCode = current is JsonElement currentValue ? NumberProperty(currentValue, "weather_code") : null;
            var currentTemperature = current is JsonElement currentTemperatureValue
                ? DoubleProperty(currentTemperatureValue, "temperature_2m")
                : null;
            var currentDate = current is JsonElement currentTimeValue &&
                currentTimeValue.TryGetProperty("time", out var timeValue) &&
                timeValue.ValueKind == JsonValueKind.String &&
                DateTime.TryParse(timeValue.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedCurrent)
                    ? parsedCurrent.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;

            var days = new List<WeatherDay>();
            for (var i = 0; i < times.GetArrayLength(); i++)
            {
                var time = times[i];
                if (time.ValueKind != JsonValueKind.String) continue;
                var date = time.GetString();
                if (string.IsNullOrEmpty(date)) continue;
                var normalizedDate = DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                    ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : date;
                var day = new WeatherDay
                {
                    Date = normalizedDate,
                    TempMax = DoubleAt(maxes, i),
                    TempMin = DoubleAt(mins, i),
                    PrecipitationProbability = IntAt(precip, i)
                };
                var code = IntAt(codes, i);
                day.Condition = code is null ? WeatherCondition.Unknown : WeatherCodes.FromWmo(code.Value);
                if (string.Equals(normalizedDate, currentDate, StringComparison.Ordinal))
                {
                    if (currentCode is int liveCode) day.CurrentCondition = WeatherCodes.FromWmo(liveCode);
                    if (currentTemperature is double liveTemperature) day.CurrentTemperature = liveTemperature;
                    if (current is JsonElement metrics)
                    {
                        day.CurrentFeelsLike = DoubleProperty(metrics, "apparent_temperature");
                        day.CurrentHumidity = Bounded(NumberProperty(metrics, "relative_humidity_2m"), 100);
                        day.CurrentWindSpeed = Nonnegative(DoubleProperty(metrics, "wind_speed_10m"));
                        var direction = DoubleProperty(metrics, "wind_direction_10m");
                        day.CurrentWindDescription = direction is >= 0 and <= 360
                            ? $"{direction.Value.ToString("0", CultureInfo.InvariantCulture)}°" : null;
                        day.CurrentIsDay = NumberProperty(metrics, "is_day") switch { 1 => true, 0 => false, _ => null };
                        if (document.RootElement.TryGetProperty("hourly", out var hourly) && hourly.ValueKind == JsonValueKind.Object &&
                            metrics.TryGetProperty("time", out var currentTime) && currentTime.ValueKind == JsonValueKind.String)
                        {
                            var index = MatchingHour(hourly, currentTime.GetString());
                            if (index >= 0)
                            {
                                day.CurrentPrecipitationProbability = Bounded(IntAt(ArrayProperty(hourly, "precipitation_probability"), index), 100);
                                day.CurrentUvIndex = Nonnegative(DoubleAt(ArrayProperty(hourly, "uv_index"), index));
                            }
                        }
                    }
                }
                if (day.DateValue != DateTime.MinValue) days.Add(day);
            }
            return days.Count == 0 ? null : days;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public async Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
    {
        if (query.Latitude is not double latitude || query.Longitude is not double longitude) return null;
        var json = await WeatherHttp.GetStringAsync(BuildUrl(latitude, longitude), token);
        var days = ParseResponse(json);
        if (days is not { Count: > 0 }) return days;

        // 空气质量是可选补充；仅此源调用，独立超时，失败不影响主天气响应。
        using var optionalTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        optionalTimeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var air = ParseAirQualityResponse(await WeatherHttp.GetStringAsync(BuildAirQualityUrl(latitude, longitude), optionalTimeout.Token));
            if (air is { } quality && days.FirstOrDefault(day => day.Date == quality.Date) is { } today)
            {
                today.CurrentAqi = quality.Aqi;
                today.CurrentAqiScale = "US";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.IO.IOException)
        {
            // 即便可选请求超时或被取消，已经得到的天气仍可使用。
        }
        return days;
    }

    public static string BuildAirQualityUrl(double latitude, double longitude) =>
        "https://air-quality-api.open-meteo.com/v1/air-quality" +
        $"?latitude={latitude.ToString("0.####", CultureInfo.InvariantCulture)}" +
        $"&longitude={longitude.ToString("0.####", CultureInfo.InvariantCulture)}&current=us_aqi&timezone=auto";

    public static (string Date, int Aqi)? ParseAirQualityResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("current", out var current) || current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.String ||
                !DateTime.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                DoubleProperty(current, "us_aqi") is not double aqi || aqi < 0 || aqi > 500) return null;
            return (date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), (int)Math.Round(aqi));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static int MatchingHour(JsonElement hourly, string? currentTime)
    {
        if (!DateTime.TryParse(currentTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var current) ||
            ArrayProperty(hourly, "time") is not JsonElement times) return -1;
        for (var i = 0; i < times.GetArrayLength(); i++)
        {
            if (times[i].ValueKind == JsonValueKind.String &&
                DateTime.TryParse(times[i].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var hour) &&
                hour.Date == current.Date && hour.Hour == current.Hour) return i;
        }
        return -1;
    }

    private static int? Bounded(int? value, int maximum) => value >= 0 && value <= maximum ? value : null;
    private static double? Nonnegative(double? value) => value is double number && double.IsFinite(number) && number >= 0 ? number : null;

    private static JsonElement? ArrayProperty(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value : null;
    private static int? NumberProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static double? DoubleProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var parsed) && double.IsFinite(parsed)
            ? parsed
            : null;

    private static double DoubleAt(JsonElement? array, int index)
    {
        if (array is not JsonElement value || index >= value.GetArrayLength()) return double.NaN;
        var item = value[index];
        return item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var parsed) ? parsed : double.NaN;
    }

    private static int? IntAt(JsonElement? array, int index)
    {
        if (array is not JsonElement value || index >= value.GetArrayLength()) return null;
        var item = value[index];
        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var parsed) ? parsed : null;
    }
}

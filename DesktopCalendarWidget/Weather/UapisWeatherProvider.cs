using System.Globalization;
using System.Text.Json;

namespace DesktopCalendarWidget.Weather;

/// <summary>
/// UApiPro 天气预报接口（无需 API Key）。国内可达、直接支持中文地名，响应里同时带实况与
/// 多日预报，是首选数据源。
///
/// 两点与别的源不同，改动时留意：
///
/// - 查询只认地名或行政区划码，**不认经纬度**。用户精确到区/县的设置因此靠中文地名保住
///   （「天河区」能解析出广州市 · 天河区），拿不到坐标时宁可降级也不要送去一个认不出的地名。
/// - 现象是中文自由文本而非固定枚举，且没有逐日的天气代码可用，只能按关键字归类。
/// </summary>
public sealed class UapisWeatherProvider : IWeatherProvider
{
    public string Name => "uapis.cn";

    /// <summary>
    /// 纯函数：构造请求 URL，城市名按查询串转义。
    ///
    /// extended 提供体感温度、紫外线及空气质量；forecast 提供多日预报。
    /// </summary>
    public static string BuildUrl(string city) =>
        $"https://uapis.cn/api/v1/misc/weather?city={Uri.EscapeDataString(city.Trim())}" +
        "&extended=true&forecast=true";

    /// <summary>纯函数：按查询构造请求 URL。有坐标时也只送地名，理由见类型注释。</summary>
    public static string BuildUrl(WeatherQuery query) => BuildUrl(query.City);

    /// <summary>纯函数：解析响应。结构不对或一条日期都读不出来时返回 null。</summary>
    public static List<WeatherDay>? ParseResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("forecast", out var forecast) ||
                forecast.ValueKind != JsonValueKind.Array) return null;

            var currentCondition = WeatherCodes.FromDescription(Text(root, "weather"));
            var currentTemperature = Number(root, "temperature");
            var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var days = new List<WeatherDay>();
            foreach (var item in forecast.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var date = Text(item, "date");
                if (string.IsNullOrEmpty(date)) continue;
                days.Add(new WeatherDay
                {
                    Date = date,
                    // 取白天的现象。夜间多半会转晴，拿它代表整天会让白天的雨下看不见。
                    Condition = WeatherCodes.FromDescription(Text(item, "weather_day")),
                    // 实况只挂在本机今天那条上，跟 wttr.in 同一个约定：接口给的观测按它自己的
                    // 地点时钟记账，和本机可能差一天。
                    CurrentCondition = string.Equals(date, today, StringComparison.Ordinal) && currentCondition != WeatherCondition.Unknown
                        ? currentCondition
                        : null,
                    CurrentTemperature = string.Equals(date, today, StringComparison.Ordinal)
                        ? currentTemperature is double value && double.IsFinite(value) ? value : null
                        : null,
                    CurrentFeelsLike = date == today ? Number(root, "feels_like") : null,
                    CurrentHumidity = date == today ? BoundedInteger(root, "humidity", 100) : null,
                    CurrentUvIndex = date == today ? Nonnegative(root, "uv") : null,
                    CurrentAqi = date == today ? BoundedInteger(root, "aqi", 500) : null,
                    CurrentAqiScale = date == today && BoundedInteger(root, "aqi", 500) is not null ? "CN" : null,
                    CurrentWindDescription = date == today ? WindDescription(root) : null,
                    CurrentIsDay = date == today ? IsDay(item) : null,
                    // 日预报 pop 不能冒充当前降雨概率。
                    TempMax = Number(item, "temp_max") ?? double.NaN,
                    TempMin = Number(item, "temp_min") ?? double.NaN,
                    PrecipitationProbability = BoundedInteger(item, "pop", 100)
                });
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
    }

    public async Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(query.City)) return null;
        return ParseResponse(await WeatherHttp.GetStringAsync(BuildUrl(query.City), token));
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? WindDescription(JsonElement root)
    {
        var parts = new[] { Text(root, "wind_direction"), Text(root, "wind_power") }
            .Where(value => !string.IsNullOrWhiteSpace(value));
        var description = string.Join(" ", parts);
        return description.Length == 0 ? null : description;
    }

    private static bool? IsDay(JsonElement day)
    {
        if (!TimeOnly.TryParse(Text(day, "sunrise"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var sunrise) ||
            !TimeOnly.TryParse(Text(day, "sunset"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var sunset) ||
            sunrise >= sunset) return null;
        var now = TimeOnly.FromDateTime(DateTime.Now);
        return now >= sunrise && now < sunset;
    }

    private static double? Nonnegative(JsonElement item, string name) =>
        Number(item, name) is double value && value >= 0 ? value : null;

    private static int? BoundedInteger(JsonElement item, string name, int maximum) =>
        Number(item, name) is double value && value >= 0 && value <= maximum && value == Math.Truncate(value)
            ? (int)value : null;

    private static double? Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value)) return null;
        double number;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number) && double.IsFinite(number)) return number;
        return value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number)
                ? number : null;
    }

}

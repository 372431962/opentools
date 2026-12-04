using System.Globalization;
using System.Text.Json;

namespace DesktopCalendarWidget.Weather;

/// <summary>
/// OpenWeatherMap 预报接口（免费层 1000 次/天，60 次/分钟）。支持经纬度，境外覆盖比别的源好，
/// 但**必须自带 API Key**，因此只在用户填了 key 时才启用 —— 挂件其余数据源都是免注册免 key 的，
/// 拿一个必然 401 的接口排在前面只会每次刷新都白等一次。
///
/// 端点用的是 <c>/data/2.5/forecast</c> 而不是同族的 <c>/data/2.5/weather</c>：后者只给当前天气，
/// 填不出日历要的多日预报；One Call 3.0 数据更全但属独立订阅，不在免费层里。
/// </summary>
public sealed class OpenWeatherMapProvider : IWeatherProvider
{
    public string Name => "OpenWeatherMap";

    private readonly string apiKey;

    /// <summary>没有 key 就没有可用性，构造直接拒绝，别让空 key 的实例混进降级链白等一次 401。</summary>
    public OpenWeatherMapProvider(string apiKey) => this.apiKey = apiKey?.Trim() ?? "";

    public bool HasKey => apiKey.Length > 0;

    /// <summary>纯函数：构造请求 URL。有坐标用坐标，没有坐标退回城市名。</summary>
    public static string BuildUrl(WeatherQuery query, string apiKey)
    {
        var location = query is { Latitude: not null, Longitude: not null }
            ? string.Format(CultureInfo.InvariantCulture,
                "lat={0}&lon={1}", query.Latitude.Value, query.Longitude.Value)
            : $"q={Uri.EscapeDataString(query.City.Trim())}";
        return $"https://api.openweathermap.org/data/2.5/forecast?{location}" +
            // units=metric 才会给摄氏度，否则给的是开尔文。
            $"&units=metric&appid={Uri.EscapeDataString(apiKey.Trim())}";
    }

    /// <summary>纯函数：构造请求 URL。没有 key 时返回 null，调用方据此跳过整个源。</summary>
    public static string? BuildUrlFor(WeatherQuery query, string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : BuildUrl(query, apiKey);

    /// <summary>
    /// 纯函数：解析响应。3 小时一档的条目按天聚合，跨天与时区都在这里处理。
    ///
    /// <c>dt</c> 是 UTC 秒，而天要按**地点当地**的日历分 —— 不换算的话东八区每天第一条会被算到
    /// 前一天，整个日历的日期整体前移一天。用响应里的 <c>city.timezone</c>（相对 UTC 的秒数偏移）换算。
    /// </summary>
    public static List<WeatherDay>? ParseResponse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array) return null;

            var offset = TimeZoneOffsetSeconds(root);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var buckets = new Dictionary<string, DayBucket>(StringComparer.Ordinal);

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (Timestamp(item, "dt") is not long seconds) continue;
                var local = DateTimeOffset.FromUnixTimeSeconds(seconds + offset);
                var date = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!buckets.TryGetValue(date, out var bucket)) buckets[date] = bucket = new DayBucket();
                bucket.Add(item, local.Hour, Math.Abs(seconds - now));
            }

            var today = DateTimeOffset.FromUnixTimeSeconds(now + offset)
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var days = new List<WeatherDay>();
            foreach (var (date, bucket) in buckets.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var summary = bucket.Summarize();
                var isToday = string.Equals(date, today, StringComparison.Ordinal);
                days.Add(new WeatherDay
                {
                    Date = date,
                    Condition = summary.Condition,
                    // 这是最近的 3 小时预报档，不是实时观测；只在距现在 3 小时内用于当前摘要。
                    CurrentCondition = isToday && summary.CurrentCondition != WeatherCondition.Unknown
                        ? summary.CurrentCondition
                        : null,
                    CurrentTemperature = isToday ? summary.CurrentTemperature : null,
                    CurrentFeelsLike = isToday ? bucket.CurrentFeelsLike : null,
                    CurrentHumidity = isToday ? bucket.CurrentHumidity : null,
                    CurrentPrecipitationProbability = isToday ? bucket.CurrentPrecipitation : null,
                    CurrentWindSpeed = isToday ? bucket.CurrentWindSpeed : null,
                    CurrentWindDescription = isToday ? bucket.CurrentWindDescription : null,
                    CurrentIsDay = isToday ? bucket.CurrentIsDay : null,
                    TempMax = summary.Max,
                    TempMin = summary.Min,
                    // 一天里任一档有雨就值得带伞，取当天最大值而不是正午那一档。
                    PrecipitationProbability = summary.Precipitation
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
        catch (ArgumentOutOfRangeException)
        {
            // dt 超出可表示范围，坏数据不该让整次刷新炸掉。
            return null;
        }
    }

    public async Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
    {
        var url = BuildUrlFor(query, apiKey);
        if (url is null) return null;
        return ParseResponse(await WeatherHttp.GetStringAsync(url, token));
    }

    /// <summary>响应里给的是相对 UTC 的秒数偏移；缺失时按 0 处理，等价于不换算。</summary>
    private static int TimeZoneOffsetSeconds(JsonElement root) =>
        root.TryGetProperty("city", out var city) && city.ValueKind == JsonValueKind.Object &&
        city.TryGetProperty("timezone", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var seconds)
            ? seconds
            : 0;

    private static long? Timestamp(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var seconds)
            ? seconds
            : null;

    /// <summary>
    /// 一天里 3 小时一档的条目。逐档累加，不留全部条目 —— 免费层只有 5 天，
    /// 内存里留几十个小结构没意义，但要留住正午那一档的现象，它代表白天。
    /// </summary>
    private sealed class DayBucket
    {
        private const int MiddayHour = 12;

        private double max = double.NaN;
        private double min = double.NaN;
        private WeatherCondition midday = WeatherCondition.Unknown;
        private int middayDistance = int.MaxValue;
        private WeatherCondition current = WeatherCondition.Unknown;
        private double currentTemperature = double.NaN;
        private long currentDistance = long.MaxValue;
        private int precipitation = -1;

        private bool HasNearbySlot => currentDistance <= 3 * 60 * 60;
        private double? feelsLike;
        private int? humidity;
        private int? slotPrecipitation;
        private double? windSpeed;
        private string? windDescription;
        private bool? isDay;
        public double? CurrentFeelsLike => HasNearbySlot ? feelsLike : null;
        public int? CurrentHumidity => HasNearbySlot ? humidity : null;
        public int? CurrentPrecipitation => HasNearbySlot ? slotPrecipitation : null;
        public double? CurrentWindSpeed => HasNearbySlot ? windSpeed : null;
        public string? CurrentWindDescription => HasNearbySlot ? windDescription : null;
        public bool? CurrentIsDay => HasNearbySlot ? isDay : null;

        public void Add(JsonElement item, int localHour, long distanceFromNow)
        {
            var (maxValue, minValue, temperature) = Temperatures(item);
            if (double.IsFinite(maxValue)) max = double.IsNaN(max) ? maxValue : Math.Max(max, maxValue);
            if (double.IsFinite(minValue)) min = double.IsNaN(min) ? minValue : Math.Min(min, minValue);

            var condition = Condition(item);
            var distance = Math.Abs(localHour - MiddayHour);
            if (distance < middayDistance)
            {
                middayDistance = distance;
                midday = condition;
            }

            if (distanceFromNow < currentDistance)
            {
                currentDistance = distanceFromNow;
                current = condition;
                currentTemperature = temperature;
                var main = item.TryGetProperty("main", out var mainValue) && mainValue.ValueKind == JsonValueKind.Object ? mainValue : default;
                feelsLike = Number(main, "feels_like");
                var humidityValue = Number(main, "humidity");
                humidity = humidityValue is >= 0 and <= 100 && humidityValue == Math.Truncate(humidityValue.Value)
                    ? (int)humidityValue.Value : null;
                slotPrecipitation = Probability(item);
                var wind = item.TryGetProperty("wind", out var windValue) && windValue.ValueKind == JsonValueKind.Object ? windValue : default;
                var speed = Number(wind, "speed");
                windSpeed = speed is >= 0 && double.IsFinite(speed.Value * 3.6) ? speed.Value * 3.6 : null;
                var direction = Number(wind, "deg");
                windDescription = direction is >= 0 and <= 360 ? $"{direction.Value.ToString("0", CultureInfo.InvariantCulture)}°" : null;
                isDay = item.TryGetProperty("sys", out var sys) && sys.ValueKind == JsonValueKind.Object
                    ? Text(sys, "pod") switch { "d" => true, "n" => false, _ => null } : null;
            }

            if (Probability(item) is int value) precipitation = Math.Max(precipitation, value);
        }

        public (WeatherCondition Condition, WeatherCondition CurrentCondition, double? CurrentTemperature,
            double Max, double Min, int? Precipitation) Summarize() =>
            (midday, HasNearbySlot ? current : WeatherCondition.Unknown,
                HasNearbySlot && double.IsFinite(currentTemperature) ? currentTemperature : null,
                max, min, precipitation >= 0 ? precipitation : null);
    }

    private static (double Max, double Min, double Temperature) Temperatures(JsonElement item)
    {
        var main = item.TryGetProperty("main", out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        return (Number(main, "temp_max") ?? double.NaN, Number(main, "temp_min") ?? double.NaN,
            Number(main, "temp") ?? double.NaN);
    }

    private static WeatherCondition Condition(JsonElement item)
    {
        if (!item.TryGetProperty("weather", out var list) || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() == 0) return WeatherCondition.Unknown;
        var first = list[0];
        return first.ValueKind != JsonValueKind.Object ? WeatherCondition.Unknown
            : WeatherCodes.FromDescription(Text(first, "description"));
    }

    // OWM 的 pop 为 0..1，比率转换成 UI 使用的百分数，不能按整数直接读。
    private static int? Probability(JsonElement item) =>
        Number(item, "pop") is double value && value >= 0 && value <= 1
            ? (int)Math.Round(value * 100) : null;

    private static double? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : null;

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

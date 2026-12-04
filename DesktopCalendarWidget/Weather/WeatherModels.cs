using System.Globalization;
using System.Text.Json.Serialization;

namespace DesktopCalendarWidget.Weather;

/// <summary>归一化后的天气现象。各家接口的原始编码不同，先映射到这组值再进 UI。</summary>
public enum WeatherCondition
{
    Unknown,
    Clear,
    PartlyCloudy,
    Overcast,
    Fog,
    Drizzle,
    Rain,
    HeavyRain,
    Snow,
    Thunderstorm
}

/// <summary>用户明确选择的天气地点。坐标决定预报位置，行政区字段用于显示完整路径。</summary>
public sealed class WeatherLocation
{
    public string Query { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Admin1 { get; set; }
    public string? Admin2 { get; set; }
    public string? Admin3 { get; set; }
    public string? Country { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    [JsonIgnore]
    public string DisplayName => string.Join(" · ", new[] { Name, Admin3, Admin2, Admin1, Country }
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Select(x => x!.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase));

    public bool HasCoordinates => double.IsFinite(Latitude) && double.IsFinite(Longitude) &&
        Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180;
}

/// <summary>某一天的天气。日期用 yyyy-MM-dd 文本持久化，与 HolidayEntry 同样的约定。</summary>
public sealed class WeatherDay
{
    public string Date { get; set; } = "";

    public WeatherCondition Condition { get; set; }
    /// <summary>当天实时天气现象。仅当天有值，缺失时回退到日预报现象。</summary>
    public WeatherCondition? CurrentCondition { get; set; }
    /// <summary>
    /// 当天此刻的气温（摄氏度）。仅当天有值，缺失时为 null。
    ///
    /// 和 TempMax 分开是有必要的：今天的格子只显示这个值。
    /// 「今天」显示当日最高温是错的 —— 早晚温差大时，36℃ 的最高温和 30℃ 的体感
    /// 差了六度，用户看到的数字和窗外完全对不上，以为数据不准。未来的日子没有
    /// 实时观测，仍然显示最高/最低，那本来就是预报该给的东西。
    ///
    /// 用可空而不是 NaN：NaN 在没开 AllowNamedFloatingPointLiterals 的 JsonSerializer
    /// 上会直接抛异常，而这个字段要能进出测试用的序列化器。
    /// </summary>
    public double? CurrentTemperature { get; set; }
    // 新字段可空，兼容旧缓存；缺测不能伪装成 0。
    public double? CurrentFeelsLike { get; set; }
    public int? CurrentHumidity { get; set; }
    public double? CurrentUvIndex { get; set; }
    public int? CurrentPrecipitationProbability { get; set; }
    /// <summary>公里/小时；解析时统一单位。</summary>
    public double? CurrentWindSpeed { get; set; }
    public string? CurrentWindDescription { get; set; }
    public int? CurrentAqi { get; set; }
    /// <summary>CN / US，不同标准不能套用相同污染等级。</summary>
    public string? CurrentAqiScale { get; set; }
    public bool? CurrentIsDay { get; set; }

    /// <summary>按日历日期选择现象：当天优先实时观测，其他日期使用日预报。</summary>
    public WeatherCondition ConditionFor(DateTime date) => date.Date == DateValue && CurrentCondition.HasValue
        ? CurrentCondition.Value
        : Condition;

    /// <summary>当天最高温（摄氏度）。缺数据时为 NaN，UI 不显示温度。</summary>
    public double TempMax { get; set; } = double.NaN;

    public double TempMin { get; set; } = double.NaN;

    /// <summary>降水概率（0-100）。接口没给时为 null。</summary>
    public int? PrecipitationProbability { get; set; }

    [JsonIgnore]
    public DateTime DateValue =>
        DateTime.TryParse(Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.Date
            : DateTime.MinValue;

    [JsonIgnore]
    public bool HasTemperature => double.IsFinite(TempMax) && double.IsFinite(TempMin);

    /// <summary>某一天该显示的温度文本。当天有实时观测就只显示它，否则显示最高/最低。</summary>
    public string TemperatureFor(DateTime date)
    {
        if (date.Date == DateValue && CurrentTemperature is double current && double.IsFinite(current))
            return $"{(int)Math.Round(current)}°";
        return HasTemperature ? $"{(int)Math.Round(TempMax)}/{(int)Math.Round(TempMin)}°" : "";
    }
}

/// <summary>一次拉取到的天气快照，同时也是本地缓存文件的格式。</summary>
public sealed class WeatherSnapshot
{
    public string City { get; set; } = "";

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    /// <summary>拉取时刻（UTC）。超过刷新周期后需要重新拉取。</summary>
    public DateTime FetchedAtUtc { get; set; }

    /// <summary>真正提供数据的接口名，状态栏展示用。</summary>
    public string Provider { get; set; } = "";

    public List<WeatherDay> Days { get; set; } = [];

    /// <summary>按日期建索引，供日历取数。损坏缓存里的 null 条目会被忽略。</summary>
    public IReadOnlyDictionary<DateTime, WeatherDay> ToMap() =>
        (Days ?? [])
            .Where(x => x is not null && x.DateValue != DateTime.MinValue)
            .GroupBy(x => x.DateValue)
            .ToDictionary(x => x.Key, x => x.First());
}

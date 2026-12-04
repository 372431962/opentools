namespace DesktopCalendarWidget.Weather;

/// <summary>
/// 天气现象与图标、文案的对照。图标用 emoji（Win10/11 自带彩色字形），文案走 Loc 资源，
/// 因此中文界面显示中文现象名、英文界面显示英文。
/// </summary>
public static class WeatherCodes
{
    /// <summary>Open-Meteo 使用的 WMO 4677 天气代码 → 归一化天气现象。</summary>
    public static WeatherCondition FromWmo(int code) => code switch
    {
        0 => WeatherCondition.Clear,
        1 => WeatherCondition.Clear,
        2 => WeatherCondition.PartlyCloudy,
        3 => WeatherCondition.Overcast,
        45 or 48 => WeatherCondition.Fog,
        51 or 53 or 55 or 56 or 57 => WeatherCondition.Drizzle,
        61 => WeatherCondition.Rain,
        63 or 65 or 66 or 67 or 80 or 81 => WeatherCondition.HeavyRain,
        82 => WeatherCondition.HeavyRain,
        71 or 73 or 75 or 77 or 85 or 86 => WeatherCondition.Snow,
        95 or 96 or 99 => WeatherCondition.Thunderstorm,
        _ => WeatherCondition.Unknown
    };

    /// <summary>
    /// 按文字描述归类。中文源（uapis.cn）与英文源（wttr.in）共用这一个出口。
    ///
    /// uapis 的 <c>weather</c> 官方明说是自由文本而非固定枚举，所以只能按关键字归类。
    /// 判断顺序有讲究：带「雷」「雪」的先判，否则「大雪」会被更宽的「雨」规则先截走。
    /// </summary>
    public static WeatherCondition FromDescription(string? description)
    {
        var text = (description ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return WeatherCondition.Unknown;
        if (Contains(text, "thunder", "雷")) return WeatherCondition.Thunderstorm;
        if (Contains(text, "hail", "冰雹")) return WeatherCondition.Thunderstorm;
        if (Contains(text, "snow", "blizzard", "sleet", "ice", "雪", "冻雨", "雨夹雪"))
            return WeatherCondition.Snow;
        if (Contains(text, "drizzle", "毛毛雨")) return WeatherCondition.Drizzle;
        if (Contains(text, "shower", "阵雨")) return WeatherCondition.Rain;
        if (Contains(text, "rain", "torrential", "雨"))
            return Contains(text, "heavy", "torrential", "大暴雨", "特大暴雨", "暴雨") || text.Contains("大雨")
                ? WeatherCondition.HeavyRain
                : WeatherCondition.Rain;
        if (Contains(text, "fog", "mist", "haze", "smoke", "雾", "霾", "浮尘", "扬沙", "沙尘"))
            return WeatherCondition.Fog;
        if (Contains(text, "overcast", "阴")) return WeatherCondition.Overcast;
        // 「多云」按接口口径就是部分多云，不是阴天：官方给多云时并没有更细的描述，
        // 归到阴会让常见的晴天区间全变成乌云。英文的 partly/scat tered 同理。
        if (Contains(text, "cloud", "多云")) return Contains(text, "partly", "patchy", "scattered", "多云")
            ? WeatherCondition.PartlyCloudy
            : WeatherCondition.Overcast;
        if (Contains(text, "sunny", "clear", "晴")) return WeatherCondition.Clear;
        return WeatherCondition.Unknown;
    }

    private static bool Contains(string text, params string[] keywords) =>
        keywords.Any(keyword => text.Contains(keyword, StringComparison.Ordinal));

    public static string Icon(WeatherCondition condition, bool? isDay) => isDay == false
        ? condition switch
        {
            WeatherCondition.Clear => "🌙",
            WeatherCondition.PartlyCloudy => "☁️",
            _ => Icon(condition)
        }
        : Icon(condition);

    public static string Icon(WeatherCondition condition) => condition switch
    {
        WeatherCondition.Clear => "\u2600\uFE0F",
        WeatherCondition.PartlyCloudy => "\u26C5",
        WeatherCondition.Overcast => "\u2601\uFE0F",
        WeatherCondition.Fog => "\uD83C\uDF2B\uFE0F",
        WeatherCondition.Drizzle => "\uD83C\uDF26\uFE0F",
        WeatherCondition.Rain => "\uD83C\uDF27\uFE0F",
        WeatherCondition.HeavyRain => "\uD83C\uDF27\uFE0F",
        WeatherCondition.Snow => "\uD83C\uDF28\uFE0F",
        WeatherCondition.Thunderstorm => "\u26C8\uFE0F",
        _ => ""
    };

    /// <summary>现象文案。键名即 Loc 资源键，写错直接编译失败。</summary>
    public static string Label(WeatherCondition condition) => condition switch
    {
        WeatherCondition.Clear => Loc.WeatherClear,
        WeatherCondition.PartlyCloudy => Loc.WeatherPartlyCloudy,
        WeatherCondition.Overcast => Loc.WeatherOvercast,
        WeatherCondition.Fog => Loc.WeatherFog,
        WeatherCondition.Drizzle => Loc.WeatherDrizzle,
        WeatherCondition.Rain => Loc.WeatherRain,
        WeatherCondition.HeavyRain => Loc.WeatherHeavyRain,
        WeatherCondition.Snow => Loc.WeatherSnow,
        WeatherCondition.Thunderstorm => Loc.WeatherThunderstorm,
        _ => Loc.WeatherUnknown
    };
}

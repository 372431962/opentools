using DesktopCalendarWidget;
using DesktopCalendarWidget.Translate;
using DesktopCalendarWidget.Update;
using DesktopCalendarWidget.Weather;

internal static class Program
{
    private static int assertions;
    private static int failures;
    private static int tests;

    private static void Equal<T>(T expected, T actual, string message)
    {
        assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected={expected}, actual={actual}");
    }

    private static void True(bool condition, string message)
    {
        assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Run(string name, Action test)
    {
        tests++;
        try { test(); Console.WriteLine($"PASS {name}"); }
        catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex.Message}"); }
    }

    private static int Main()
    {
        // All network samples below are hand-written fixtures, not live responses.
        const string googleSample = """[[["Good weather today.","今天天气很好",null,null,10]],null,"zh-CN"]""";
        const string myMemorySample = """{"responseData":{"translatedText":"It's a nice day."},"responseStatus":200}""";
        const string myMemoryQuota = """{"responseData":{"translatedText":"MYMEMORY WARNING: YOU USED ALL AVAILABLE FREE TRANSLATIONS FOR TODAY"} ,"responseStatus":200}""";
        const string openMeteoSample =
            """{"latitude":39.89,"current":{"time":"2026-09-21T09:00","weather_code":0},"daily":{"time":["2026-09-21","2026-09-22","2026-09-23"],"weather_code":[2,61,3],"temperature_2m_max":[28.4,19.2,21.0],"temperature_2m_min":[18.1,12.3,null],"precipitation_probability_max":[10,80,null]}}""";
        // wttr 的实况只挂在接口标的那一天上，样例日期必须用真今天，
        // 否则 CurrentCondition 会按设计被判为「不在这几天里」而丢掉。
        var wttrToday = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var wttrSample =
            $$"""{"current_condition":[{"temp_C":"23","weatherDesc":[{"value":"Smoky haze"}]}],"weather":[{"date":"{{wttrToday}}","maxtempC":"28","mintempC":"18","hourly":[{"time":"0","weatherDesc":[{"value":"Overcast"}]},{"time":"1200","weatherDesc":[{"value":"Sunny"}]}]}]}""";
        const string geocodeSample =
            """{"results":[{"id":1,"name":"浦东新区","admin2":"上海市","admin1":"上海","country":"中国","latitude":31.22114,"longitude":121.5447},{"id":2,"name":"朝阳区","admin2":"北京市","admin1":"北京","country":"中国","latitude":39.9219,"longitude":116.4436}],"generationtime_ms":0.01}""";
        const string photonSample =
            """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"type":"district","name":"天河区","city":"广州市","state":"广东省","country":"中国","countrycode":"CN"},"geometry":{"type":"Point","coordinates":[113.356424,23.12712]}}]}""";

        // ---- 语种识别 ----
        Run("detect pure chinese", () => Equal(TextLanguage.Chinese, LanguageDetector.Detect("今天天气很好"), "language"));
        Run("detect pure english", () => Equal(TextLanguage.English, LanguageDetector.Detect("good morning"), "language"));
        Run("detect mixed", () => Equal(TextLanguage.Mixed, LanguageDetector.Detect("今天 weather 很好 ok"), "language"));
        Run("detect digits and punctuation only", () => Equal(TextLanguage.Empty, LanguageDetector.Detect("123 456 ！！"), "language"));
        Run("detect empty", () => Equal(TextLanguage.Empty, LanguageDetector.Detect("   "), "language"));
        Run("target of chinese is english", () => Equal(TranslateTarget.English, LanguageDetector.TargetOf("今天"), "target"));
        Run("target of english is chinese", () => Equal(TranslateTarget.Chinese, LanguageDetector.TargetOf("today"), "target"));
        Run("target of digits is refused", () => Equal(null, LanguageDetector.TargetOf("1024"), "target"));

        // ---- 离线词典 ----
        var dictionary = TranslateDictionary.FromEntries(new Dictionary<string, string>
        {
            ["春"] = "spring",
            ["春节"] = "Spring Festival",
            ["今天"] = "today",
            ["天气"] = "weather",
            ["好"] = "good",
            ["Spring Festival"] = "春节",
            ["good"] = "好"
        });
        Run("dictionary prefers the longest entry", () =>
            Equal("Spring Festival", dictionary.Translate("春节", TranslateTarget.English), "zh to en"));
        Run("dictionary keeps unknown characters", () =>
            // 输入里的全角感叹号原样保留，这里也按全角断言。
            Equal("today weather good！", dictionary.Translate("今天天气好！", TranslateTarget.English), "zh to en"));
        Run("dictionary translates a phrase before single words", () =>
            Equal("春节", dictionary.Translate("Spring Festival", TranslateTarget.Chinese), "en to zh"));
        Run("dictionary keeps untranslated words in place", () =>
            Equal("好 xyz", dictionary.Translate("good xyz", TranslateTarget.Chinese), "en to zh"));
        Run("normalize english folds whitespace and case", () =>
            Equal("spring festival", TranslateDictionary.NormalizeEnglish("  Spring   Festival "), "normalize"));

        var embedded = TranslateDictionary.LoadEmbedded();
        Run("embedded dictionary is packaged", () => True(embedded.Count > 500, $"embedded count={embedded.Count}"));
        Run("embedded dictionary covers calendar terms", () =>
            True(embedded.TryLookup("春节", TranslateTarget.English, out var value) && value.Length > 0, "春节 missing"));
        Run("embedded dictionary translates in both directions", () =>
            True(embedded.Translate("国庆节", TranslateTarget.English)!.Length > 0, "zh to en"));
        var offline = new OfflineDictionaryProvider(embedded);
        Run("offline provider returns null when nothing matches", () =>
            Equal(null, offline.TranslateAsync(new TranslateRequest("zzzzz", TranslateTarget.Chinese), default).Result, "no match"));

        // ---- 在线接口的 URL 构造与响应解析（不联网） ----
        Run("google url escapes text", () =>
            True(GoogleTranslateProvider.BuildUrl("今天 天气", TranslateTarget.English).Contains("q=%E4%BB%8A%E5%A4%A9%20", StringComparison.Ordinal), "escape"));
        Run("google url picks target language", () =>
            True(GoogleTranslateProvider.BuildUrl("hi", TranslateTarget.Chinese).Contains("tl=zh-CN", StringComparison.Ordinal), "target"));
        Run("google response joins segments", () =>
            Equal("Good weather today.", GoogleTranslateProvider.ParseResponse(googleSample), "parse"));
        Run("google response rejects junk", () =>
            Equal(null, GoogleTranslateProvider.ParseResponse("{\"a\":1}"), "parse"));
        Run("mymemory url uses language pair", () =>
            True(MyMemoryTranslateProvider.BuildUrl("hi", TranslateTarget.English).Contains("langpair=zh-CN%7Cen", StringComparison.Ordinal), "pair"));
        Run("mymemory response returns text", () =>
            Equal("It's a nice day.", MyMemoryTranslateProvider.ParseResponse(myMemorySample), "parse"));
        Run("mymemory quota message counts as failure", () =>
            Equal(null, MyMemoryTranslateProvider.ParseResponse(myMemoryQuota), "parse"));
        Run("mymemory translation of the word quota is not mistaken for exhaustion", () =>
            Equal("quota", MyMemoryTranslateProvider.ParseResponse("""{"responseData":{"translatedText":"quota"},"responseStatus":200}"""), "parse"));

        // ---- 翻译缓存 ----
        Run("cache stores and returns by direction", () =>
        {
            var cache = new TranslateCache();
            var zhToEn = new TranslateRequest("今天", TranslateTarget.English);
            cache.Set(zhToEn, "today");
            True(cache.TryGet(zhToEn, out var hit), "miss");
            Equal("today", hit, "value");
            True(!cache.TryGet(new TranslateRequest("今天", TranslateTarget.Chinese), out _), "direction leaked");
        });
        Run("cache evicts the oldest entry", () =>
        {
            var cache = new TranslateCache();
            for (var i = 0; i < TranslateCache.MemoryCapacity + 10; i++)
                cache.Set(new TranslateRequest($"w{i}", TranslateTarget.English), $"t{i}");
            True(!cache.TryGet(new TranslateRequest("w0", TranslateTarget.English), out _), "oldest should be evicted");
            True(cache.TryGet(new TranslateRequest($"w{TranslateCache.MemoryCapacity + 9}", TranslateTarget.English), out _), "newest should survive");
        });
        Run("cache survives a disk round trip", () =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "translate-cache-roundtrip.json");
            try
            {
                File.Delete(path);
                var writer = new TranslateCache(path);
                writer.Set(new TranslateRequest("今天", TranslateTarget.English), "today");
                writer.FlushToDisk();
                var reader = new TranslateCache(path);
                True(reader.TryGet(new TranslateRequest("今天", TranslateTarget.English), out var hit), "reload miss");
                Equal("today", hit, "reload value");
            }
            finally { File.Delete(path); }
        });

        // ---- 翻译编排 ----
        Run("auto provider order keeps online first then offline", () =>
        {
            var service = new TranslateService(null, embedded);
            var chain = service.SelectProviders(TranslateService.SettingAuto, true);
            Equal(3, chain.Count, "chain length");
            Equal(TranslateSource.OfflineDictionary, chain[^1].Source, "offline last");
        });
        Run("explicit offline setting skips online providers", () =>
        {
            var service = new TranslateService(null, embedded);
            var chain = service.SelectProviders(TranslateService.SettingOffline, true);
            Equal(1, chain.Count, "chain length");
            Equal(TranslateSource.OfflineDictionary, chain[0].Source, "only offline");
        });
        Run("failed provider falls through to the next", () =>
        {
            var service = new TranslateService(null, embedded, [new FailingProvider(), new FakeProvider("ok")]);
            var outcome = service.TranslateAsync("今天", TranslateService.SettingAuto, false).Result;
            Equal(TranslateStatus.Ok, outcome.Status, "status");
            Equal("ok", outcome.Text, "text");
        });
        Run("offline fallback marks the result as offline", () =>
        {
            var service = new TranslateService(null, embedded, [new FailingProvider()]);
            var outcome = service.TranslateAsync("春节", TranslateService.SettingAuto, true).Result;
            Equal(TranslateStatus.Ok, outcome.Status, "status");
            Equal(true, outcome.IsOffline, "offline flag");
        });
        Run("all providers failing without fallback reports failure", () =>
        {
            var service = new TranslateService(null, embedded, [new FailingProvider()]);
            Equal(TranslateStatus.Failed, service.TranslateAsync("春节", TranslateService.SettingAuto, false).Result.Status, "status");
        });
        Run("empty input is refused without touching providers", () =>
            Equal(TranslateStatus.Empty, new TranslateService(null, embedded, [new FakeProvider("x")]).TranslateAsync("  ", TranslateService.SettingAuto, true).Result.Status, "status"));
        Run("digits only input is refused", () =>
            Equal(TranslateStatus.Unsupported, new TranslateService(null, embedded, [new FakeProvider("x")]).TranslateAsync("2026", TranslateService.SettingAuto, true).Result.Status, "status"));
        Run("oversized input is truncated and chunked", () =>
        {
            LengthRecordingProvider.Reset();
            var service = new TranslateService(null, embedded, [new LengthRecordingProvider()]);
            var outcome = service.TranslateAsync(new string('好', TranslateService.MaxLength + 50), TranslateService.SettingAuto, false).Result;
            Equal(true, outcome.Truncated, "truncated flag");
            Equal(TranslateService.MaxLength, LengthRecordingProvider.TotalLength, "total length");
            True(LengthRecordingProvider.MaxLengthSeen <= TranslateHttp.ChunkLength, "chunk too large");
        });
        Run("translation direction follows truncated text", () =>
        {
            LengthRecordingProvider.Reset();
            var service = new TranslateService(null, embedded, [new LengthRecordingProvider()]);
            var outcome = service.TranslateAsync(new string('a', TranslateService.MaxLength) + new string('好', TranslateService.MaxLength + 1),
                TranslateService.SettingAuto, false).Result;
            Equal(TranslateTarget.Chinese, outcome.Target, "direction of submitted text");
            Equal(TranslateTarget.Chinese, LengthRecordingProvider.TargetSeen, "provider direction");
        });
        Run("second call is served from cache", () =>
        {
            var provider = new CountingProvider();
            var service = new TranslateService(null, embedded, [provider]);
            service.TranslateAsync("今天", TranslateService.SettingAuto, false).Wait();
            var outcome = service.TranslateAsync("今天", TranslateService.SettingAuto, false).Result;
            Equal(true, outcome.FromCache, "cache flag");
            Equal(1, provider.Calls, "provider should be called once");
        });

        // ---- 天气：编码映射与响应解析 ----
        Run("wmo codes map to conditions", () =>
        {
            Equal(WeatherCondition.Clear, WeatherCodes.FromWmo(0), "0");
            Equal(WeatherCondition.PartlyCloudy, WeatherCodes.FromWmo(2), "2");
            Equal(WeatherCondition.Fog, WeatherCodes.FromWmo(45), "45");
            Equal(WeatherCondition.Drizzle, WeatherCodes.FromWmo(53), "53");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromWmo(65), "65");
            Equal(WeatherCondition.Snow, WeatherCodes.FromWmo(73), "73");
            Equal(WeatherCondition.Thunderstorm, WeatherCodes.FromWmo(95), "95");
            Equal(WeatherCondition.Unknown, WeatherCodes.FromWmo(-1), "unknown");
        });
        Run("descriptions map to conditions", () =>
        {
            Equal(WeatherCondition.Thunderstorm, WeatherCodes.FromDescription("Thundery outbreaks possible"), "thunder");
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("Light snow"), "snow");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromDescription("Heavy rain"), "heavy rain");
            Equal(WeatherCondition.Drizzle, WeatherCodes.FromDescription("Light drizzle"), "drizzle");
            Equal(WeatherCondition.PartlyCloudy, WeatherCodes.FromDescription("Partly cloudy"), "partly");
            Equal(WeatherCondition.Overcast, WeatherCodes.FromDescription("Overcast"), "overcast");
            Equal(WeatherCondition.Clear, WeatherCodes.FromDescription("Sunny"), "sunny");
            Equal(WeatherCondition.Unknown, WeatherCodes.FromDescription(""), "empty");
        });
        Run("open-meteo url requests daily fields", () =>
        {
            var url = OpenMeteoWeatherProvider.BuildUrl(39.9075, 116.39723);
            True(url.Contains("current=weather_code", StringComparison.Ordinal), "current weather_code");
            True(url.Contains("weather_code", StringComparison.Ordinal), "weather_code");
            True(url.Contains("temperature_2m_max", StringComparison.Ordinal), "max");
            True(url.Contains("latitude=39.9075", StringComparison.Ordinal), "latitude");
        });
        Run("open-meteo response parses days", () =>
        {
            var days = OpenMeteoWeatherProvider.ParseResponse(openMeteoSample);
            True(days is not null && days.Count == 3, "count");
            Equal(WeatherCondition.Clear, days![0].CurrentCondition, "current condition");
            Equal(WeatherCondition.PartlyCloudy, days![0].Condition, "first condition");
            Equal(28.4, days[0].TempMax, "first max");
            Equal(10, days[0].PrecipitationProbability, "first precip");
            Equal(false, days[2].HasTemperature, "missing temperature");
            Equal(null, days[2].PrecipitationProbability, "missing precip");
        });
        Run("current condition only replaces its matching date forecast", () =>
        {
            var today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var todayForecast = new WeatherDay { Date = today, Condition = WeatherCondition.Drizzle, CurrentCondition = WeatherCondition.Clear, CurrentTemperature = 30.3, TempMax = 36.2, TempMin = 27.1 };
            var futureForecast = new WeatherDay { Date = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Condition = WeatherCondition.Rain };
            Equal(WeatherCondition.Clear, todayForecast.ConditionFor(DateTime.Today), "today prefers current observation");
            Equal(WeatherCondition.Drizzle, todayForecast.ConditionFor(DateTime.Today.AddDays(1)), "today current observation does not leak into tomorrow");
            Equal(WeatherCondition.Rain, futureForecast.ConditionFor(DateTime.Today.AddDays(1)), "future keeps daily forecast");
            // 「今天」只显示实况。显示当日最高温会让数字和窗外对不上：
            // 早晚温差大的日子，最高 36℃ 而此刻 30℃，用户会以为数据不准。
            Equal("30°", todayForecast.TemperatureFor(DateTime.Today), "today shows the live reading");
            Equal("36/27°", todayForecast.TemperatureFor(DateTime.Today.AddDays(1)), "other days show the daily range");
        });
        Run("a day without a live reading falls back to the daily range", () =>
        {
            // 缓存是旧的、或者接口没给 current 温度时，今天也得有东西显示。
            var today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var day = new WeatherDay { Date = today, Condition = WeatherCondition.Clear, TempMax = 24.6, TempMin = 11.2 };
            Equal("25/11°", day.TemperatureFor(DateTime.Today), "falls back to max/min");
            var noTemperature = new WeatherDay { Date = today, Condition = WeatherCondition.Clear };
            Equal("", noTemperature.TemperatureFor(DateTime.Today), "nothing to show when the interface gave no numbers");
        });
        Run("open-meteo reads the live temperature from the current block", () =>
        {
            // 真实响应：实况 30.3℃，而当日最高 36.2℃。这条锁住「今天用实况」这条规则。
            var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var yesterday = DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var tomorrow = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var json = $$$"""
                {"current":{"time":"{{{today}}}T18:00","interval":900,"weather_code":80,"temperature_2m":30.3},
                 "daily":{"time":["{{{yesterday}}}","{{{today}}}","{{{tomorrow}}}"],"weather_code":[51,80,53],
                 "temperature_2m_max":[35.5,36.2,35.6],"temperature_2m_min":[26.6,27.1,26.8],
                 "precipitation_probability_max":[44,8,65]}}
                """;
            var days = OpenMeteoWeatherProvider.ParseResponse(json);
            True(days is not null && days.Count == 3, "count");
            Equal(30.3, days![1].CurrentTemperature ?? 0, "today carries the live reading");
            Equal(WeatherCondition.HeavyRain, days[1].CurrentCondition, "today's live code wins over the daily one");
            Equal("30°", days[1].TemperatureFor(DateTime.Today), "today shows the live reading, not the 36 degree high");
            Equal(null, days[0].CurrentTemperature, "yesterday has no live reading");
            Equal("36/27°", days[2].TemperatureFor(DateTime.Today.AddDays(1)), "tomorrow keeps the forecast range");
        });
        Run("open-meteo response rejects junk", () =>
            Equal(null, OpenMeteoWeatherProvider.ParseResponse("{\"daily\":{}}"), "parse"));
        Run("wttr response parses days", () =>
        {
            var days = WttrInWeatherProvider.ParseResponse(wttrSample);
            True(days is not null && days.Count == 1, "count");
            Equal(WeatherCondition.Clear, days![0].Condition, "daytime condition");
            Equal(WeatherCondition.Fog, days[0].CurrentCondition, "current condition");
            Equal(28.0, days[0].TempMax, "max");
            Equal(18.0, days[0].TempMin, "min");
            Equal(23.0, days[0].CurrentTemperature ?? 0, "current temperature");
        });
        Run("wttr url escapes the city", () =>
            True(WttrInWeatherProvider.BuildUrl("纽约 北京").Contains("%20", StringComparison.Ordinal), "escape"));
        Run("wttr url prefers coordinates over the bare place name", () =>
            True(WttrInWeatherProvider.BuildUrl(new WeatherQuery("中关村", 39.98, 116.31))
                .Contains("/~39.98,116.31?", StringComparison.Ordinal), "coordinate"));
        Run("wttr url falls back to the city without coordinates", () =>
            True(WttrInWeatherProvider.BuildUrl(new WeatherQuery("上海", null, null))
                .Contains(Uri.EscapeDataString("上海"), StringComparison.Ordinal), "city"));
        Run("geocode response parses coordinates", () =>
        {
            var result = WeatherService.ParseGeocode(geocodeSample);
            True(result is not null, "null");
            Equal(31.22114, result!.Value.Latitude, "latitude");
            Equal(121.5447, result.Value.Longitude, "longitude");
        });
        Run("geocode response rejects an empty result", () =>
            Equal(null, WeatherService.ParseGeocode("{\"results\":[]}"), "parse"));
        Run("geocode url requests multiple candidates", () =>
        {
            var url = WeatherService.BuildGeocodeUrl("浦东 新区");
            True(url.Contains("count=10", StringComparison.Ordinal), "candidate count");
            True(url.Contains(Uri.EscapeDataString("浦东 新区"), StringComparison.Ordinal), "query escaped");
        });
        Run("geocode candidates keep district path", () =>
        {
            var locations = WeatherService.ParseGeocodeCandidates(geocodeSample, "浦东新区");
            Equal(2, locations.Count, "candidate count");
            Equal("浦东新区 · 上海市 · 上海 · 中国", locations[0].DisplayName, "district path");
            Equal("浦东新区", locations[0].Query, "query");
            Equal(31.22114, locations[0].Latitude, "latitude");
        });
        Run("geocode candidates reject malformed results", () =>
        {
            Equal(0, WeatherService.ParseGeocodeCandidates("{\"results\":[{\"name\":123},{\"name\":\"bad\",\"latitude\":1}]}" ).Count, "bad candidates");
            Equal(0, WeatherService.ParseGeocodeCandidates("not json").Count, "bad json");
        });
        Run("geocode candidates survive a non-object root", () =>
            // root 是 JSON 数组时 TryGetProperty 抛 InvalidOperationException，必须当无结果处理而不是崩掉。
            Equal(0, WeatherService.ParseGeocodeCandidates("[1,2,3]").Count, "array root"));
        Run("photon candidates parse district path", () =>
        {
            var locations = WeatherService.ParsePhotonCandidates(photonSample, "天河区");
            Equal(1, locations.Count, "photon candidate count");
            Equal("天河区 · 广州市 · 广东省 · 中国", locations[0].DisplayName, "photon district path");
            Equal(113.356424, locations[0].Longitude, "photon longitude");
            Equal(23.12712, locations[0].Latitude, "photon latitude");
        });
        Run("snapshot map keys by date", () =>
        {
            var snapshot = new WeatherSnapshot { Days = [new WeatherDay { Date = "2026-09-21", TempMax = 1, TempMin = 0 }] };
            True(snapshot.ToMap().ContainsKey(new DateTime(2026, 9, 21)), "key");
        });
        Run("startup weather cache warns when city differs", () =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
                $"weather-startup-{Guid.NewGuid():N}.json");
            try
            {
                var snapshot = new WeatherSnapshot { City = "上海", Days = [new WeatherDay { Date = "2026-09-21", TempMax = 20, TempMin = 10 }] };
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(snapshot));
                var service = new WeatherService(path, []);
                service.LoadFromCache("北京");
                True(service.IsStale, "old city's cached weather must be marked stale on first render");
                service.LoadFromCache("上海");
                True(!service.IsStale, "matching city's cache stays fresh");
            }
            finally { File.Delete(path); }
        });
        Run("startup weather cache matches selected coordinates", () =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
                $"weather-location-{Guid.NewGuid():N}.json");
            try
            {
                var snapshot = new WeatherSnapshot
                {
                    City = "浦东新区 · 上海市 · 上海 · 中国", Latitude = 31.22114, Longitude = 121.5447,
                    Days = [new WeatherDay { Date = "2026-09-21", TempMax = 20, TempMin = 10 }]
                };
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(snapshot));
                var service = new WeatherService(path, []);
                var same = new WeatherLocation { Name = "浦东新区", Admin2 = "上海市", Admin1 = "上海", Country = "中国", Latitude = 31.22114, Longitude = 121.5447 };
                var other = new WeatherLocation { Name = "朝阳区", Admin2 = "北京市", Admin1 = "北京", Country = "中国", Latitude = 39.9219, Longitude = 116.4436 };
                service.LoadFromCache("ignored", same);
                Equal(false, service.IsStale, "same coordinates");
                service.LoadFromCache("ignored", other);
                Equal(true, service.IsStale, "different coordinates");
            }
            finally { File.Delete(path); }
        });
        Run("selected location coordinates reach weather provider", () =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
                $"weather-query-{Guid.NewGuid():N}.json");
            try
            {
                var provider = new RecordingWeatherProvider();
                var service = new WeatherService(path, [provider]);
                var location = new WeatherLocation { Name = "浦东新区", Latitude = 31.22114, Longitude = 121.5447 };
                True(service.LoadAsync("浦东新区", location, WeatherService.SettingAuto, null,
                    TimeSpan.Zero, force: true).GetAwaiter().GetResult(), "refresh");
                True(provider.LastQuery is { Latitude: 31.22114, Longitude: 121.5447 }, "query coordinates");
            }
            finally { File.Delete(path); }
        });
        Run("disk cache retains five hundred entries across flushes", () =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "translate-cache-capacity.json");
            try
            {
                File.Delete(path);
                var cache = new TranslateCache(path);
                for (var batch = 0; batch < 3; batch++)
                {
                    for (var i = batch * 200; i < (batch + 1) * 200; i++)
                        cache.Set(new TranslateRequest($"disk{i}", TranslateTarget.English), $"value{i}");
                    cache.FlushToDisk();
                }
                var json = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                Equal(TranslateCache.DiskCapacity, json!.Count, "disk capacity");
                var reloaded = new TranslateCache(path);
                True(reloaded.TryGet(new TranslateRequest("disk100", TranslateTarget.English), out var oldValue), "disk fallback miss");
                Equal("value100", oldValue, "disk fallback value");
                True(!reloaded.TryGet(new TranslateRequest("disk0", TranslateTarget.English), out _), "oldest should be evicted from disk");
            }
            finally { File.Delete(path); }
        });
        Run("weather snapshot ignores null entries", () =>
        {
            var snapshot = new WeatherSnapshot
            {
                Days = [null!, new WeatherDay { Date = "2026-09-21", TempMax = 1, TempMin = 0 }]
            };
            Equal(1, snapshot.ToMap().Count, "map count");
        });
        Run("weather defaults missing temperatures to unavailable", () =>
            Equal(false, new WeatherDay { Date = "2026-09-21" }.HasTemperature, "temperature"));
        Run("weather parsers reject wrong field types", () =>
        {
            Equal(null, OpenMeteoWeatherProvider.ParseResponse("{\"daily\":{\"time\":[123]}}"), "open-meteo wrong type");
            Equal(null, WttrInWeatherProvider.ParseResponse("{\"weather\":[{\"date\":123}]}"), "wttr wrong type");
        });
        Run("small displays clamp window dimensions and visible position", () =>
        {
            Equal(600d, WindowPlacement.ClampSize(820, 720, 600), "height below the usual minimum");
            Equal(560d, WindowPlacement.ClampSize(400, 560, 800), "width minimum");
            Equal(0d, WindowPlacement.ClampPosition(80, 0, 600, 600, 80), "full-height window origin");
            Equal(148d, WindowPlacement.ClampPosition(1000, 48, 800, 700, 80), "offscreen position");
            Equal(-900d, WindowPlacement.ClampPosition(double.NaN, -900, 600, 600, 80), "secondary monitor origin");
        });
        Run("forced weather refresh waits for an active request", () =>
            ForcedWeatherRefreshAsync().GetAwaiter().GetResult());
        Run("update url is built from the repository constant", () =>
            Equal($"https://api.github.com/repos/{UpdateService.Repository}/releases/latest",
                UpdateService.BuildLatestUrl(), "latest url"));
        Run("update parser picks the msi asset and ignores others", () =>
        {
            var info = UpdateService.ParseLatestRelease("""
                {"tag_name":"v1.6.0","name":"DesktopCalendarWidget 1.6.0","html_url":"https://github.com/x/y/releases/tag/v1.6.0",
                 "assets":[{"name":"notes.txt","browser_download_url":"https://example.test/notes.txt"},
                           {"name":"app-win-x64.msi","browser_download_url":"https://example.test/app.msi","size":2097152}]}
                """);
            True(info is not null, "parsed");
            Equal("1.6.0", info!.VersionText, "version text");
            Equal("DesktopCalendarWidget 1.6.0", info.Title, "title");
            Equal("https://example.test/app.msi", info.InstallerUrl, "installer url");
            Equal(2097152L, info.InstallerBytes, "installer bytes");
        });
        Run("update parser keeps releases without an installer", () =>
        {
            var info = UpdateService.ParseLatestRelease("""{"tag_name":"1.7.0","assets":[]}""");
            True(info is not null, "parsed");
            Equal(null, info!.InstallerUrl, "no installer");
            Equal(UpdateService.ReleasePageUrl, info.ReleaseUrl, "release url fallback");
            Equal("1.7.0", info.Title, "title falls back to version");
        });
        Run("update parser rejects malformed releases", () =>
        {
            foreach (var json in new[] { "[]", "{}", "{", """{"tag_name":"vabc"}""", """{"tag_name":1.6}""", """{"assets":"msi"}""" })
                Equal(null, UpdateService.ParseLatestRelease(json), "junk release");
        });
        Run("invalid latest release is a failed check, not up to date", () =>
        {
            Equal(null, UpdateService.NewerRelease("{\"tag_name\":\"v1.5.0\"}", new Version(1, 5, 1)), "older release");
            Equal("1.6.0", UpdateService.NewerRelease("{\"tag_name\":\"v1.6.0\"}", new Version(1, 5, 1))!.VersionText, "new release");
            try
            {
                UpdateService.NewerRelease("{\"tag_name\":\"broken\"}", new Version(1, 5, 1));
                throw new InvalidOperationException("unparseable release treated as up to date");
            }
            catch (InvalidDataException) { assertions++; }
        });
        Run("update version parser normalizes tags", () =>
        {
            Equal("1.6.0", UpdateService.ParseVersion("v1.6.0")!.ToString(3), "v prefix");
            Equal("1.6.0", UpdateService.ParseVersion(" 1.6 ")!.ToString(3), "two segments pad");
            Equal("1.6.0", UpdateService.ParseVersion("1.6.0-beta")!.ToString(3), "prerelease suffix");
            Equal(null, UpdateService.ParseVersion("1..6"), "empty segment");
            Equal(null, UpdateService.ParseVersion("1.6.0.0.0"), "too many segments");
            Equal(null, UpdateService.ParseVersion(null), "null");
        });
        Run("current version is read from the assembly", () =>
        {
            var current = UpdateService.CurrentVersion;
            True(current.Major > 0, $"major={current.Major}");
            Equal(current.ToString(3), UpdateService.CurrentVersionText, "version text");
        });
        Run("download ratio handles unknown content length", () =>
        {
            Equal(0.5, new DownloadProgress(50, 100).Ratio, "halfway");
            Equal(null, new DownloadProgress(50, 0).Ratio, "no total");
        });
        Run("checksum file lookup handles both formats", () =>
        {
            const string sums = "abc123  DesktopCalendarWidget-1.6.0-win-x64.msi\nDEF456 *other.zip\n";
            Equal("abc123", UpdateService.FindChecksum(sums, "DesktopCalendarWidget-1.6.0-win-x64.msi"), "plain entry");
            Equal("DEF456", UpdateService.FindChecksum(sums, "other.zip"), "starred entry");
            Equal(null, UpdateService.FindChecksum(sums, "missing.msi"), "absent entry");
        });
        Run("installer checksum verification fails closed", () =>
        {
            var path = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
                $"DesktopCalendarWidget-{Guid.NewGuid():N}.msi");
            var bytes = new byte[] { 10, 20, 30, 40 };
            File.WriteAllBytes(path, bytes);
            try
            {
                var info = new UpdateInfo(new Version(1, 6, 0), "", "", "", bytes.Length, "https://example.test/SHA256SUMS.txt");
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                void Verify(UpdateInfo release, string sums) => UpdateService.VerifyChecksumAsync(release, path, sums).GetAwaiter().GetResult();
                void Reject(UpdateInfo release, string sums)
                {
                    try { Verify(release, sums); throw new InvalidOperationException("unverified installer accepted"); }
                    catch (InvalidDataException) { assertions++; }
                }
                Verify(info, $"{hash}  {Path.GetFileName(path)}");
                Reject(info, "");
                Reject(info, $"abc123  {Path.GetFileName(path)}");
                Reject(info, $"{new string('0', 64)}  {Path.GetFileName(path)}");
                Reject(info with { InstallerBytes = bytes.Length + 1 }, $"{hash}  {Path.GetFileName(path)}");
            }
            finally { File.Delete(path); }
        });
        Run("release parser also collects the checksum asset", () =>
        {
            var info = UpdateService.ParseLatestRelease("""
                {"tag_name":"v1.6.0","assets":[
                   {"name":"app-win-x64.msi","browser_download_url":"https://example.test/app.msi","size":1024},
                   {"name":"SHA256SUMS.txt","browser_download_url":"https://example.test/SHA256SUMS.txt"}]}
                """);
            Equal("https://example.test/app.msi", info!.InstallerUrl, "installer");
            Equal("https://example.test/SHA256SUMS.txt", info.ChecksumsUrl, "checksums");
        });

        // ---- 节假日解析 ----
        Run("holiday parser reads timor style payload", () =>
        {
            var list = HolidayService.Parse(System.Text.Json.JsonDocument.Parse("""
                {"code":0,"holiday":{
                  "2026-10-01":{"holiday":true,"name":"国庆节","date":"2026-10-01"},
                  "2026-09-26":{"holiday":false,"name":"国庆节补班","date":"2026-09-26","target":"国庆节"}}}
                """).RootElement);
            Equal(2, list.Count, "count");
            var off = list.Single(x => x.Date == "2026-10-01");
            Equal(true, off.IsHoliday, "holiday flag");
            Equal(false, off.IsWorkday, "not a workday");
            var work = list.Single(x => x.Date == "2026-09-26");
            Equal(true, work.IsWorkday, "workday flag");
            Equal(false, work.IsHoliday, "workday is not a holiday");
            Equal("国庆节调休", work.Name, "workday name from target");
        });
        Run("holiday parser prefers workday on duplicate dates", () =>
        {
            var list = HolidayService.Parse(System.Text.Json.JsonDocument.Parse("""
                [{"date":"2026-05-01","name":"劳动节","isHoliday":true},
                 {"date":"2026-05-01","name":"劳动节补班","isWorkday":true}]
                """).RootElement);
            Equal(1, list.Count, "deduplicated");
            Equal(true, list[0].IsWorkday, "workday wins");
        });
        Run("holiday parser drops unusable records", () =>
        {
            var list = HolidayService.Parse(System.Text.Json.JsonDocument.Parse("""
                {"holiday":{"a":{"holiday":true,"name":"x","date":"not-a-date"},
                            "b":{"holiday":true,"name":"y"}}}
                """).RootElement);
            Equal(0, list.Count, "all dropped");
        });

        // ---- 配置迁移 ----
        Run("legacy settings migrate to weekly rest", () =>
        {
            var legacy = new WidgetSettings { SingleRestDay = SingleRestDay.Sunday };
            SettingsService.Migrate(legacy);
            Equal(RestPattern.Weekly, legacy.RestPattern, "pattern");
            Equal((int?)WidgetSettings.CurrentSettingsVersion, legacy.SettingsVersion, "version stamped");
        });
        Run("legacy settings without a rest day stay unmarked", () =>
        {
            var legacy = new WidgetSettings { SingleRestDay = SingleRestDay.None };
            SettingsService.Migrate(legacy);
            Equal(RestPattern.None, legacy.RestPattern, "pattern");
        });
        Run("already migrated settings are left untouched", () =>
        {
            var current = new WidgetSettings
            {
                SettingsVersion = WidgetSettings.CurrentSettingsVersion,
                SingleRestDay = SingleRestDay.Saturday
            };
            SettingsService.Migrate(current);
            Equal(RestPattern.None, current.RestPattern, "pattern kept");
        });
        Run("copy from keeps the same reference and transfers values", () =>
        {
            var target = new WidgetSettings();
            target.CopyFrom(new WidgetSettings { Width = 700, WeatherCity = "上海" });
            Equal(700d, target.Width, "width");
            Equal("上海", target.WeatherCity, "city");
        });
        Run("legacy opacity field is ignored while other settings load", () =>
        {
            var restored = System.Text.Json.JsonSerializer.Deserialize<WidgetSettings>(
                """{"Opacity":0.5,"Width":700,"WeatherCity":"上海"}""");
            True(restored is not null, "settings loaded");
            Equal(700d, restored!.Width, "width");
            Equal("上海", restored.WeatherCity, "city");
            Equal(null, restored.WeatherLocation, "legacy location stays empty");
        });
        Run("settings from before the dock feature load as undocked", () =>
        {
            // 1.7.0 写下的 settings.json 里没有这个字段，反序列化必须退回 None，
            // 否则窗口会拿着空字符串去解析贴边方向，落进一个认不出来的分支。
            var restored = System.Text.Json.JsonSerializer.Deserialize<WidgetSettings>(
                """{"TranslateLeft":120,"TranslateTop":80,"TranslateWidth":560,"TranslateHeight":421}""");
            True(restored is not null, "settings loaded");
            Equal("None", restored!.TranslateDockEdge, "undocked");
        });
        Run("the dock edge survives a settings round trip", () =>
        {
            var settings = new WidgetSettings { TranslateDockEdge = "Right" };
            var json = System.Text.Json.JsonSerializer.Serialize(settings);
            var restored = System.Text.Json.JsonSerializer.Deserialize<WidgetSettings>(json);
            Equal("Right", restored!.TranslateDockEdge, "dock edge");
        });
        Run("copy from transfers every persisted field", () =>
        {
            // 配置字段全是可写属性；任何一个加进 WidgetSettings 却忘了加进 CopyFrom 的字段，
            // 在这里都会表现为「拷不过去」。
            static object Marker(string name, Type type)
            {
                if (type == typeof(string)) return "marker-" + name;
                if (type == typeof(WeatherLocation)) return new WeatherLocation { Query = "marker", Name = "marker", Latitude = 1.25, Longitude = 2.5 };
                if (type == typeof(bool)) return true;
                if (type == typeof(int)) return 987654;
                if (type == typeof(int?)) return 987654;
                if (type == typeof(double)) return 0.314;
                if (type == typeof(DateTime) || type == typeof(DateTime?))
                    return new DateTime(2031, 4, 5, 6, 7, 8, DateTimeKind.Utc);
                if (type.IsEnum)
                {
                    var values = Enum.GetValues(type);
                    return values.GetValue(values.Length - 1)!;
                }
                throw new InvalidOperationException("unhandled type " + type);
            }
            var props = typeof(WidgetSettings).GetProperties()
                .Where(p => p.CanWrite && p.SetMethod is { IsPublic: true } &&
                            p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Length == 0)
                .ToList();
            True(props.Count >= 29, $"expected the persisted fields, got {props.Count}");
            var source = new WidgetSettings();
            var target = new WidgetSettings();
            foreach (var p in props) p.SetValue(source, Marker(p.Name, p.PropertyType));
            target.CopyFrom(source);
            foreach (var p in props)
            {
                var expected = p.GetValue(source);
                var actual = p.GetValue(target);
                True(Equals(expected, actual), $"{p.Name} not copied: expected={expected} actual={actual}");
            }
        });

        // ---- 农历 ----
        Run("settings edit preserves update state written while dialog was open", () =>
        {
            var live = new WidgetSettings { WeatherCity = "北京" };
            var editor = live.Clone();
            editor.WeatherCity = "上海";
            var checkedAt = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            live.LastUpdateCheckUtc = checkedAt;
            live.SkippedUpdateVersion = "1.6.0";
            live.ApplyEditedSettings(editor);
            Equal("上海", live.WeatherCity, "edited preference");
            Equal(checkedAt, live.LastUpdateCheckUtc, "fresh check timestamp");
            Equal("1.6.0", live.SkippedUpdateVersion, "skip choice");
        });
        Run("lunar converter labels the new year day", () =>
        {
            Equal("正月", LunarCalendarConverter.Format(new DateTime(2026, 2, 17)), "first day of the first month");
            Equal("初二", LunarCalendarConverter.Format(new DateTime(2026, 2, 18)), "second day");
        });
        Run("lunar stem branch follows the sixty year cycle", () =>
        {
            Equal("乙巳", LunarCalendarConverter.StemBranchOf(2025), "2025");
            Equal("丙午", LunarCalendarConverter.StemBranchOf(2026), "2026");
            Equal("甲子", LunarCalendarConverter.StemBranchOf(1984), "cycle start");
            Equal("", LunarCalendarConverter.StemBranchOf(3), "before the epoch");
        });
        Run("lunar year label is built from the stem branch", () =>
        {
            // 测试工程没有嵌入 resx，Loc 会退回键名，这里只确认标签能算出来且不抛异常。
            True(LunarCalendarConverter.GetYearLabel(new DateTime(2026, 1, 15)).Length > 0, "before spring festival");
            True(LunarCalendarConverter.GetYearLabel(new DateTime(2026, 6, 1)).Length > 0, "after spring festival");
        });
        Run("lunar converter handles out-of-range dates", () =>
        {
            Equal("", LunarCalendarConverter.Format(new DateTime(1900, 1, 1)), "too early");
            Equal("", LunarCalendarConverter.GetYearLabel(new DateTime(1900, 1, 1)), "too early label");
        });

        // ---- 贴边自动隐藏的几何 ----
        // 1920x1080 单屏、任务栏在底部，工作区就是 (0,0,1920,1040)。
        var work = new ScreenRect(0, 0, 1920, 1040);
        Run("snap to left edge", () =>
        {
            var hit = TranslateEdgeGeometry.Snap(8, 300, 500, 396, work);
            Equal(DockEdge.Left, hit.Edge, "edge");
            Equal(0.0, hit.Left, "flush to work area left");
            Equal(300.0, hit.Top, "cross axis kept");
        });
        Run("snap to right edge", () =>
        {
            var hit = TranslateEdgeGeometry.Snap(1405, 300, 500, 396, work);
            Equal(DockEdge.Right, hit.Edge, "edge");
            Equal(1420.0, hit.Left, "flush to work area right");
        });
        Run("snap to top edge", () =>
        {
            var hit = TranslateEdgeGeometry.Snap(600, 5, 500, 396, work);
            Equal(DockEdge.Top, hit.Edge, "edge");
            Equal(0.0, hit.Top, "flush to work area top");
            Equal(600.0, hit.Left, "cross axis kept");
        });
        Run("snap to bottom edge", () =>
        {
            var hit = TranslateEdgeGeometry.Snap(600, 635, 500, 396, work);
            Equal(DockEdge.Bottom, hit.Edge, "edge");
            Equal(644.0, hit.Top, "flush to work area bottom");
        });
        Run("do not snap when far from every edge", () =>
        {
            Equal(DockEdge.None, TranslateEdgeGeometry.Snap(600, 300, 500, 396, work).Edge, "centered");
        });
        Run("do not snap just outside the threshold", () =>
        {
            Equal(DockEdge.None, TranslateEdgeGeometry.Snap(49, 300, 500, 396, work).Edge, "49px away");
        });
        Run("snap inside the widened threshold", () =>
        {
            // 往边上甩，手停在离边 40px 是最常见的一次；旧判据 20px 以内才吸，这次就没反应。
            Equal(DockEdge.Left, TranslateEdgeGeometry.Snap(40, 300, 500, 396, work).Edge, "40px away");
        });
        Run("snap when the window is dragged half off screen", () =>
        {
            // 拖过头是常态，不吸住窗口就永远找不回来了。
            var hit = TranslateEdgeGeometry.Snap(-15, 300, 500, 396, work);
            Equal(DockEdge.Left, hit.Edge, "edge");
            Equal(0.0, hit.Left, "pulled back on screen");
        });
        Run("dragging far past an edge still snaps to that edge", () =>
        {
            // 越界多少都算贴上：判据取绝对值的话，越是用力往边上甩越不吸。
            var hit = TranslateEdgeGeometry.Snap(-320, 300, 500, 396, work);
            Equal(DockEdge.Left, hit.Edge, "edge");
            Equal(0.0, hit.Left, "pulled back flush to the left");
            Equal(300.0, hit.Top, "cross axis kept");
        });
        Run("an overshoot pulls the window back instead of following it off screen", () =>
        {
            // 甩过头还会把窗口带进屏幕里，不会记住一个屏幕外的位置下次开不出来。
            var hit = TranslateEdgeGeometry.Snap(600, 1200, 500, 396, work);
            Equal(DockEdge.Bottom, hit.Edge, "edge");
            Equal(644.0, hit.Top, "flush to work area bottom");
        });
        Run("nearest edge wins over the declared priority", () =>
        {
            // 左 5px、上 1px：上边更近就该贴上边，不能因为左右优先就贴到左边去。
            Equal(DockEdge.Top, TranslateEdgeGeometry.Snap(5, 1, 500, 396, work).Edge, "nearest");
        });
        Run("equal distances prefer a vertical edge", () =>
        {
            Equal(DockEdge.Left, TranslateEdgeGeometry.Snap(10, 10, 500, 396, work).Edge, "tie goes to left");
        });
        Run("snap ignores an empty work area", () =>
        {
            Equal(DockEdge.None, TranslateEdgeGeometry.Snap(0, 0, 500, 396, default).Edge, "degenerate screen");
        });
        Run("aligning pulls a window hanging off the work area back in", () =>
        {
            var hit = TranslateEdgeGeometry.Aligned(DockEdge.Left, work, -30, 1200, 500, 396);
            Equal(0.0, hit.Left, "left edge");
            // 垂直方向掉到屏幕下面去了，夹回工作区，窗口才抓得到。
            Equal(644.0, hit.Top, "top clamped into work area");
        });
        Run("aligning keeps a window already inside untouched", () =>
        {
            var hit = TranslateEdgeGeometry.Aligned(DockEdge.Right, work, 1200, 300, 500, 396);
            Equal(1420.0, hit.Left, "flush to right");
            Equal(300.0, hit.Top, "top unchanged");
        });
        Run("aligning without a dock edge does not move the window", () =>
        {
            var hit = TranslateEdgeGeometry.Aligned(DockEdge.None, work, 600, 300, 500, 396);
            Equal(DockEdge.None, hit.Edge, "edge");
            Equal(600.0, hit.Left, "left unchanged");
            Equal(300.0, hit.Top, "top unchanged");
        });
        Run("collapsed tab keeps the left edge anchored", () =>
        {
            var rect = TranslateEdgeGeometry.Collapsed(DockEdge.Left, work, 0, 300, 500, 396);
            Equal(0.0, rect.Left, "left edge");
            Equal(TranslateEdgeGeometry.HiddenThickness, rect.Width, "pill thickness");
            Equal(TranslateEdgeGeometry.TabLength, rect.Height, "pill length");
            Equal(418.0, rect.Top, "centered on the expanded window");
        });
        Run("collapsed tab keeps the right edge anchored", () =>
        {
            var rect = TranslateEdgeGeometry.Collapsed(DockEdge.Right, work, 1420, 300, 500, 396);
            Equal(work.Right, rect.Left + rect.Width, "right edge");
            Equal(1880.0, rect.Left, "left of the pill");
        });
        Run("collapsed tab keeps the top edge anchored", () =>
        {
            var rect = TranslateEdgeGeometry.Collapsed(DockEdge.Top, work, 600, 0, 500, 396);
            Equal(0.0, rect.Top, "top edge");
            Equal(TranslateEdgeGeometry.TabLength, rect.Width, "tab length");
            Equal(TranslateEdgeGeometry.HiddenThickness, rect.Height, "thin");
        });
        Run("collapsed tab keeps the bottom edge anchored", () =>
        {
            var rect = TranslateEdgeGeometry.Collapsed(DockEdge.Bottom, work, 600, 644, 500, 396);
            Equal(1040.0, rect.Top + rect.Height, "bottom edge");
        });
        Run("collapsed tab stays reachable near a screen corner", () =>
        {
            // 展开窗口顶到屏幕左上角时，窄条不能跟着跑到负坐标里去。
            var rect = TranslateEdgeGeometry.Collapsed(DockEdge.Left, work, 0, 0, 500, 396);
            True(rect.Top >= 0, "tab not above the work area");
            True(rect.Top + rect.Height <= 1040, "tab not below the work area");
        });
        Run("collapsing and expanding round trips on every edge", () =>
        {
            // 反复收起展开不能让窗口慢慢漂走：这就是把展开矩形单独记下来的理由。
            foreach (var edge in new[] { DockEdge.Left, DockEdge.Right, DockEdge.Top, DockEdge.Bottom })
            {
                var hit = TranslateEdgeGeometry.Aligned(
                    edge, work, 700, 300, 500, 396);
                var tab = TranslateEdgeGeometry.Collapsed(edge, work, hit.Left, hit.Top, 500, 396);
                var back = TranslateEdgeGeometry.ExpandedFromTab(edge, work, tab, 500, 396);
                Equal(hit.Left, back.Left, $"{edge} left");
                Equal(hit.Top, back.Top, $"{edge} top");
            }
        });
        Run("expanding a tab keeps the edge it was docked to", () =>
        {
            var rect = TranslateEdgeGeometry.ExpandedFromTab(
                DockEdge.Right, work, new ScreenRect(1880, 400, 40, 160), 500, 396);
            Equal(work.Right, rect.Left + rect.Width, "still on the right edge");
        });
        Run("expanding a tab without a dock edge leaves it where it was dropped", () =>
        {
            var rect = TranslateEdgeGeometry.ExpandedFromTab(
                DockEdge.None, work, new ScreenRect(800, 400, 40, 160), 500, 396);
            Equal(800.0, rect.Left, "left");
            Equal(400.0, rect.Top, "top");
        });
        Run("the collapsed pill is a click target, not a hairline", () =>
        {
            // 改成点一下才展开之后，厚度就是命中率本身：触屏的最小可点尺寸公认是 36px 左右，
            // 20px 的边条在"必须点中"之后会显得怎么点都点不上。
            True(TranslateEdgeGeometry.HiddenThickness >= 36,
                $"pill is only {TranslateEdgeGeometry.HiddenThickness}px thick");
            True(TranslateEdgeGeometry.TabLength >= 140,
                $"pill is only {TranslateEdgeGeometry.TabLength}px long");
        });
        Run("nearest docks even when the window is far from every edge", () =>
        {
            // 顶栏按钮点了就该有反应，不能因为摆在桌面正中间就什么都不发生。
            // 这块屏幕 1920x1040，(700,300) 离上边 300、离左边 700，最近的自然是上边。
            var hit = TranslateEdgeGeometry.Nearest(700, 300, 500, 396, work);
            Equal(DockEdge.Top, hit.Edge, "closest edge");
            Equal(0.0, hit.Top, "flush to the top");
            Equal(700.0, hit.Left, "cross axis kept");
        });
        Run("nearest picks the bottom edge for a low window", () =>
        {
            Equal(DockEdge.Bottom,
                TranslateEdgeGeometry.Nearest(700, 500, 500, 396, work).Edge, "closest edge is the bottom one");
        });
        Run("nearest ignores an empty work area", () =>
        {
            Equal(DockEdge.None, TranslateEdgeGeometry.Nearest(0, 0, 500, 396, default).Edge, "degenerate screen");
        });
        Run("auto hide needs the pointer to be off the window", () =>
        {
            // 光标还在窗口里就收不得：展开动画期间胶囊 Stretch 铺满整窗，
            // 撑开的瞬间正文会收到一次假的 MouseLeave，那时人根本没移开鼠标。
            True(!TranslateEdgeGeometry.ShouldAutoHide(true, false, pointerInside: true, typing: false), "pointer still inside");
            True(TranslateEdgeGeometry.ShouldAutoHide(true, false, pointerInside: false, typing: false), "pointer left");
        });
        Run("auto hide stands down while a pointer is held", () =>
        {
            // 手指还按着就别收：收走的正是用户正在操作的东西。
            True(!TranslateEdgeGeometry.ShouldAutoHide(true, true, pointerInside: false, typing: false), "held");
        });
        Run("auto hide stands down while the user is typing", () =>
        {
            // 把鼠标挪去别处（拖选原文、看参考页）再接着敲键盘很常见。
            // 只按光标位置判定的话，收起的会是正在输入的那扇窗。
            // 注意「正在输入」由最近一次敲键决定，不是「输入框还拿着焦点」——
            // 后者点过一次就一直为真，窗口再也不会自动收。
            True(!TranslateEdgeGeometry.ShouldAutoHide(true, false, pointerInside: false, typing: true), "typing");
        });
        Run("auto hide stands down when the window is not docked", () =>
        {
            True(!TranslateEdgeGeometry.ShouldAutoHide(false, false, pointerInside: false, typing: false), "undocked");
        });
        Run("the collapse scale matches the pill proportions on a vertical edge", () =>
        {
            var (x, y) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Left, 500, 396);
            Equal(TranslateEdgeGeometry.HiddenThickness / 500d, x, "thickness over width");
            Equal(TranslateEdgeGeometry.TabLength / 396d, y, "pill length over height");
        });
        Run("the collapse scale swaps axes on a horizontal edge", () =>
        {
            // 横贴时胶囊是横的：长边沿 X，短边沿 Y。两轴写反动画就会拉扁。
            var (x, y) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Top, 500, 396);
            Equal(TranslateEdgeGeometry.TabLength / 500d, x, "pill length over width");
            Equal(TranslateEdgeGeometry.HiddenThickness / 396d, y, "thickness over height");
        });
        Run("the collapse scale is never zero or inverted", () =>
        {
            // 动画终点除以这个比例做反向，比例一旦为 0 就会除出 Infinity，窄条直接消失。
            var (x, y) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Left, 0, 0);
            True(x >= 0 && x <= 1, "x in range for a zero-sized window");
            True(y >= 0 && y <= 1, "y in range for a zero-sized window");
            var (big, tall) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Left, 5, 5);
            True(big <= 1 && tall <= 1, "a window smaller than the tab does not scale past 1");
        });
        Run("the collapse scale follows a resized window", () =>
        {
            // 比例得随窗口尺寸变，否则用户把窗口拉宽后正文和窄条就对不齐。
            var (narrow, _) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Left, 500, 396);
            var (wide, _) = TranslateEdgeGeometry.CollapsedScale(DockEdge.Left, 1000, 396);
            True(narrow > wide, "a wider window shrinks further to reach the same tab");
        });

        // ---- 速译卡片的落位 ----
        var card = new ScreenRect(0, 0, 340, 120);
        var screen = new ScreenRect(0, 0, 1920, 1040);
        Run("a card away from the edges opens to the lower right of the cursor", () =>
        {
            var spot = CursorPlacement.Near(800, 500, card.Width, card.Height, screen);
            Equal(800 + CursorPlacement.DefaultGap, spot.Left, "right of the cursor");
            Equal(500 + CursorPlacement.DefaultGap, spot.Top, "below the cursor");
        });
        Run("a card by the right edge flips to the left of the cursor", () =>
        {
            // 贴着右边缘还往右下开，等于把结果开出屏外——用户看到的又是"按了没反应"。
            var spot = CursorPlacement.Near(1900, 500, card.Width, card.Height, screen);
            Equal(1900 - CursorPlacement.DefaultGap - 340, spot.Left, "flipped to the left");
            True(spot.Left + card.Width <= screen.Right, "fully on screen");
        });
        Run("a card by the bottom edge flips above the cursor", () =>
        {
            // 任务栏在底部，工作区下沿就是最常见的越界方向。
            var spot = CursorPlacement.Near(800, 1000, card.Width, card.Height, screen);
            Equal(1000 - CursorPlacement.DefaultGap - 120, spot.Top, "flipped above");
            True(spot.Top + card.Height <= screen.Bottom, "fully on screen");
        });
        Run("a card larger than the work area stays on screen instead of vanishing", () =>
        {
            var spot = CursorPlacement.Near(1000, 900, 3000, 2000, screen);
            Equal(0.0, spot.Left, "clamped to the work area left");
            Equal(0.0, spot.Top, "clamped to the work area top");
        });
        Run("placement without a usable work area keeps the cursor point", () =>
        {
            // 拿不到显示器信息时宁可怕一点也不能丢到屏外，坐标原样交回去由调用方决定。
            var spot = CursorPlacement.Near(100, 200, card.Width, card.Height, default);
            Equal(100.0, spot.Left, "left");
            Equal(200.0, spot.Top, "top");
        });
        Run("physical cursor pixels become DIP at the monitor scale", () =>
        {
            Equal(200.0, CursorPlacement.ToDip(400, 0, 0, 2), "150% scaling");
            Equal(100.0, CursorPlacement.ToDip(400, 100, -50, 2), "offset origins subtract before dividing");
        });
        Run("an unreadable scale leaves the coordinate alone", () =>
        {
            // 取不到 DPI 就当 100%：偏一点还能看见，除以 0 会变成 Infinity 直接飞走。
            Equal(400.0, CursorPlacement.ToDip(400, 0, 0, 0), "scale 0");
            Equal(400.0, CursorPlacement.ToDip(400, 0, 0, double.NaN), "scale NaN");
            Equal(0.0, CursorPlacement.ToDip(double.NaN, 0, 0, 1), "NaN cursor");
        });

        // ---- uapis.cn ----
        Run("uapis url carries the city and both paid modules", () =>
        {
            var url = UapisWeatherProvider.BuildUrl("北京");
            True(url.Contains("city=%E5%8C%97%E4%BA%AC"), "city escaped: " + url);
            True(url.Contains("extended=true"), "extended");
            True(url.Contains("forecast=true"), "forecast");
        });
        Run("uapis ignores coordinates because it only knows place names", () =>
        {
            // 这家不认经纬度。用户精确到区/县靠的是地名，坐标得主动丢掉。
            var url = UapisWeatherProvider.BuildUrl(new WeatherQuery("天河区", 23.13, 113.36));
            True(url.Contains("city="), "queried by name: " + url);
            True(!url.Contains("lat") && !url.Contains("lon"), "no coordinates: " + url);
        });
        Run("uapis parses the live observation onto today", () =>
        {
            var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var json = $$"""
                {"city":"北京","weather":"中度霾","temperature":25,"temp_max":25,"temp_min":13,
                 "forecast":[{"date":"{{today}}","weather_day":"多云","temp_max":25,"temp_min":13,"pop":0},
                             {"date":"2099-01-02","weather_day":"小雨","temp_max":18,"temp_min":9,"pop":80}]}
                """;
            var days = UapisWeatherProvider.ParseResponse(json);
            True(days is not null, "parsed");
            var now = days![0];
            Equal(WeatherCondition.Fog, now.CurrentCondition!.Value, "live condition");
            Equal(25d, now.CurrentTemperature!.Value, "live temperature");
            Equal(80, days[1].PrecipitationProbability!.Value, "precipitation probability");
        });
        Run("uapis reads the daytime condition and not the night one", () =>
        {
            // 拿夜里的当整天，白天的大雨就看不见了。
            var json = """{"forecast":[{"date":"2099-03-03","weather_day":"大雨","weather_night":"晴","temp_max":20,"temp_min":15}]}""";
            Equal(WeatherCondition.HeavyRain, UapisWeatherProvider.ParseResponse(json)![0].Condition, "daytime");
        });
        Run("uapis refuses a response without a forecast array", () =>
        {
            Equal(null, UapisWeatherProvider.ParseResponse("""{"city":"北京","weather":"晴"}"""), "no forecast");
            Equal(null, UapisWeatherProvider.ParseResponse("""{"forecast":[]}"""), "empty forecast");
            Equal(null, UapisWeatherProvider.ParseResponse("not json"), "broken json");
        });

        // ---- OpenWeatherMap ----
        Run("openweathermap needs a key to build any url", () =>
        {
            var query = new WeatherQuery("北京", 39.9, 116.4);
            Equal(null, OpenWeatherMapProvider.BuildUrlFor(query, ""), "empty key");
            Equal(null, OpenWeatherMapProvider.BuildUrlFor(query, "   "), "blank key");
            Equal(null, OpenWeatherMapProvider.BuildUrlFor(query, null), "missing key");
        });
        Run("openweathermap prefers coordinates and falls back to the city name", () =>
        {
            var withCoordinates = OpenWeatherMapProvider.BuildUrl(new WeatherQuery("北京", 39.9, 116.4), "k1");
            True(withCoordinates.Contains("lat=39.9&lon=116.4"), "coordinates: " + withCoordinates);
            True(withCoordinates.Contains("units=metric"), "celsius: " + withCoordinates);
            True(withCoordinates.Contains("appid=k1"), "key: " + withCoordinates);
            var byName = OpenWeatherMapProvider.BuildUrl(new WeatherQuery("广 州", null, null), "k1");
            True(byName.Contains("q=%E5%B9%BF%20%E5%B7%9E"), "city escaped: " + byName);
        });
        Run("openweathermap refuses to fetch without a key", () =>
        {
            var provider = new OpenWeatherMapProvider("");
            True(!provider.HasKey, "no key");
            Equal(null, provider.GetDaysAsync(new WeatherQuery("北京", null, null), default).GetAwaiter().GetResult(),
                "returns without touching the network");
        });
        Run("openweathermap aggregates three hour slots into days", () =>
        {
            var json = """
                {"city":{"timezone":0},
                 "list":[
                  {"dt":1767225600,"main":{"temp":8.2,"temp_max":10,"temp_min":6},"weather":[{"description":"light rain"}],"pop":0.20},
                  {"dt":1767236400,"main":{"temp":9.1,"temp_max":11,"temp_min":7},"weather":[{"description":"clear sky"}],"pop":0},
                  {"dt":1767312000,"main":{"temp":12.0,"temp_max":14,"temp_min":9},"weather":[{"description":"broken clouds"}],"pop":0.55}]}
                """;
            var days = OpenWeatherMapProvider.ParseResponse(json);
            True(days is not null, "parsed");
            Equal(2, days!.Count, "grouped into two days");
            Equal(11d, days[0].TempMax, "highest of the first day");
            Equal(6d, days[0].TempMin, "lowest of the first day");
            Equal(20, days[0].PrecipitationProbability!.Value, "any rain means an umbrella");
            Equal(14d, days[1].TempMax, "highest of the second day");
        });
        Run("openweathermap buckets days by the local timezone", () =>
        {
            // dt 是 UTC，东八区必须按当地日历分天。不换算整个日历会整体前移一天。
            const int gmt8 = 8 * 3600;
            var utcMidnight = 1767225600; // 2026-01-01 00:00:00 UTC
            var json = $$"""
                {"city":{"timezone":{{gmt8}}},
                 "list":[
                  {"dt":{{utcMidnight}},"main":{"temp":5,"temp_max":6,"temp_min":3},"weather":[{"description":"clear"}],"pop":0},
                  {"dt":{{utcMidnight + 86400}},"main":{"temp":7,"temp_max":8,"temp_min":4},"weather":[{"description":"clear"}],"pop":0}]}
                """;
            var days = OpenWeatherMapProvider.ParseResponse(json);
            Equal(2, days!.Count, "two days");
            Equal("2026-01-01", days[0].Date, "first bucket is local the 1st");
            Equal("2026-01-02", days[1].Date, "second bucket is local the 2nd");
        });
        Run("openweathermap reports the nearest slot as the live observation", () =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var json = $$"""
                {"city":{"timezone":0},
                 "list":[
                  {"dt":{{now}},"main":{"temp":21.5,"temp_max":23,"temp_min":19},"weather":[{"description":"scattered clouds"}],"pop":0},
                  {"dt":{{now + 10800}},"main":{"temp":24.0,"temp_max":25,"temp_min":21},"weather":[{"description":"sunny"}],"pop":0}]}
                """;
            var days = OpenWeatherMapProvider.ParseResponse(json);
            Equal(21.5d, days![0].CurrentTemperature!.Value, "nearest slot");
            Equal(WeatherCondition.PartlyCloudy, days[0].CurrentCondition!.Value, "live condition");
        });
        Run("openweathermap refuses a response without a list", () =>
        {
            Equal(null, OpenWeatherMapProvider.ParseResponse("""{"cod":401,"message":"Invalid API key"}"""), "error payload");
            Equal(null, OpenWeatherMapProvider.ParseResponse("""{"list":[]}"""), "empty list");
            Equal(null, OpenWeatherMapProvider.ParseResponse("not json"), "broken json");
        });

        // ---- 接口选择 ----
        Run("auto prefers uapis and keeps the keyless fallbacks", () =>
        {
            var chain = WeatherService.BuildProviders(WeatherService.SettingAuto, null);
            Equal("uapis.cn", chain[0].Name, "uapis first");
            Equal(3, chain.Count, "three keyless sources");
            True(chain.All(x => x is not OpenWeatherMapProvider), "no key means no OpenWeatherMap");
        });
        Run("auto inserts openweathermap only when a key was given", () =>
        {
            var chain = WeatherService.BuildProviders(WeatherService.SettingAuto, "  key  ");
            Equal(4, chain.Count, "four sources");
            Equal("OpenWeatherMap", chain[1].Name, "right after uapis");
            True(chain.Any(x => x is OpenWeatherMapProvider { HasKey: true }), "key trimmed and kept");
        });
        Run("each single source selects exactly one provider", () =>
        {
            Equal(1, WeatherService.BuildProviders(WeatherService.SettingUapis, null).Count, "uapis");
            Equal(1, WeatherService.BuildProviders(WeatherService.SettingOpenMeteo, null).Count, "open-meteo");
            Equal(1, WeatherService.BuildProviders(WeatherService.SettingWttrIn, null).Count, "wttr");
        });
        Run("openweathermap alone without a key yields nothing usable", () =>
        {
            // 空链会被 WeatherService 读成「全部失败」，所以界面必须自己拦住并提示。
            Equal(0, WeatherService.BuildProviders(WeatherService.SettingOpenWeatherMap, "").Count, "no provider");
            True(!WeatherService.HasUsableProvider(WeatherService.SettingOpenWeatherMap, ""), "not usable");
            True(WeatherService.HasUsableProvider(WeatherService.SettingOpenWeatherMap, "k"), "usable with a key");
        });
        Run("an unknown provider setting falls back to automatic", () =>
        {
            // 坏字符串不该让天气整个哑掉。
            var chain = WeatherService.BuildProviders("nonsense", null);
            Equal("uapis.cn", chain[0].Name, "auto chain");
            Equal(3, chain.Count, "three sources");
        });
        Run("settings from before the weather source switch load as automatic", () =>
        {
            var restored = System.Text.Json.JsonSerializer.Deserialize<WidgetSettings>(
                """{"ShowWeather":true,"WeatherCity":"上海"}""");
            Equal("auto", restored!.WeatherProvider, "provider");
            Equal("", restored.WeatherApiKey, "no key");
        });
        Run("the weather source and key survive a settings round trip", () =>
        {
            var settings = new WidgetSettings { WeatherProvider = "openweathermap", WeatherApiKey = "secret" };
            var restored = System.Text.Json.JsonSerializer.Deserialize<WidgetSettings>(
                System.Text.Json.JsonSerializer.Serialize(settings));
            Equal("openweathermap", restored!.WeatherProvider, "provider");
            Equal("secret", restored.WeatherApiKey, "key");
        });

        // ---- 中文天气现象 ----
        Run("chinese conditions map to the normalized set", () =>
        {
            Equal(WeatherCondition.Clear, WeatherCodes.FromDescription("晴"), "晴");
            Equal(WeatherCondition.PartlyCloudy, WeatherCodes.FromDescription("多云"), "多云");
            // 中文天气现象是口语化的，没有 cloud / overcast 那样的前缀，只能按含字判断：
            // 「阴」独用才算阴，「阴天」会先被带「天」的规则截走，所以只认它单独出现。
            Equal(WeatherCondition.Overcast, WeatherCodes.FromDescription("阴"), "阴");
            Equal(WeatherCondition.Rain, WeatherCodes.FromDescription("小雨"), "小雨");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromDescription("大雨"), "大雨");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromDescription("暴雨"), "暴雨");
            Equal(WeatherCondition.Rain, WeatherCodes.FromDescription("阵雨"), "阵雨");
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("小雪"), "小雪");
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("大雪"), "大雪");
            Equal(WeatherCondition.Thunderstorm, WeatherCodes.FromDescription("雷阵雨"), "雷阵雨");
            Equal(WeatherCondition.Fog, WeatherCodes.FromDescription("大雾"), "大雾");
            Equal(WeatherCondition.Fog, WeatherCodes.FromDescription("中度霾"), "中度霾");
        });
        Run("heavily qualified chinese conditions keep their intensity", () =>
        {
            // 「雨」这条规则比「雪」「雷」宽，顺序反了「大雪」会被当成普通雨。
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("雨夹雪"), "sleet");
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("冻雨"), "freezing rain");
            Equal(WeatherCondition.Thunderstorm, WeatherCodes.FromDescription("雷阵雨伴有冰雹"), "thunder with hail");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromDescription("大暴雨"), "torrential");
            Equal(WeatherCondition.Fog, WeatherCodes.FromDescription("扬沙"), "blowing sand");
        });
        Run("english conditions still map the same way", () =>
        {
            // wttr.in 那条老路径不能被中文改动弄坏。
            Equal(WeatherCondition.Clear, WeatherCodes.FromDescription("Sunny"), "sunny");
            Equal(WeatherCondition.PartlyCloudy, WeatherCodes.FromDescription("Partly cloudy"), "partly cloudy");
            Equal(WeatherCondition.Overcast, WeatherCodes.FromDescription("Overcast"), "overcast");
            Equal(WeatherCondition.Rain, WeatherCodes.FromDescription("Light rain"), "light rain");
            Equal(WeatherCondition.HeavyRain, WeatherCodes.FromDescription("Heavy rain"), "heavy rain");
            Equal(WeatherCondition.Snow, WeatherCodes.FromDescription("Patchy snow nearby"), "snow");
            Equal(WeatherCondition.Fog, WeatherCodes.FromDescription("Haze"), "haze");
            Equal(WeatherCondition.Thunderstorm, WeatherCodes.FromDescription("Thundery outbreaks possible"), "thunder");
        });

        Run("weather hourly metrics use full date not hour offset", () =>
        {
            var days = OpenMeteoWeatherProvider.ParseResponse("""
                {"current":{"time":"2026-10-23T14:15","temperature_2m":16,"apparent_temperature":12,"relative_humidity_2m":0,"is_day":0},
                "hourly":{"time":["2026-10-22T14:00","2026-10-23T14:00"],"precipitation_probability":[99,0],"uv_index":[9,0]},
                "daily":{"time":["2026-10-23"],"temperature_2m_max":[17],"temperature_2m_min":[9]}}
                """);
            Equal(12.0, days![0].CurrentFeelsLike, "feels like");
            Equal(0, days[0].CurrentHumidity, "valid zero humidity");
            Equal(0, days[0].CurrentPrecipitationProbability, "today zero probability");
            Equal(0.0, days[0].CurrentUvIndex, "today zero UV");
            Equal(false, days[0].CurrentIsDay, "night");
        });
        Run("uapis extended metrics stay optional and daily rain is not current rain", () =>
        {
            var today = DateTime.Today.ToString("yyyy-MM-dd");
            var days = UapisWeatherProvider.ParseResponse($$"""
                {"weather":"晴","temperature":16,"feels_like":12,"humidity":52,"uv":0,"aqi":106,
                "forecast":[{"date":"{{today}}","weather_day":"晴","temp_max":17,"temp_min":9,"pop":80}]}
                """);
            Equal(12.0, days![0].CurrentFeelsLike, "feels like");
            Equal(52, days[0].CurrentHumidity, "humidity");
            Equal(0.0, days[0].CurrentUvIndex, "valid zero UV");
            Equal(106, days[0].CurrentAqi, "AQI");
            Equal("CN", days[0].CurrentAqiScale, "AQI standard");
            Equal(null, days[0].CurrentPrecipitationProbability, "not daily rain");
        });
        Run("optional air quality rejects malformed data", () =>
        {
            Equal(0, OpenMeteoWeatherProvider.ParseAirQualityResponse("""{"current":{"time":"2026-10-23T14:00","us_aqi":0}}""")!.Value.Aqi, "valid zero");
            Equal(null, OpenMeteoWeatherProvider.ParseAirQualityResponse("not json"), "bad JSON");
            Equal(null, OpenMeteoWeatherProvider.ParseAirQualityResponse("""{"current":{"time":"bad","us_aqi":20}}"""), "bad date");
        });
        Run("night icon and retry delay are bounded", () =>
        {
            Equal("🌙", WeatherCodes.Icon(WeatherCondition.Clear, false), "clear night");
            Equal(WeatherCodes.Icon(WeatherCondition.Clear), WeatherCodes.Icon(WeatherCondition.Clear, null), "unknown day");
            Equal(TimeSpan.FromMinutes(2), WeatherService.RetryDelay(1), "first retry");
            Equal(TimeSpan.FromMinutes(30), WeatherService.RetryDelay(100), "capped retry");
        });

        Run("weather failures back off automatic requests but force bypasses", () =>
            WeatherBackoffAsync().GetAwaiter().GetResult());
        Run("weather cancellation does not advance retry", () =>
            WeatherCancellationAsync().GetAwaiter().GetResult());
        Run("weather cache hit keeps the map reference stable", () =>
            WeatherMapIdentityAsync().GetAwaiter().GetResult());
        Run("wttr current enrichment preserves zero and rejects invalid humidity", () =>
        {
            var today = DateTime.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var days = WttrInWeatherProvider.ParseResponse($$"""
                {"current_condition":[{"FeelsLikeC":"-2.5","humidity":"0","uvIndex":"0","windspeedKmph":"12","winddir16Point":"NW"}],
                 "weather":[{"date":"{{today}}","maxtempC":"8","mintempC":"-3"},{"date":"2099-01-01"}]}
                """);
            Equal(-2.5, days![0].CurrentFeelsLike, "feels like");
            Equal(0, days[0].CurrentHumidity, "zero humidity");
            Equal(0.0, days[0].CurrentUvIndex, "zero UV");
            Equal(12.0, days[0].CurrentWindSpeed, "km/h");
            Equal("NW", days[0].CurrentWindDescription, "direction");
            Equal(null, days[1].CurrentFeelsLike, "not future current");
            var invalid = WttrInWeatherProvider.ParseResponse($$"""
                {"current_condition":[{"humidity":"101","uvIndex":"-1","windspeedKmph":"-2"}],"weather":[{"date":"{{today}}"}]}
                """);
            Equal(null, invalid![0].CurrentHumidity, "invalid humidity");
            Equal(null, invalid[0].CurrentUvIndex, "negative UV");
            Equal(null, invalid[0].CurrentWindSpeed, "negative wind");
        });
        Run("OWM nearest forecast slot enriches metrics in normalized units", () =>
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var days = OpenWeatherMapProvider.ParseResponse($$"""
                {"city":{"timezone":0},"list":[{"dt":{{now}},"main":{"temp":8,"temp_max":10,"temp_min":5,"feels_like":4,"humidity":61},
                 "pop":0.42,"wind":{"speed":5,"deg":270},"sys":{"pod":"n"} }]}
                """);
            Equal(4.0, days![0].CurrentFeelsLike, "feels like");
            Equal(61, days[0].CurrentHumidity, "humidity");
            Equal(42, days[0].CurrentPrecipitationProbability, "ratio converted");
            Equal(18.0, days[0].CurrentWindSpeed, "m/s to km/h");
            Equal("270°", days[0].CurrentWindDescription, "direction");
            Equal(false, days[0].CurrentIsDay, "night forecast");
            Equal(null, days[0].CurrentUvIndex, "missing UV remains absent");
        });

        Run("OWM distant forecast slot does not pretend to be current", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var distant = now.AddHours(now.Hour >= 4 ? -4 : 4).ToUnixTimeSeconds();
            var days = OpenWeatherMapProvider.ParseResponse($$"""
                {"city":{"timezone":0},"list":[{"dt":{{distant}},"main":{"temp":8,"temp_max":10,"temp_min":5,"feels_like":4,"humidity":61},
                 "pop":0.42,"wind":{"speed":5,"deg":270},"sys":{"pod":"n"} }]}
                """);
            Equal(null, days![0].CurrentTemperature, "distant temperature");
            Equal(null, days[0].CurrentFeelsLike, "distant feels like");
            Equal(null, days[0].CurrentHumidity, "distant humidity");
            Equal(null, days[0].CurrentWindSpeed, "distant wind");
            Equal(null, days[0].CurrentIsDay, "distant day state");
            Equal(42, days[0].PrecipitationProbability, "daily forecast still retained");
        });

        Console.WriteLine($"{tests} tests, {assertions} assertions, {failures} failures");
        return failures == 0 ? 0 : 1;
    }

    private static string WeatherTestPath() => Path.Combine(
        Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
        $"weather-behavior-{Guid.NewGuid():N}.json");

    private static WeatherLocation TestWeatherLocation(double latitude = 39.9) =>
        new() { Name = "Fixture", Latitude = latitude, Longitude = 116.4 };

    private static async Task WeatherBackoffAsync()
    {
        var path = WeatherTestPath();
        var provider = new ControlledWeatherProvider();
        var service = new WeatherService(path, [provider]);
        var location = TestWeatherLocation();
        try
        {
            var before = DateTime.UtcNow;
            Equal(false, await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, false), "failed update");
            Equal(1, provider.Calls, "first attempt");
            True(service.NextRetryUtc >= before + TimeSpan.FromMinutes(2), "initial retry scheduled");
            True(service.NextRetryUtc <= DateTime.UtcNow + TimeSpan.FromMinutes(2), "initial retry bounded");
            var retry = service.NextRetryUtc;
            Equal(false, await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, false), "automatic suppressed");
            Equal(1, provider.Calls, "no second provider call");
            Equal(retry, service.NextRetryUtc, "suppression does not extend retry");
            await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, true);
            Equal(2, provider.Calls, "forced bypass");
            True(service.NextRetryUtc >= DateTime.UtcNow + TimeSpan.FromMinutes(3), "second failure increases retry");

            before = DateTime.UtcNow;
            await service.LoadAsync("Fixture", TestWeatherLocation(40), "auto", null, TimeSpan.Zero, false);
            Equal(3, provider.Calls, "location change bypasses old retry");
            True(service.NextRetryUtc >= before + TimeSpan.FromMinutes(2) &&
                service.NextRetryUtc <= DateTime.UtcNow + TimeSpan.FromMinutes(2), "location resets failure count");
            before = DateTime.UtcNow;
            await service.LoadAsync("Fixture", TestWeatherLocation(40), "wttrin", null, TimeSpan.Zero, false);
            Equal(4, provider.Calls, "provider change bypasses old retry");
            True(service.NextRetryUtc >= before + TimeSpan.FromMinutes(2) &&
                service.NextRetryUtc <= DateTime.UtcNow + TimeSpan.FromMinutes(2), "provider resets failure count");
        }
        finally { File.Delete(path); }
    }

    private static async Task WeatherCancellationAsync()
    {
        var path = WeatherTestPath();
        var provider = new ControlledWeatherProvider();
        var service = new WeatherService(path, [provider]);
        var location = TestWeatherLocation();
        try
        {
            await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, false);
            var retry = service.NextRetryUtc;
            using var cancellation = new CancellationTokenSource();
            provider.OnCall = token => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); };
            var canceled = false;
            try
            {
                await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, true, cancellation.Token);
            }
            catch (OperationCanceledException) { canceled = true; }
            True(canceled, "caller cancellation propagated");
            Equal(retry, service.NextRetryUtc, "cancellation preserves existing retry");
            Equal(false, service.IsLoading, "loading released after cancellation");
            provider.OnCall = null;
            await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.Zero, false);
            Equal(2, provider.Calls, "cancellation did not invalidate suppression");
        }
        finally { File.Delete(path); }
    }

    private static async Task WeatherMapIdentityAsync()
    {
        var path = WeatherTestPath();
        var provider = new ControlledWeatherProvider { Succeed = true };
        var service = new WeatherService(path, [provider]);
        var location = TestWeatherLocation();
        try
        {
            True(await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.FromHours(1), false), "initial load");
            var map = service.Map;
            var snapshot = service.Current;
            Equal(false, await service.LoadAsync("Fixture", location, "auto", null, TimeSpan.FromHours(1), false), "cache hit");
            True(ReferenceEquals(map, service.Map), "same map instance");
            True(ReferenceEquals(snapshot, service.Current), "same snapshot instance");
            Equal(1, provider.Calls, "cache hit skips provider");
            Equal(DateTime.MinValue, service.NextRetryUtc, "success has no pending retry");
        }
        finally { File.Delete(path); }
    }

    private sealed class ControlledWeatherProvider : IWeatherProvider
    {
        public string Name => "Controlled";
        public int Calls { get; private set; }
        public bool Succeed { get; set; }
        public Action<CancellationToken>? OnCall { get; set; }
        public Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
        {
            Calls++;
            OnCall?.Invoke(token);
            if (!Succeed) throw new HttpRequestException("Fixture failure");
            return Task.FromResult<List<WeatherDay>?>([new WeatherDay { Date = "2026-10-23", TempMax = 20, TempMin = 10 }]);
        }
    }

    private static async Task ForcedWeatherRefreshAsync()
    {
        var path = Path.Combine(Environment.GetEnvironmentVariable("PI_SCRATCH_DIR") ?? AppContext.BaseDirectory,
            $"weather-refresh-{Guid.NewGuid():N}.json");
        var provider = new BlockingWeatherProvider();
        try
        {
            var snapshot = new WeatherSnapshot
            {
                City = "北京", Latitude = 39.9, Longitude = 116.4, FetchedAtUtc = DateTime.UtcNow,
                Provider = "Cached", Days = [new WeatherDay { Date = "2026-09-21", TempMax = 20, TempMin = 10 }]
            };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(snapshot));
            var service = new WeatherService(path, [provider]);
            var first = service.LoadAsync("北京", WeatherService.SettingAuto, null, TimeSpan.Zero, force: true);
            await provider.FirstStarted.WaitAsync(TimeSpan.FromSeconds(5));
            var second = service.LoadAsync("北京", WeatherService.SettingAuto, null, TimeSpan.Zero, force: true);
            provider.ReleaseFirst();
            True(await first, "initial refresh");
            True(await second, "forced request must run after initial refresh");
            Equal(2, provider.Calls, "both requests reached provider");
        }
        finally
        {
            provider.ReleaseFirst();
            File.Delete(path);
        }
    }

    private sealed class BlockingWeatherProvider : IWeatherProvider
    {
        private readonly TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "Test";
        public int Calls { get; private set; }
        public Task FirstStarted => firstStarted.Task;
        public void ReleaseFirst() => release.TrySetResult();
        public async Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
        {
            Calls++;
            if (Calls == 1)
            {
                firstStarted.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return [new WeatherDay { Date = "2026-09-21", TempMax = 20, TempMin = 10 }];
        }
    }
    private sealed class RecordingWeatherProvider : IWeatherProvider
    {
        public string Name => "Recording";
        public WeatherQuery? LastQuery { get; private set; }
        public Task<List<WeatherDay>?> GetDaysAsync(WeatherQuery query, CancellationToken token)
        {
            LastQuery = query;
            return Task.FromResult<List<WeatherDay>?>([new WeatherDay { Date = "2026-09-21", TempMax = 20, TempMin = 10 }]);
        }
    }


    private sealed class FakeProvider(string text) : ITranslateProvider
    {
        public string Name => "Fake";
        public TranslateSource Source => TranslateSource.Google;
        public Task<string?> TranslateAsync(TranslateRequest request, CancellationToken token) => Task.FromResult<string?>(text);
    }

    private sealed class FailingProvider : ITranslateProvider
    {
        public string Name => "Failing";
        public TranslateSource Source => TranslateSource.MyMemory;
        public Task<string?> TranslateAsync(TranslateRequest request, CancellationToken token) =>
            throw new HttpRequestException("fixture failure");
    }

    private sealed class CountingProvider : ITranslateProvider
    {
        public int Calls { get; private set; }
        public string Name => "Counting";
        public TranslateSource Source => TranslateSource.Google;
        public Task<string?> TranslateAsync(TranslateRequest request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<string?>("counted");
        }
    }

    private sealed class LengthRecordingProvider : ITranslateProvider
    {
        public static int TotalLength;
        public static int MaxLengthSeen;
        public static TranslateTarget? TargetSeen;
        public string Name => "Length";
        public TranslateSource Source => TranslateSource.Google;
        public static void Reset() { TotalLength = 0; MaxLengthSeen = 0; TargetSeen = null; }
        public Task<string?> TranslateAsync(TranslateRequest request, CancellationToken token)
        {
            TotalLength += request.Text.Length;
            MaxLengthSeen = Math.Max(MaxLengthSeen, request.Text.Length);
            TargetSeen = request.Target;
            return Task.FromResult<string?>("x");
        }
    }
}

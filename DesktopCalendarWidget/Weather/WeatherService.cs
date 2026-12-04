using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopCalendarWidget.Weather;

/// <summary>
/// 天气服务：把城市名解析成坐标，按优先级找可用数据源，缓存到本地供日历随时取用。
/// 拉取失败时继续用上次的快照（哪怕已经过期），这样断网时日历不会一夜之间全空。
/// </summary>
public sealed class WeatherService
{
    public const string DefaultCity = WidgetSettings.DefaultWeatherCity;

    // 配置里天气接口的取值。以字符串存，与 TranslateService 那组常量同一个约定。
    /// <summary>依次尝试所有可用数据源。</summary>
    public const string SettingAuto = "auto";
    /// <summary>只用 uapis.cn。</summary>
    public const string SettingUapis = "uapis";
    /// <summary>只用 OpenWeatherMap，需要自备 API Key。</summary>
    public const string SettingOpenWeatherMap = "openweathermap";
    /// <summary>只用 Open-Meteo。</summary>
    public const string SettingOpenMeteo = "openmeteo";
    /// <summary>只用 wttr.in。</summary>
    public const string SettingWttrIn = "wttrin";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private readonly string cachePath;
    private readonly List<IWeatherProvider> providers;
    private string? lastRequestKey;
    private int consecutiveFailures;
    public DateTime NextRetryUtc { get; private set; }

    public static TimeSpan RetryDelay(int failures) => TimeSpan.FromMinutes(
        Math.Min(30, 2 * Math.Pow(2, Math.Clamp(failures - 1, 0, 4))));

    /// <summary>同一进程内串行化刷新：缓存文件只有一个，两个实例同时写会互相覆盖。</summary>
    private readonly SemaphoreSlim refreshGate = new(1, 1);

    public WeatherService(string cachePath, IEnumerable<IWeatherProvider>? providers = null)
    {
        this.cachePath = cachePath;
        this.providers = providers?.ToList() ?? [];
    }

    /// <summary>
    /// 按配置排出这次要用的数据源。
    ///
    /// 「自动」把免 key 的源排在前面，OpenWeatherMap 只在用户填了 key 时才插进来 —— 挂件开箱即用
    /// 靠的就是这一条，把一个必然 401 的接口排前面只会每次刷新都白等一次。
    /// 配置里认不出来的值按「自动」处理，坏字符串不该让天气整个哑掉。
    /// </summary>
    public static List<IWeatherProvider> BuildProviders(string? provider, string? openWeatherMapKey)
    {
        var key = (openWeatherMapKey ?? "").Trim();
        var weatherMap = key.Length > 0 ? new OpenWeatherMapProvider(key) : null;
        return provider switch
        {
            SettingUapis => [new UapisWeatherProvider()],
            SettingOpenWeatherMap => weatherMap is not null ? [weatherMap] : [],
            SettingOpenMeteo => [new OpenMeteoWeatherProvider()],
            SettingWttrIn => [new WttrInWeatherProvider()],
            // 认不出来也走这里：与 SettingAuto 共用同一条链。
            _ => weatherMap is null
                ? [new UapisWeatherProvider(), new OpenMeteoWeatherProvider(), new WttrInWeatherProvider()]
                : [new UapisWeatherProvider(), weatherMap, new OpenMeteoWeatherProvider(), new WttrInWeatherProvider()]
        };
    }

    /// <summary>这次可用的数据源全被配掉了：选了需要 key 的接口却没填 key。</summary>
    public static bool HasUsableProvider(string? provider, string? openWeatherMapKey) =>
        BuildProviders(provider, openWeatherMapKey).Count > 0;

    /// <summary>按日期索引的日历取数入口。</summary>
    public IReadOnlyDictionary<DateTime, WeatherDay> Map { get; private set; } = new Dictionary<DateTime, WeatherDay>();

    /// <summary>当前可用的天气快照；一次都没成功过时为 null。</summary>
    public WeatherSnapshot? Current { get; private set; }

    /// <summary>是否正在拉取，UI 用来避免重复触发。</summary>
    public bool IsLoading { get; private set; }

    /// <summary>
    /// 当前快照是旧数据：要么这次拉取没成功、还在用上次的缓存，要么缓存属于别的城市。
    /// 断网时不能让日历一夜之间全空，所以继续显示旧数据，但要标出来。
    /// </summary>
    public bool IsStale { get; private set; }

    /// <summary>同步载入本地缓存，让首屏直接显示上次的天气，不必等第一次联网刷新。</summary>
    public void LoadFromCache(string? requestedCity = null, WeatherLocation? location = null)
    {
        try
        {
            if (!File.Exists(cachePath)) return;
            var snapshot = ParseCache(File.ReadAllText(cachePath));
            if (snapshot is not null)
            {
                SetCurrent(snapshot);
                IsStale = location is not null && location.HasCoordinates
                    ? !CoordinatesMatch(snapshot.Latitude, snapshot.Longitude, location.Latitude, location.Longitude)
                    : requestedCity is not null && !string.Equals(snapshot.City, requestedCity.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 取天气。<paramref name="force"/> 为 false 时，缓存没过期就直接返回缓存；
    /// 拉取全部失败时回退到旧缓存。返回是否发生了真正的网络更新。
    /// </summary>
    public Task<bool> LoadAsync(
        string city, string? provider, string? openWeatherMapKey,
        TimeSpan maxAge, bool force, CancellationToken token = default) =>
        LoadAsync(city, null, provider, openWeatherMapKey, maxAge, force, token);

    /// <summary>
    /// <paramref name="provider"/> 只在构造时没注入数据源时才起作用 —— 注入了就只用注入的那些
    /// （测试靠这个喂假数据源），没注入才按配置现排一条链。
    /// </summary>
    public async Task<bool> LoadAsync(
        string city, WeatherLocation? location, string? provider, string? openWeatherMapKey,
        TimeSpan maxAge, bool force, CancellationToken token = default)
    {
        if (IsLoading && !force) return false;
        await refreshGate.WaitAsync(token);
        IsLoading = true;
        try
        {
            var wanted = string.IsNullOrWhiteSpace(city) ? DefaultCity : city.Trim();
            var requestKey = FormattableString.Invariant($"{wanted}|{location?.Latitude}|{location?.Longitude}|{provider}|{openWeatherMapKey}");
            var sameRequest = lastRequestKey == requestKey;
            if (!sameRequest) { consecutiveFailures = 0; NextRetryUtc = DateTime.MinValue; }
            lastRequestKey = requestKey;
            var cached = Current ?? await ReadCacheAsync();
            token.ThrowIfCancellationRequested();
            var hasLocation = location?.HasCoordinates == true;
            var cacheMatches = cached is not null && (hasLocation
                ? CoordinatesMatch(cached.Latitude, cached.Longitude, location!.Latitude, location.Longitude)
                : string.Equals(cached.City, wanted, StringComparison.OrdinalIgnoreCase));
            if (cacheMatches)
            {
                SetCurrent(cached!);
                if (!force && DateTime.UtcNow - cached!.FetchedAtUtc < maxAge)
                {
                    IsStale = false;
                    return false;
                }
            }
            if (!force && sameRequest && DateTime.UtcNow < NextRetryUtc) return false;
            var (resolvedLatitude, resolvedLongitude) = hasLocation
                ? ((double?)location!.Latitude, (double?)location.Longitude)
                : await ResolveCoordinateAsync(wanted, cached, token);
            var queryCity = hasLocation && !string.IsNullOrWhiteSpace(location!.Name) ? location.Name : wanted;
            var query = new WeatherQuery(queryCity, resolvedLatitude, resolvedLongitude);
            var sources = providers.Count > 0 ? providers : BuildProviders(provider, openWeatherMapKey);
            // 自动模式优先最近成功的源；手动指定源仍严格遵守用户选择。
            if (providers.Count == 0 && (provider is null or SettingAuto || !new[]
                { SettingUapis, SettingOpenWeatherMap, SettingOpenMeteo, SettingWttrIn }.Contains(provider)))
                sources = sources.OrderByDescending(x => cacheMatches && x.Name == cached!.Provider).ToList();
            foreach (var source in sources)
            {
                List<WeatherDay>? days;
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(10));
                    days = await source.GetDaysAsync(query, attempt.Token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    continue;
                }
                if (days is null || days.Count == 0) continue;

                var snapshot = new WeatherSnapshot
                {
                    City = hasLocation ? location!.DisplayName : wanted,
                    Latitude = resolvedLatitude ?? 0,
                    Longitude = resolvedLongitude ?? 0,
                    FetchedAtUtc = DateTime.UtcNow,
                    Provider = source.Name,
                    Days = days.Where(x => x is not null).ToList()
                };
                token.ThrowIfCancellationRequested();
                await WriteCacheAsync(snapshot);
                token.ThrowIfCancellationRequested();
                SetCurrent(snapshot);
                IsStale = false;
                consecutiveFailures = 0;
                NextRetryUtc = DateTime.MinValue;
                return true;
            }
            // 全都失败了：继续用旧快照，但标成过期数据，界面上要说明这不是当前城市的实时天气。
            IsStale = Current is not null && Current.Days.Count > 0;
            consecutiveFailures++;
            NextRetryUtc = DateTime.UtcNow + RetryDelay(consecutiveFailures);
            return false;
        }
        finally
        {
            IsLoading = false;
            refreshGate.Release();
        }
    }

    private static bool CoordinatesMatch(double leftLatitude, double leftLongitude, double rightLatitude, double rightLongitude) =>
        double.IsFinite(leftLatitude) && double.IsFinite(leftLongitude) &&
        Math.Abs(leftLatitude - rightLatitude) < 0.00001 && Math.Abs(leftLongitude - rightLongitude) < 0.00001;

    private async Task<(double? Latitude, double? Longitude)> ResolveCoordinateAsync(
        string city, WeatherSnapshot? cached, CancellationToken token)
    {
        if (cached is not null && string.Equals(cached.City, city, StringComparison.OrdinalIgnoreCase) &&
            (cached.Latitude != 0 || cached.Longitude != 0))
            return (cached.Latitude, cached.Longitude);
        try
        {
            return await GeocodeAsync(city, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>Open-Meteo 地理编码接口，纯函数解析部分见 <see cref="ParseGeocode"/>。</summary>
    public static string BuildGeocodeUrl(string city, int count = 10) =>
        $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city.Trim())}&count={Math.Clamp(count, 1, 100)}&language=zh&format=json";

    public static List<WeatherLocation> ParseGeocodeCandidates(string json, string query = "")
    {
        var locations = new List<WeatherLocation>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return locations;
            foreach (var item in results.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !TryString(item, "name", out var name) ||
                    !TryNumber(item, "latitude", out var latitude) ||
                    !TryNumber(item, "longitude", out var longitude)) continue;
                var location = new WeatherLocation
                {
                    Query = query.Trim(),
                    Name = name,
                    Admin1 = OptionalString(item, "admin1"),
                    Admin2 = OptionalString(item, "admin2"),
                    Admin3 = OptionalString(item, "admin3"),
                    Country = OptionalString(item, "country"),
                    Latitude = latitude,
                    Longitude = longitude
                };
                if (location.HasCoordinates) locations.Add(location);
            }
        }
        catch (JsonException)
        {
            return [];
        }
        catch (InvalidOperationException)
        {
            // root 不是 JSON 对象时 TryGetProperty 会抛这个，与 ParsePhotonCandidates/ParseGeocode 口径一致。
            return [];
        }
        return locations;
    }

    public static string BuildPhotonUrl(string query, int count = 10) =>
        $"https://photon.komoot.io/api/?q={Uri.EscapeDataString(query.Trim())}&limit={Math.Clamp(count, 1, 100)}";

    public static List<WeatherLocation> ParsePhotonCandidates(string json, string query = "")
    {
        var locations = new List<WeatherLocation>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
                return locations;
            foreach (var feature in features.EnumerateArray())
            {
                if (feature.ValueKind != JsonValueKind.Object ||
                    !feature.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
                    !IsPhotonAdministrativeType(OptionalString(properties, "type")) ||
                    !feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object ||
                    !geometry.TryGetProperty("coordinates", out var coordinates) || coordinates.ValueKind != JsonValueKind.Array ||
                    coordinates.GetArrayLength() < 2 ||
                    coordinates[0].ValueKind != JsonValueKind.Number || coordinates[1].ValueKind != JsonValueKind.Number ||
                    !coordinates[0].TryGetDouble(out var longitude) || !coordinates[1].TryGetDouble(out var latitude)) continue;

                var district = OptionalString(properties, "district");
                var locality = OptionalString(properties, "locality");
                var city = OptionalString(properties, "city") ?? OptionalString(properties, "county");
                var name = OptionalString(properties, "name") ?? district ?? locality ?? city;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var location = new WeatherLocation
                {
                    Query = query.Trim(),
                    Name = name,
                    Admin3 = SamePart(name, district) ? null : district,
                    Admin2 = city,
                    Admin1 = OptionalString(properties, "state"),
                    Country = OptionalString(properties, "country"),
                    Latitude = latitude,
                    Longitude = longitude
                };
                if (location.HasCoordinates && !locations.Any(existing =>
                    string.Equals(existing.DisplayName, location.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(existing.Latitude - location.Latitude) < 0.00001 &&
                    Math.Abs(existing.Longitude - location.Longitude) < 0.00001)) locations.Add(location);
            }
        }
        catch (JsonException)
        {
            return [];
        }
        catch (InvalidOperationException)
        {
            return [];
        }
        return locations;
    }

    private static bool IsPhotonAdministrativeType(string? type) => type is
        "city" or "district" or "county" or "state" or "locality" or "borough" or "municipality";

    private static bool SamePart(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);


    private static bool TryString(JsonElement item, string name, out string value)
    {
        value = "";
        if (!item.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString()?.Trim() ?? "";
        return value.Length > 0;
    }

    private static string? OptionalString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()?.Trim() is { Length: > 0 } value ? value : null
            : null;

    private static bool TryNumber(JsonElement item, string name, out double value)
    {
        value = 0;
        return item.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value);
    }

    private static IEnumerable<string> PhotonQueryVariants(string query)
    {
        var value = query.Trim();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string> { value };
        var simplified = value.Replace("区", "").Replace("县", "").Replace("市", "");
        if (simplified.Length > 0) candidates.Add(simplified);
        var citySeparator = value.LastIndexOf('市');
        if (citySeparator >= 0 && citySeparator + 1 < value.Length)
            candidates.Add(value[(citySeparator + 1)..]);
        foreach (var part in value.Split([' ', ',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            candidates.Add(part);
        foreach (var candidate in candidates)
            if (candidate.Length > 0 && seen.Add(candidate)) yield return candidate;
    }

    public static async Task<List<WeatherLocation>> SearchLocationsAsync(string query, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        try
        {
            var json = await WeatherHttp.GetStringAsync(BuildGeocodeUrl(query), token);
            var locations = ParseGeocodeCandidates(json, query);
            if (locations.Count > 0) return locations;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        foreach (var photonQuery in PhotonQueryVariants(query))
        {
            try
            {
                var json = await WeatherHttp.GetStringAsync(BuildPhotonUrl(photonQuery), token);
                var locations = ParsePhotonCandidates(json, query);
                if (locations.Count > 0) return locations;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
            }
        }
        return [];
    }

    public static (double Latitude, double Longitude)? ParseGeocode(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0) return null;
            var first = results[0];
            if (first.ValueKind != JsonValueKind.Object ||
                !first.TryGetProperty("latitude", out var lat) || lat.ValueKind != JsonValueKind.Number ||
                !first.TryGetProperty("longitude", out var lon) || lon.ValueKind != JsonValueKind.Number) return null;
            return (lat.GetDouble(), lon.GetDouble());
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

    private static async Task<(double? Latitude, double? Longitude)> GeocodeAsync(string city, CancellationToken token)
    {
        var json = await WeatherHttp.GetStringAsync(BuildGeocodeUrl(city), token);
        var result = ParseGeocode(json);
        return result is null ? (null, null) : (result.Value.Latitude, result.Value.Longitude);
    }

    private void SetCurrent(WeatherSnapshot snapshot)
    {
        if (ReferenceEquals(Current, snapshot)) return;
        Current = snapshot;
        Map = snapshot.ToMap();
    }

    private async Task<WeatherSnapshot?> ReadCacheAsync()
    {
        try
        {
            if (!File.Exists(cachePath)) return null;
            return ParseCache(await File.ReadAllTextAsync(cachePath));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static WeatherSnapshot? ParseCache(string text)
    {
        var snapshot = JsonSerializer.Deserialize<WeatherSnapshot>(text, JsonOptions);
        if (snapshot?.Days is null) return null;
        snapshot.Days = snapshot.Days.Where(x => x is not null).ToList();
        return snapshot;
    }

    private async Task WriteCacheAsync(WeatherSnapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

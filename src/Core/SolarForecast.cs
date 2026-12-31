using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Eine Modulfläche mit eigener Ausrichtung.</summary>
public sealed class SolarArea
{
    public int Count { get; set; } = 2;
    public double Wp { get; set; } = 445;
    /// <summary>0 = flach, 90 = senkrecht.</summary>
    public double Tilt { get; set; } = 25;
    /// <summary>Kompassrichtung: 0 = Nord, 90 = Ost, 180 = Süd, 270 = West.</summary>
    public double Azimuth { get; set; } = 180;
    [System.Text.Json.Serialization.JsonIgnore]
    public double Kwp => Count * Wp / 1000;
}

/// <summary>Standort und Module für die Solarprognose.</summary>
public sealed class SolarSetup
{
    public string Place { get; set; } = "";
    public double Lat { get; set; }
    public double Lon { get; set; }
    public double Loss { get; set; } = 14;
    /// <summary>Prognose an die gemessenen Erträge der CCU anpassen.</summary>
    public bool Learn { get; set; } = true;
    public List<SolarArea> Areas { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Ready => Place.Length > 0 && Areas.Any(a => a.Kwp > 0);
}

/// <summary>Erwartete Erzeugung einer Stunde. <paramref name="Hour"/> ist der Beginn.</summary>
public sealed record SolarHour(DateTime Hour, double Wh);

/// <summary>Wetter eines Tages, Wettercode nach WMO.</summary>
public sealed record SolarDay(DateTime Date, int Code, double Max, double Min, double SunHours, double Rain)
{
    public string Text => Code switch
    {
        0 => "klar", 1 => "sonnig", 2 => "heiter", 3 => "bedeckt", 45 or 48 => "Nebel",
        >= 51 and <= 57 => "Niesel", >= 61 and <= 67 => "Regen", >= 71 and <= 77 or 85 or 86 => "Schnee",
        >= 80 and <= 82 => "Schauer", >= 95 => "Gewitter", _ => "",
    };
}

/// <summary>
/// Solarprognose für 7 Tage. Rechnet wie prognose.ms-wiki.de: Einstrahlung auf die geneigte Fläche von
/// Open-Meteo, abzüglich Wärme- und Systemverlusten.
/// </summary>
public static class SolarForecast
{
    private static readonly HttpClient Http = Create();
    private const double TempCoefficient = -0.0035;   // je Grad, üblicher Wert

    private static List<SolarHour> _raw = new(), _hours = new();
    /// <summary>Gelernte Korrektur; null, solange es zu wenige Vergleichstage gibt.</summary>
    public static Learned? Correction { get; private set; }
    /// <summary>Berechnete Werte ohne Korrektur, einschließlich der letzten 30 Tage.</summary>
    public static IReadOnlyList<SolarHour> Raw => _raw;
    private static List<SolarDay> _days = new();
    public static IReadOnlyList<SolarDay> Days => _days;
    private static DateTime _loaded = DateTime.MinValue, _tried = DateTime.MinValue;
    private static string _loadedFor = "";
    private static bool _busy;

    public static string? Error { get; private set; }
    public static DateTime Loaded => _loaded;
    public static event Action? Changed;

    private static HttpClient Create()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("MaxxisunSmartControl/1 (+https://ms-wiki.de)");
        return h;
    }

    /// <summary>Stundenwerte; leer, wenn es keine höchstens 24 Stunden alte Prognose für die aktuelle Anlage gibt.</summary>
    public static IReadOnlyList<SolarHour> Hours =>
        _loadedFor == Key(AppSettings.Load().Solar) && DateTime.Now - _loaded < TimeSpan.FromHours(24) ? _hours : Array.Empty<SolarHour>();

    private static string Key(SolarSetup s) => FormattableString.Invariant($"{s.Lat:0.###},{s.Lon:0.###},{s.Loss}|") +
        string.Join("|", s.Areas.Select(a => FormattableString.Invariant($"{a.Count}x{a.Wp}/{a.Tilt}/{a.Azimuth}")));

    /// <summary>kWh zwischen zwei Zeitpunkten, angebrochene Stunden anteilig.</summary>
    public static double Kwh(IEnumerable<SolarHour> hours, DateTime from, DateTime to) => hours.Sum(h =>
    {
        var a = h.Hour > from ? h.Hour : from;
        var b = h.Hour.AddHours(1) < to ? h.Hour.AddHours(1) : to;
        return b > a ? h.Wh * (b - a).TotalHours : 0;
    }) / 1000;

    /// <summary>Lädt neu, wenn die Prognose älter als zwei Stunden ist oder sich die Anlage geändert hat.</summary>
    public static async Task RefreshAsync(bool force = false)
    {
        var s = AppSettings.Load().Solar;
        if (!s.Ready || _busy) return;
        var key = Key(s);
        if (!force && key == _loadedFor && DateTime.Now - _loaded < TimeSpan.FromHours(2)) return;
        if (!force && DateTime.Now - _tried < TimeSpan.FromMinutes(10)) return;
        _busy = true;
        _tried = DateTime.Now;
        try
        {
            var texts = await Task.WhenAll(s.Areas.Where(a => a.Kwp > 0).Select(async a => (Area: a, Json: await LoadAreaAsync(s, a))));
            var parts = texts.Select(t => Parse(t.Json, t.Area.Kwp, s.Loss)).ToList();
            _days = ParseDays(texts[0].Json);
            _raw = parts.SelectMany(p => p).GroupBy(h => h.Hour).OrderBy(g => g.Key).Select(g => new SolarHour(g.Key, g.Sum(h => h.Wh))).ToList();
            Relearn();
            _loaded = DateTime.Now;
            _loadedFor = key;
            Error = null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Error = ex is TaskCanceledException ? "Open-Meteo antwortet nicht" : ex.Message;
        }
        finally { _busy = false; }
        Changed?.Invoke();
        await UpdateLearningAsync();
    }

    /// <summary>Liest neue Messwerte der CCU und passt die Prognose an.</summary>
    public static async Task UpdateLearningAsync()
    {
        await HourLog.UpdateAsync(AppSettings.Load().Ccus);
        if (_raw.Count == 0) return;
        Relearn();
        Changed?.Invoke();
    }

    private static void Relearn()
    {
        var s = AppSettings.Load();
        Correction = s.Solar.Learn ? SolarLearning.Learn(_raw, HourLog.Sums(s.Ccus)) : null;
        _hours = SolarLearning.Apply(_raw, Correction);
    }

    private static async Task<string> LoadAreaAsync(SolarSetup s, SolarArea a)
    {
        // Open-Meteo zählt die Ausrichtung ab Süden: -90 = Ost, 90 = West
        double az = a.Azimuth - 180;
        var url = AppSettings.Load().SolarUrl + string.Create(CultureInfo.InvariantCulture,
            $"?latitude={s.Lat:0.####}&longitude={s.Lon:0.####}&hourly=global_tilted_irradiance,temperature_2m,wind_speed_10m&tilt={a.Tilt:0.#}&azimuth={az:0.#}&wind_speed_unit=ms&timeformat=unixtime&timezone=auto&forecast_days=7&past_days=30&daily=weather_code,temperature_2m_max,temperature_2m_min,sunshine_duration,precipitation_sum");
        using var resp = await Http.GetAsync(url);
        var text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Open-Meteo antwortet mit HTTP {(int)resp.StatusCode}");
        return text;
    }

    /// <summary>Liest Standort und Module aus einem Link von prognose.ms-wiki.de („Link kopieren“). null = kein solcher Link.</summary>
    public static SolarSetup? FromLink(string link)
    {
        int hash = link.IndexOf('#');
        if (hash < 0 || !link.Contains("prognose", StringComparison.OrdinalIgnoreCase)) return null;
        var q = link[(hash + 1)..].Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]));
        static bool Num(string? t, out double d) => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        if (!Num(q.GetValueOrDefault("lat"), out var lat) || !Num(q.GetValueOrDefault("lon"), out var lon) ||
            Math.Abs(lat) > 90 || Math.Abs(lon) > 180 || q.GetValueOrDefault("m") is not string m) return null;
        var s = new SolarSetup { Place = "Standort aus dem Link", Lat = Math.Round(lat, 2), Lon = Math.Round(lon, 2) };
        if (Num(q.GetValueOrDefault("v"), out var loss) && loss is >= 0 and <= 60) s.Loss = loss;
        foreach (var area in m.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            // Anzahl, Wp, Neigung, Ausrichtung ab Süden gezählt
            var v = area.Split(',');
            if (v.Length < 4 || !Num(v[0], out var n) || !Num(v[1], out var wp) || !Num(v[2], out var tilt) || !Num(v[3], out var az)) return null;
            if (n is < 1 or > 200 || wp is < 10 or > 1000 || tilt is < 0 or > 90) return null;
            s.Areas.Add(new SolarArea { Count = (int)n, Wp = wp, Tilt = tilt, Azimuth = ((az + 180) % 360 + 360) % 360 });
        }
        return s.Areas.Count > 0 ? s : null;
    }

    public static List<SolarDay> ParseDays(string json)
    {
        var d = JsonNode.Parse(json)?["daily"];
        var list = new List<SolarDay>();
        if (d?["time"] is not JsonArray t) return list;
        double At(string key, int i) => d[key] is JsonArray a && i < a.Count && a[i] is JsonValue v && v.TryGetValue<double>(out var x) ? x : 0;
        for (int i = 0; i < t.Count; i++)
            if (t[i] is JsonValue tv && tv.TryGetValue<long>(out var unix))
                list.Add(new SolarDay(DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime.Date, (int)At("weather_code", i),
                    At("temperature_2m_max", i), At("temperature_2m_min", i), At("sunshine_duration", i) / 3600, At("precipitation_sum", i)));
        return list;
    }

    public static List<SolarHour> Parse(string json, double kwp, double lossPercent)
    {
        var h = JsonNode.Parse(json)?["hourly"];
        if (h?["time"] is not JsonArray t || h["global_tilted_irradiance"] is not JsonArray g) throw new JsonException("Unerwartete Antwort von Open-Meteo.");
        var temp = h["temperature_2m"] as JsonArray;
        var wind = h["wind_speed_10m"] as JsonArray;
        static double At(JsonArray? a, int i, double other) => a is not null && i < a.Count && a[i] is JsonValue v && v.TryGetValue<double>(out var d) ? d : other;
        var list = new List<SolarHour>();
        for (int i = 0; i < Math.Min(t.Count, g.Count); i++)
        {
            if (t[i] is not JsonValue tv || !tv.TryGetValue<long>(out var unix)) continue;
            double sun = Math.Max(0, At(g, i, 0));
            // Modultemperatur nach Faiman, daraus der Leistungsverlust durch Wärme
            double cell = At(temp, i, 10) + sun / (25 + 6.84 * At(wind, i, 1));
            double watt = kwp * sun * Math.Max(0, 1 + TempCoefficient * (cell - 25)) * (1 - lossPercent / 100);
            // Der Wert gilt für die Stunde vor dem Zeitstempel
            list.Add(new SolarHour(DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime.AddHours(-1), watt));
        }
        return list;
    }

    /// <summary>Sucht Ort oder Postleitzahl bei OpenStreetMap. null = nichts gefunden.</summary>
    public static async Task<(string Name, double Lat, double Lon)?> FindPlaceAsync(string query)
    {
        var url = AppSettings.Load().PlaceUrl + "?format=jsonv2&limit=1&countrycodes=de,at,ch&accept-language=de&q=" + Uri.EscapeDataString(query);
        using var resp = await Http.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        if (JsonNode.Parse(await resp.Content.ReadAsStringAsync()) is not JsonArray { Count: > 0 } arr || arr[0] is not JsonObject o) return null;
        if (!double.TryParse(J.Str(o, "lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
            !double.TryParse(J.Str(o, "lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) return null;
        // Etwa ein Kilometer genau reicht fürs Wetter, so geht keine genaue Adresse an den Wetterdienst
        return (J.Str(o, "display_name") ?? query, Math.Round(lat, 2), Math.Round(lon, 2));
    }
}

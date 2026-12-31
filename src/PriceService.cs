using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Waagerechte Preisgrenze über die Viertelstunden From bis To (To ausgeschlossen).</summary>
public sealed record PriceLine(double Value, string Kind, int From, int To);
/// <param name="Kind">charge, hold, use oder leer (nichts geplant)</param>
public sealed record PricePoint(DateTime Time, double Cent, bool Guess, string Kind);
/// <summary>Alles, was der Reiter „Strompreise“ zeigt.</summary>
public sealed record PriceView(List<PricePoint> Points, List<PriceLine> Lines, string Head, string Note, string Source, string? Sun, bool Planned,
    List<string> Charge, List<string> Hold, double? Now, double? Min, double? Max, double? Average, List<PlanSlot> Slots, bool GuessInPlan, bool Full, bool Loading, string? Error);

/// <summary>Holt Börsenpreise, rechnet Endpreise und sucht Lade- und Haltezeiten.</summary>
public sealed class PriceService
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    private static readonly HttpClient Http = Create();
    private readonly AppSettings _settings = AppSettings.Load();
    private List<(DateTime Hour, double Cent)> _prices = new(), _forecast = new();
    private DateTime _loadedAt = DateTime.MinValue, _triedAt = DateTime.MinValue, _forecastAt = DateTime.MinValue, _forecastTried = DateTime.MinValue;
    private string? _error, _forecastError;
    private string _source = "";
    private bool _busy;
    private AutoPlanSettings A => _settings.AutoPlan;

    private static HttpClient Create()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("MaxxisunSmartControl/1 (+https://ms-wiki.de)");
        return h;
    }

    /// <summary>Bis wann veröffentlichte Preise vorliegen, bei Bedarf neu geladen.</summary>
    public async Task<DateTime> PricesUntilAsync()
    {
        if (Stale) await LoadAsync(false);
        return _prices.Count > 0 ? _prices[^1].Hour + Quarters.Length : DateTime.MinValue;
    }

    /// <summary>Regelmäßig aufrufen: lädt nur, wenn etwas fehlt oder veraltet ist.</summary>
    public async Task TickAsync() { await LoadAsync(false); await UpdateNeedAsync(); }

    /// <summary>Andere Preiszone: alte Werte passen nicht mehr.</summary>
    public Task ZoneChangedAsync()
    {
        (_prices, _forecast, _source) = (new(), new(), "");
        (_forecastAt, _forecastTried) = (DateTime.MinValue, DateTime.MinValue);
        return LoadAsync(true);
    }

    /// <summary>Nach geänderten Annahmen den Bedarf neu lesen.</summary>
    public Task RefreshNeedAsync() { _batteryAt = DateTime.MinValue; return UpdateNeedAsync(); }

    /// <summary>Preis der laufenden Viertelstunde in der angezeigten Einheit.</summary>
    public double? Current => Upcoming() is { Count: > 0 } d && d[0].Hour == From && !d[0].Guess ? d[0].Cent : null;

    /// <summary>Beginn der laufenden Viertelstunde.</summary>
    private static DateTime From => Quarters.Floor(DateTime.Now);
    /// <summary>Veröffentlichte Preise so, wie der Tarif sie abrechnet.</summary>
    private List<(DateTime Hour, double Cent)> Known => _settings.PriceHourly ? Quarters.Hourly(_prices) : _prices;
    private bool HasTomorrow => _prices.Any(p => p.Hour.Date > DateTime.Today);
    /// <summary>
    /// Neu laden: nach einem Tageswechsel, stündlich, und ab 13 Uhr alle zehn Minuten, bis die Preise für morgen da sind.
    /// Nach jedem Versuch mindestens zehn Minuten Pause, damit die Preisdienste nicht dauernd gefragt werden.
    /// </summary>
    private bool Stale => DateTime.Now - _triedAt >= TimeSpan.FromMinutes(10) &&
        (_error is not null || _loadedAt.Date != DateTime.Today || (!HasTomorrow && DateTime.Now.Hour >= 13) || DateTime.Now - _loadedAt >= TimeSpan.FromHours(1));
    /// <summary>Die Prognose wird nur geholt, solange veröffentlichte Preise fehlen: stündlich, nach einem Fehler alle zehn Minuten.</summary>
    private bool ForecastStale => _settings.PriceForecast && _prices.Count(p => p.Hour >= From) < Quarters.PerDay &&
        DateTime.Now - _forecastTried >= TimeSpan.FromMinutes(10) && DateTime.Now - _forecastAt >= TimeSpan.FromHours(1);
    private bool ExtraSet => _settings.PriceExtraSet ?? _settings.PriceExtra > 0;
    /// <summary>Endpreise zeigen, weil Zuschläge eingetragen sind.</summary>
    private bool Full => ExtraSet || _settings.PriceExtraLow is not null;
    private NeedCosts Costs => new(_settings.LossPercent, _settings.WearCent, _settings.PriceSpread);
    private double Vat => !_settings.PriceVat ? 0 : _settings.PriceZone == "AT" ? 0.20 : 0.19;

    /// <summary>Liegt die Stunde im Zeitraum mit eigenen Zuschlägen? Er darf über Mitternacht gehen.</summary>
    private bool IsLow(int hour)
    {
        int a = _settings.LowFrom, b = _settings.LowTo;
        return _settings.PriceExtraLow is not null && (a == b || (a < b ? hour >= a && hour < b : hour >= a || hour < b));
    }

    /// <summary>Endpreis einer Stunde. Fehlen Zuschläge, wird mit <see cref="AssumedExtra"/> gerechnet.</summary>
    private double Final(DateTime hour, double cent) =>
        cent * (1 + Vat) + (IsLow(hour.Hour) ? _settings.PriceExtraLow!.Value : ExtraSet ? _settings.PriceExtra : AssumedExtra);

    /// <summary>Preise der kommenden 24 Stunden, veröffentlichte zuerst, danach auf Wunsch die Prognose.
    /// Mit Zuschlägen: Börsenpreis plus Mehrwertsteuer plus Zuschläge.</summary>
    private List<(DateTime Hour, double Cent, bool Guess)> Upcoming()
    {
        var known = Known.Where(p => p.Hour >= From && p.Hour < From.AddDays(1)).Select(p => (p.Hour, p.Cent, Guess: false)).ToList();
        return Priced(WithForecast(known));
    }

    /// <summary>Alles, was über die Preise bekannt ist, auch über die angezeigten 24 Stunden hinaus: Sonst fehlt der Planung der nächste teure Abend.</summary>
    private List<(DateTime Hour, double Cent, bool Guess)> Horizon(bool forecast)
    {
        var known = Known.Where(p => p.Hour >= From).Select(p => (p.Hour, p.Cent, Guess: false)).ToList();
        return Priced(forecast ? WithForecast(known) : known);
    }

    private List<(DateTime Hour, double Cent, bool Guess)> Priced(List<(DateTime Hour, double Cent, bool Guess)> list) =>
        list.Select(p => (p.Hour, Full ? Final(p.Hour, p.Cent) : p.Cent, p.Guess)).ToList();

    private List<(DateTime Hour, double Cent, bool Guess)> WithForecast(List<(DateTime Hour, double Cent, bool Guess)> known)
    {
        if (_settings.PriceForecast && known.Count > 0)
            known.AddRange((_settings.PriceHourly ? Quarters.Hourly(_forecast) : _forecast).Where(p => p.Hour > known[^1].Hour && p.Hour < From.AddDays(1)).Select(p => (p.Hour, p.Cent, true)).ToList());
        return known;
    }

    public async Task LoadAsync(bool force)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (force || Stale) await LoadPricesAsync();
            if (ForecastStale || (force && _forecast.Count == 0 && _settings.PriceForecast)) await LoadForecastAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task LoadForecastAsync()
    {
        _forecastTried = DateTime.Now;
        _forecastError = null;
        try
        {
            using var resp = await Http.GetAsync(ForecastAddress(_settings.PriceZone));
            if (!resp.IsSuccessStatusCode) { _forecastError = $"HTTP {(int)resp.StatusCode}"; return; }
            _forecast = Quarters.Split(ParseForecast(await resp.Content.ReadAsStringAsync(), false));
            _forecastAt = DateTime.Now;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            _forecastError = ex is TaskCanceledException ? "keine Antwort" : ex.Message;
        }
    }

    private async Task LoadPricesAsync()
    {
        _error = null;
        _triedAt = DateTime.Now;
        var zone = _settings.PriceZone;
        var errors = new List<string>();
        List<(DateTime Hour, double Cent)>? best = null;
        foreach (var (name, get) in Sources(zone))
        {
            try
            {
                var list = Quarters.Split(await get()).Where(p => p.Hour >= DateTime.Today).ToList();
                if (!list.Any(p => p.Hour >= From)) { errors.Add($"{name}: keine aktuellen Preise"); continue; }
                if (zone != _settings.PriceZone) return;   // Preiszone inzwischen gewechselt
                if (best is null || list[^1].Hour > best[^1].Hour) (best, _source) = (list, name);
                // Ab 13 Uhr sollten die Preise für morgen da sein: Fehlen sie, weiß vielleicht die nächste Quelle mehr
                if (DateTime.Now.Hour < 13 || best[^1].Hour.Date > DateTime.Today) break;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException)
            {
                errors.Add($"{name}: {(ex is TaskCanceledException ? "keine Antwort" : ex.Message)}");
            }
        }
        if (best is null) { _error = string.Join(", ", errors); return; }
        // Manche Quellen liefern vergangene Stunden nicht mit: Was schon bekannt ist, bleibt
        _prices = _prices.Where(p => p.Hour >= DateTime.Today && p.Hour < best[0].Hour).Concat(best).ToList();
        _loadedAt = DateTime.Now;
    }

    private static async Task<string> GetAsync(string url)
    {
        using var resp = await Http.GetAsync(url);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
        return await resp.Content.ReadAsStringAsync();
    }

    /// <summary>Preisdienste in der Reihenfolge, in der sie versucht werden. Fällt einer aus, springt der nächste ein.</summary>
    private IEnumerable<(string Name, Func<Task<List<(DateTime Hour, double Cent)>>> Get)> Sources(string zone)
    {
        long from = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds(), to = new DateTimeOffset(DateTime.Today.AddDays(2)).ToUnixTimeMilliseconds();
        yield return ("SMARD", () => SmardAsync(zone));
        // Die Prognosequelle kennt auch die veröffentlichten Preise; hier werden nur diese übernommen
        yield return ("EPEX Predictor", async () => ParseForecast(await GetAsync(ForecastAddress(zone)), true));
        yield return ("Energy-Charts", async () => Parse(await GetAsync($"{_settings.PriceApiUrl}?bzn={zone}&start={DateTime.Today:yyyy-MM-dd}&end={DateTime.Today.AddDays(1):yyyy-MM-dd}")));
        // Nur Stundenwerte, deshalb zuletzt
        yield return ("aWATTar", async () => ParseAwattar(await GetAsync(string.Format(_settings.AwattarUrl, zone == "AT" ? "at" : "de") + $"?start={from}&end={to}")));
    }

    /// <summary>SMARD (Bundesnetzagentur): erst das Verzeichnis, dann die passenden Wochendateien. 4169 = Deutschland/Luxemburg, 4170 = Österreich.</summary>
    private async Task<List<(DateTime Hour, double Cent)>> SmardAsync(string zone)
    {
        var id = zone == "AT" ? "4170" : "4169";
        var files = Quarters.SmardFiles(await GetAsync($"{_settings.SmardUrl}/{id}/DE/index_quarterhour.json"), DateTime.Today, DateTime.Today.AddDays(2));
        var rows = new List<(DateTime Hour, double Cent)>();
        foreach (var f in files) rows.AddRange(Quarters.ParseSmard(await GetAsync($"{_settings.SmardUrl}/{id}/DE/{id}_DE_quarterhour_{f}.json")));
        return rows;
    }

    private string ForecastAddress(string zone) => $"{_settings.ForecastUrl}?region={(zone == "AT" ? "AT" : "DE")}&hours=48&unit=CT_PER_KWH&hourly=false&timezone=UTC";

    /// <summary>EPEX Predictor: Viertelstundenwerte in ct/kWh. Bis <c>knownUntil</c> veröffentlichte Preise, danach Prognose.</summary>
    public static List<(DateTime Hour, double Cent)> ParseForecast(string json, bool onlyKnown)
    {
        var n = JsonNode.Parse(json);
        if (n?["prices"] is not JsonArray prices || J.Str(n, "knownUntil") is not string until) throw new JsonException("Unerwartete Antwort des Prognosedienstes.");
        static DateTime Local(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).LocalDateTime;
        var known = Local(until);
        var rows = new List<(DateTime Hour, double Cent)>();
        foreach (var p in prices)
            if (J.Str(p, "startsAt") is string s && J.Num(p, "total") is double ct && (!onlyKnown || Local(s) <= known)) rows.Add((Local(s), ct));
        return rows.OrderBy(r => r.Hour).ToList();
    }

    /// <summary>aWATTar: Stundenwerte in EUR/MWh → ct/kWh.</summary>
    public static List<(DateTime Hour, double Cent)> ParseAwattar(string json)
    {
        if (JsonNode.Parse(json)?["data"] is not JsonArray data) throw new JsonException("Unerwartete Antwort des Preisdienstes.");
        var rows = new List<(DateTime Hour, double Cent)>();
        foreach (var d in data)
            if (J.Num(d, "start_timestamp") is double ms && J.Num(d, "marketprice") is double eur)
                rows.Add((DateTimeOffset.FromUnixTimeMilliseconds((long)ms).LocalDateTime, eur / 10));
        return rows.OrderBy(r => r.Hour).ToList();
    }

    /// <summary>Energy-Charts: Viertelstunden- oder Stundenwerte in EUR/MWh → ct/kWh.</summary>
    public static List<(DateTime Hour, double Cent)> Parse(string json)
    {
        var n = JsonNode.Parse(json);
        if (n?["unix_seconds"] is not JsonArray t || n["price"] is not JsonArray p) throw new JsonException("Unerwartete Antwort des Preisdienstes.");
        var rows = new List<(DateTime Hour, double Cent)>();
        for (int i = 0; i < Math.Min(t.Count, p.Count); i++)
            if (p[i] is JsonValue v && v.TryGetValue<double>(out var eur) && t[i] is JsonValue tv && tv.TryGetValue<long>(out var s))
                rows.Add((DateTimeOffset.FromUnixTimeSeconds(s).LocalDateTime, eur / 10));
        return rows;
    }

    // ---------------------------------------------------------------- Anzeige

    private static string Extra(double v) => v.ToString("0.##", De);

    public PriceView View()
    {
        string source = (Full ? $"Geschätzter Endpreis: Börsenpreis {(Vat > 0 ? $"plus {Vat * 100:0} % Mehrwertsteuer " : "")}plus {Extra(ExtraSet ? _settings.PriceExtra : AssumedExtra)} ct/kWh Zuschläge{(ExtraSet ? "" : " (angenommen)")}" +
                                (_settings.PriceExtraLow is double low ? $", von {_settings.LowFrom:00}:00 bis {_settings.LowTo:00}:00 Uhr {Extra(low)} ct/kWh. " : ". ")
                              : "Reine Börsenpreise ohne Netzentgelte, Steuern und Aufschläge. Für den Endpreis trage deine Zuschläge ein. ") +
                        (_source switch
                        {
                            "" => "",
                            "aWATTar" => "Quelle: aWATTar (nur Stundenwerte). ",
                            "SMARD" => "Quelle: Bundesnetzagentur | SMARD.de (CC BY 4.0). ",
                            "Energy-Charts" => "Quelle: Bundesnetzagentur | SMARD.de über Energy-Charts (CC BY 4.0). ",
                            _ => $"Quelle: {_source}. ",
                        }) + (Upcoming().Any(p => p.Guess) ? "Prognose: EPEX Predictor (Wetterdaten: Open-Meteo.com). " : "");

        var day = Upcoming();
        if (day.Count == 0)
            return new(new(), new(), _error is null ? "Lade Strompreise …" : "Die Preisdienste sind gerade nicht erreichbar", _error ?? "", source, null, false, new(), new(), null, null, null, null, new(), false, Full, _error is null, _error);

        int guessAt = day.FindIndex(p => p.Guess);
        var firstGuess = guessAt < 0 ? DateTime.MaxValue : day[guessAt].Hour;
        bool auto = A.Enabled && A.PlannedAt is not null;
        string head, note;
        HashSet<DateTime> best, hold;
        var lines = new List<PriceLine>();
        if (auto)
        {
            HashSet<DateTime> In(List<DateTime> all) => all.Where(h => h >= From && h < From.AddDays(1)).ToHashSet();
            (best, hold, head, note) = (In(A.Hours), In(A.Holds), A.Head, $"Geplant um {A.PlannedAt:HH:mm} Uhr. {A.Note}");
            if (!ByNeed && A.Override.Length == 0) lines = Limits(day);
        }
        else if (ByNeed)
        {
            var need = NeedHours(Horizon(true), out head, out note, out _);
            bool Shown24(DateTime h) => h < From.AddDays(1);
            (best, hold) = (need.Hours.Where(Shown24).ToHashSet(), need.Holds.Where(Shown24).ToHashSet());
            if (guessAt >= 0) note += $" Ab {When(firstGuess)} Uhr Prognosepreise.";
        }
        else
        {
            var pick = ChargeNeed.Pick(Calc(day), Count, Costs, _settings.PlanHolds);
            (best, hold) = (pick?.Hours ?? new(), pick?.Holds ?? new());
            lines = Limits(day);
            head = $"Günstigste {(_settings.PriceHours == 1 ? "Stunde" : _settings.PriceHours + " Stunden")}: {day.Where(p => best.Contains(p.Hour)).Select(p => p.Cent).DefaultIfEmpty(0).Average().ToString("N1", De)} ct/kWh";
            note = LimitText(day) + (guessAt >= 0 ? $" Ab {When(firstGuess)} Uhr Prognose. Die echten Preise für morgen erscheinen meist ab etwa 14 Uhr und ersetzen sie dann."
                : HasTomorrow ? "" : " Die Preise für morgen erscheinen meist ab etwa 14 Uhr und werden dann ergänzt." +
                  (_settings.PriceForecast && _forecastError is not null ? $" Die Prognose ist gerade nicht erreichbar ({_forecastError})." : ""));
        }
        bool any = best.Count + hold.Count > 0;
        var points = day.Select(p => new PricePoint(p.Hour, Math.Round(p.Cent, 3), p.Guess, best.Contains(p.Hour) ? "charge" : hold.Contains(p.Hour) ? "hold" : any ? "use" : "")).ToList();
        return new(points, lines, head, note, source, ByNeed ? null : SunText(), auto, Ranges(best, firstGuess).ToList(), Ranges(hold, firstGuess).ToList(),
            day[0].Cent, day.Min(p => p.Cent), day.Max(p => p.Cent), day.Average(p => p.Cent), ChargePlan.FromTimes(best, hold),
            day.Any(p => p.Guess && (best.Contains(p.Hour) || hold.Contains(p.Hour))), Full, false, null);
    }

    /// <summary>Ende des angezeigten Zeitraums, zugleich Enddatum eines übernommenen Vorschlags.</summary>
    public static DateTime ViewEnd => From.AddDays(1);
    /// <summary>Gewählte Ladedauer in Viertelstunden.</summary>
    private int Count => _settings.PriceHours * Quarters.PerHour;

    /// <summary>Preise, mit denen geplant wird. Für den Vergleich zählt der Endpreis, sonst würden die Ladeverluste zu billig gerechnet.</summary>
    private List<(DateTime Hour, double Price)> Calc(IEnumerable<(DateTime Hour, double Cent, bool Guess)> day) =>
        day.Select(p => (p.Hour, Full ? p.Cent : Final(p.Hour, p.Cent))).ToList();

    /// <summary>Rechnet einen Endpreis in die Einheit des Diagramms um.</summary>
    private double Shown(double final) => Full ? final : (final - AssumedExtra) / (1 + Vat);

    /// <summary>Preisgrenzen als Linien. Die Automatik plant gleitend mit allen bekannten Preisen, der Vorschlag mit den kommenden 24 Stunden.</summary>
    private List<PriceLine> Limits(List<(DateTime Hour, double Cent, bool Guess)> day)
    {
        var lines = new List<PriceLine>();
        void Add(PriceLines? p, int from, int to)
        {
            if (p is null || to <= from) return;
            lines.Add(new(Shown(p.Buy), "charge", from, to));
            lines.Add(new(Shown(p.Use), "use", from, to));
        }
        if (A.Enabled && A.PlannedAt is not null && A.Buy > 0) Add(new(new(), new(), A.Buy, A.Use), 0, day.FindLastIndex(x => !x.Guess) + 1);
        else Add(ChargeNeed.Pick(Calc(day), Count, Costs, true), 0, day.Count);
        return lines;
    }

    private string LimitText(List<(DateTime Hour, double Cent, bool Guess)> day)
    {
        if (ChargeNeed.Pick(Calc(day), Count, Costs, true) is not { } p) return "";
        string N(double v) => v.ToString("N1", De);
        var text = $"Laden bis {N(Shown(p.Buy))}, Speicher nutzen ab {N(Shown(p.Use))} ct/kWh.";
        double real = Costs.RealCost(p.Buy);
        if (Costs.Spread is not null && p.Use < real - 0.05) text += $" Hinweis: Mit Verlusten und Abnutzung rechnet es sich erst ab {N(Shown(real))} ct/kWh.";
        if (!day.Any(x => (Full ? x.Cent : Final(x.Hour, x.Cent)) >= p.Use)) text += " So teuer wird es in dieser Zeit nicht, der Speicher bliebe voll.";
        return text;
    }

    /// <summary>Stellt der Empfehlung den erwarteten Solarstrom gegenüber: Was die Sonne lädt, muss nicht aus dem Netz kommen.</summary>
    private string? SunText()
    {
        var hours = SolarForecast.Hours;
        if (hours.Count == 0) return null;
        double sun = SolarForecast.Kwh(hours, DateTime.Now, DateTime.Now.AddDays(1));
        var text = $"Solarprognose für die nächsten 24 Stunden: {sun.ToString("N1", De)} kWh.";
        if (Storage() is { } st)
        {
            double free = Math.Max(0, st.Capacity - st.Stored);
            text += sun >= free ? $" Im Speicher sind nur {free.ToString("N1", De)} kWh frei, Laden aus dem Netz lohnt sich kaum." : $" Im Speicher sind {free.ToString("N1", De)} kWh frei.";
        }
        return text;
    }

    // ---------------------------------------------------------------- Laden nach Bedarf

    /// <summary>Zuschläge, mit denen gerechnet wird, wenn keine eingetragen sind (ct/kWh).</summary>
    private const double AssumedExtra = 18;
    private NeedBattery? _battery;
    private string? _batteryError;
    private DateTime _batteryAt = DateTime.MinValue;
    private bool _batteryBusy;

    private bool ByNeed => _settings.PriceHours == 0;

    /// <summary>Kapazität und Inhalt aller Speicher in kWh; null, solange die Werte fehlen.</summary>
    public Func<(double Capacity, double Stored)?> Storage { get; set; } = () => null;

    /// <summary>Holt Grenzen und Leistungen aus den Einstellungen der CCUs, höchstens alle fünf Minuten.</summary>
    private async Task UpdateNeedAsync(bool force = false)
    {
        if (_batteryBusy || (!force && (!ByNeed || DateTime.Now - _batteryAt < TimeSpan.FromMinutes(5)))) return;
        _batteryBusy = true;
        try
        {
            _batteryAt = DateTime.Now;
            _ = SolarForecast.RefreshAsync();
            await HourLog.UpdateAsync(_settings.Ccus);
            var ccus = _settings.Ccus.Where(c => c.Host.Length > 0).ToList();
            var all = await Task.WhenAll(ccus.Select(c => CcuHttp.GetSettingsAsync(c.Host)));
            var sets = all.Select(r => r?["settings"]).OfType<JsonObject>().ToList();
            _battery = null;
            if (ccus.Count == 0 || sets.Count < ccus.Count) { _batteryError = "Die CCU ist gerade nicht erreichbar."; _batteryAt = DateTime.Now.AddMinutes(-4); }
            else if (Storage() is not { } st) { _batteryError = "Es fehlen noch die Werte der Speicher."; _batteryAt = DateTime.Now.AddMinutes(-4.5); }
            else if (sets.Any(s => s["ccuLimits"]?["gridChargingAllowed"] is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok)) _batteryError = "Diese CCU darf laut ihren eigenen Einstellungen nicht aus dem Netz laden.";
            else
            {
                _batteryError = null;
                // Steuert der Wintermodus, zählt sein unterer Wert und nicht das vorübergehend hohe Sammelziel
                var w = _settings.Winter;
                double min = sets.Average(s => J.Num(s, "limitBatteryDischarge") ?? 10);
                if (w.Enabled && w.States.Values.Any(s => s.Phase is WinterMode.Collect or WinterMode.Release)) min = w.Low;
                double max = sets.Average(s => J.Num(s, "limitBatteryCharge") ?? 100);
                _battery = new NeedBattery(st.Capacity, st.Stored, st.Capacity * min / 100, st.Capacity * max / 100,
                    sets.Sum(s => J.Num(s, "inverterInputMaxW") ?? 0) / 1000, sets.Sum(s => J.Num(s, "inverterOutputMaxW") ?? 0) / 1000);
            }
        }
        finally { _batteryBusy = false; }
    }

    private NeedPlan NeedHours(List<(DateTime Hour, double Cent, bool Guess)> day, out string head, out string note, out bool ok)
    {
        var none = new NeedPlan(new(), new(), 0, 0);
        note = "";
        ok = false;
        if (_battery is not { } b) { head = _batteryError is null ? "Berechne den Bedarf …" : "Der Bedarf lässt sich gerade nicht berechnen"; note = _batteryError ?? ""; return none; }
        var load = ChargeNeed.LoadProfile(HourLog.Sums(_settings.Ccus), DateTime.Today, b.Capacity);
        if (load is null) { head = "Es fehlen noch Verbrauchsdaten"; note = "Dafür braucht das Programm Stundenwerte von mindestens 3 Tagen aus dem Verlauf der CCU."; return none; }
        var sun = SolarForecast.Hours;
        double share = Math.Max(0.01, (From + Quarters.Length - DateTime.Now).TotalHours);
        var hours = day.Select((p, i) =>
        {
            double part = i == 0 ? share : Quarters.Length.TotalHours;
            var from = i == 0 ? DateTime.Now : p.Hour;
            return new NeedHour(p.Hour, Full ? p.Cent : Final(p.Hour, p.Cent), load[p.Hour.Hour] * part, SolarForecast.Kwh(sun, from, p.Hour + Quarters.Length), part);
        }).ToList();
        var plan = ChargeNeed.Plan(hours, b, Costs, _settings.PlanHolds);
        ok = true;
        string N(double v) => v.ToString("N1", De);
        string money = plan.SavedCent >= 0 ? $"spart rund {(plan.SavedCent / 100).ToString("N2", De)} €" : $"kostet rund {(-plan.SavedCent / 100).ToString("N2", De)} € mehr";
        if (plan.Hours.Count > 0) head = $"Netzladen: {Duration(plan.Hours.Count)}, etwa {N(plan.GridKwh)} kWh, {money}";
        else
        {
            head = "Kein Netzladen" + (plan.Holds.Count > 0 ? $", nur Halten: {money}" : "");
            if (ChargeNeed.BestPair(hours, Costs) is not { } best) note = "";
            else if (best.Peak.Price < best.Needed)
                note = $"Grund: Strom für {N(Shown(best.Buy.Price))} ct (um {best.Buy.Hour:HH:mm} Uhr) müsste {(Costs.Spread is null ? "wegen Verlusten und Abnutzung" : "mit deinem Preisabstand")} später mindestens {N(Shown(best.Needed))} ct ersetzen. Die teuerste Zeit danach kostet {N(Shown(best.Peak.Price))} ct. ";
            else if (b.Stored < b.Min - 0.02 * b.Capacity)
                note = $"Grund: Der Ladestand liegt unter dem Mindest-Ladestand von {b.Min / b.Capacity * 100:0} %. Netzstrom müsste erst diese Lücke füllen, die das Haus nicht nutzen kann. ";
            else if (b.Stored - b.Min < 0.05 * b.Capacity && hours.Sum(h => h.Sun) < 0.5)
                note = "Grund: Nach Abzug von Verlusten und Abnutzung bringt das Laden voraussichtlich keinen nennenswerten Vorteil. ";
            else note = b.Stored >= b.Max - 0.05 * b.Capacity ? "Grund: Der Speicher ist schon voll. " : "Grund: Für die teuersten Stunden reichen Speicher und Sonne voraussichtlich schon. ";
        }
        if (Costs.Spread is not null && plan.SavedCent < 0) note += "Mit deinem Preisabstand rechnet es sich nach den eingestellten Verlusten nicht, geplant wird trotzdem. ";
        note += $"Erwartet in {Duration(day.Count)}: Verbrauch {N(hours.Sum(h => h.Load))} kWh, Sonne {(sun.Count > 0 ? N(hours.Sum(h => h.Sun)) + " kWh" : "unbekannt (unter „Solar“ einrichten)")}. Nutzbar im Speicher: {N(Math.Max(0, b.Stored - b.Min))} kWh." +
               (b.Stored < b.Min && !note.Contains("unter dem Mindest-Ladestand") ? $" Der Ladestand liegt unter dem Mindest-Ladestand von {b.Min / b.Capacity * 100:0} %, das Laden müsste erst diese Lücke füllen." : "") +
               (Full ? "" : $" Gerechnet mit angenommenen {AssumedExtra:0} ct/kWh Zuschlägen und {Vat * 100:0} % MwSt.");
        return plan;
    }

    // ---------------------------------------------------------------- Automatik

    /// <summary>Rechnet für die Automatik, nur mit veröffentlichten Preisen.</summary>
    public async Task<AutoResult> ComputeAutoAsync()
    {
        static AutoResult Bad(string text) => new(new(), new(), DateTime.MinValue, "", "", text);
        for (int i = 0; i < 40 && (_busy || _batteryBusy); i++) await Task.Delay(500);
        if (_busy || _batteryBusy) return Bad("Es läuft noch eine andere Abfrage");
        if (Stale) await LoadAsync(false);
        if (!ByNeed)
        {
            if (ChargeNeed.PickRolling(Calc(Horizon(false)), Count, Costs, _settings.PlanHolds, A.Done, A.Paid) is not { } next) return Bad("Die Preisdienste sind gerade nicht erreichbar");
            int done = A.Done.Count(t => t < From && t > From.AddDays(-1));
            string N(double v) => Shown(v).ToString("N1", De);
            double real = Costs.RealCost(next.Buy);
            return new(next.Hours.OrderBy(h => h).ToList(), next.Holds.OrderBy(h => h).ToList(), _prices[^1].Hour + Quarters.Length,
                $"Laden bis {N(next.Buy)}, Speicher nutzen ab {N(next.Use)} ct/kWh",
                $"Die {(_settings.PriceHours == 1 ? "günstigste Stunde" : $"{_settings.PriceHours} günstigsten Stunden")} in jeweils 24 Stunden, ohne Rücksicht auf Sonne und Ladestand." +
                (done > 0 ? $" In den letzten 24 Stunden schon geladen: {Duration(done)}." : "") +
                (Costs.Spread is not null && next.Use < real - 0.05 ? $" Hinweis: Mit Verlusten und Abnutzung rechnet es sich erst ab {N(real)} ct/kWh." : ""), Buy: next.Buy, Use: next.Use);
        }
        await SolarForecast.RefreshAsync();
        await UpdateNeedAsync(true);
        var day = Horizon(false);
        if (day.Count == 0) return Bad("Die Preisdienste sind gerade nicht erreichbar");
        var plan = NeedHours(day, out var head, out var note, out var ok);
        return ok ? new(plan.Hours.OrderBy(h => h).ToList(), plan.Holds.OrderBy(h => h).ToList(), _prices[^1].Hour + Quarters.Length, head, note) : Bad(note.Length > 0 ? note : head);
    }

    /// <summary>Dauer aus der Zahl der Viertelstunden, z. B. „2,5 Stunden“.</summary>
    private static string Duration(int quarters) => quarters < 4 ? $"{quarters * 15} Minuten" : quarters == 4 ? "1 Stunde" : $"{(quarters / 4.0).ToString("0.##", De)} Stunden";

    private static string When(DateTime t) => $"{(t.Date > DateTime.Today ? "morgen" : "heute")} {t:HH:mm}";

    /// <summary>Stunden in zeitlicher Reihenfolge als Text, z. B. „heute 22:00 bis morgen 02:00“.</summary>
    private static IEnumerable<string> Ranges(IEnumerable<DateTime> hours, DateTime firstGuess)
    {
        var list = new List<(DateTime Start, DateTime End)>();
        foreach (var h in hours.OrderBy(x => x))
            if (list.Count > 0 && list[^1].End == h && h != firstGuess) list[^1] = (list[^1].Start, h + Quarters.Length);
            else list.Add((h, h + Quarters.Length));
        foreach (var (start, end) in list)
        {
            // Mitternacht als Ende gehört noch zum selben Tag
            var stop = end == start.Date.AddDays(1) ? "24:00" : end.Date == start.Date ? $"{end:HH:mm}" : When(end);
            yield return $"{When(start)} bis {stop}{(start >= firstGuess ? " (Prognose)" : "")}";
        }
    }
}

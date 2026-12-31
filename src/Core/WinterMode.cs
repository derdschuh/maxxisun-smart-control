using System.Globalization;
using System.Text.Json.Nodes;

namespace SmartControl;

public sealed class WinterSettings
{
    public bool Enabled { get; set; }
    /// <summary>Bei diesem Ladestand beginnt das Sammeln.</summary>
    public int Low { get; set; } = 20;
    /// <summary>Ab diesem Ladestand wird abgegeben (Höchstwert, wenn die Prognose mitredet).</summary>
    public int High { get; set; } = 60;
    /// <summary>Pausiert bei genug Sonne und passt das Sammelziel an.</summary>
    public bool UseForecast { get; set; } = true;
    /// <summary>Aktiv, solange im Schnitt weniger als so viele kWh am Tag erwartet werden. 0 = halbe Speicherkapazität.</summary>
    public double DayKwh { get; set; }
    /// <summary>Zeitraum im Jahr als „MM-dd“, darf über Silvester gehen. Beide leer = ohne Begrenzung. Der letzte Tag zählt mit.</summary>
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>Stand je CCU (Seriennummer), damit nach einem Neustart richtig weitergemacht wird.</summary>
    public Dictionary<string, WinterState> States { get; set; } = new();
}

public sealed class WinterState
{
    public string Phase { get; set; } = WinterMode.Off;
    /// <summary>Sammelziel, das beim Beginn des Sammelns festgelegt wurde.</summary>
    public int Target { get; set; }
    /// <summary>Mindest-Ladestand vor dem Einschalten, wird am Ende wiederhergestellt.</summary>
    public int? Before { get; set; }
    /// <summary>Zuletzt gesetzter Mindest-Ladestand. Steht in der CCU etwas anderes, hat ihn jemand anderes verstellt.</summary>
    public int? Set { get; set; }
}

/// <summary>
/// Wintermodus: erst Sonnenstrom sammeln, dann am Stück abgeben (wie die Home-Assistant-Anleitung im ms-wiki).
/// Verstellt wird nur der Mindest-Ladestand der CCU.
/// </summary>
public sealed class WinterMode
{
    public const string Off = "off", Collect = "collect", Release = "release", Pause = "pause", Rest = "rest";
    private const string Field = "limitBatteryDischarge";
    /// <summary>Kleinster Abstand zwischen Sammelziel und unterer Grenze.</summary>
    public const int MinGap = 20;

    public sealed record Sun(double AvgKwhPerDay, double Next48Kwh);
    public sealed record Decision(string Phase, int Target, int? Limit);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Func<IReadOnlyList<CcuData>> _data;
    private readonly Dictionary<string, DateTime> _checked = new(), _retry = new();
    private readonly Dictionary<string, string> _errors = new();
    private bool _busy;

    public event Action? Changed;
    public event Action<string>? Log;

    public WinterMode(Func<IReadOnlyList<CcuData>> data) => _data = data;

    private WinterSettings W => _settings.Winter;
    /// <summary>Grund, falls sich der Modus selbst ausgeschaltet hat.</summary>
    public string? Conflict { get; set; }
    public string? ErrorFor(string serial) => _errors.GetValueOrDefault(serial);

    /// <summary>Entscheidet Phase und Mindest-Ladestand. Ohne Nebenwirkungen.</summary>
    /// <param name="sun">null, wenn keine Prognose vorliegt oder sie nicht genutzt werden soll</param>
    /// <param name="capacity">Kapazität aller Speicher in kWh</param>
    /// <param name="inSeason">false außerhalb des eingestellten Zeitraums: Dann gilt wieder der alte Mindest-Ladestand</param>
    public static Decision Decide(WinterSettings w, WinterState s, double soc, double capacity, Sun? sun, bool inSeason = true)
    {
        if (!w.Enabled) return new(Off, 0, s.Before);
        if (!inSeason) return new(Rest, 0, s.Before);

        if (sun is not null)
        {
            double limit = DayLimit(w, capacity);
            if (limit <= 0) limit = double.MaxValue;   // Kapazität unbekannt: nicht pausieren
            // 25 % Abstand, damit der Modus an der Grenze nicht dauernd wechselt
            bool enough = sun.AvgKwhPerDay >= (s.Phase == Pause ? limit : limit * 1.25);
            if (enough) return new(Pause, 0, s.Before);
        }
        else if (s.Phase == Pause) return new(Pause, 0, s.Before);   // ohne neue Prognose nichts umwerfen

        int goal = w.High;
        if (sun is not null && capacity > 0)
        {
            // So weit kommt der Speicher mit der Sonne der nächsten zwei Tage (10 % Ladeverlust)
            double reach = soc + 100 * sun.Next48Kwh * 0.9 / capacity;
            goal = (int)Math.Clamp(Math.Round(reach / 5) * 5, Math.Min(w.Low + MinGap, w.High), w.High);
        }

        string phase;
        int target = s.Target;
        if (soc <= w.Low + 1) phase = Collect;
        else if (s.Phase == Collect && soc < target) phase = Collect;
        else phase = Release;

        if (phase == Release) return new(Release, 0, w.Low);
        // Beim Beginn festlegen, danach nur noch senken. Sonst läuft das Ziel dem Speicher davon.
        target = s.Phase == Collect ? Math.Min(target, goal) : goal;
        target = Math.Clamp(target, Math.Min(w.Low + MinGap, w.High), w.High);
        return soc >= target ? new(Release, 0, w.Low) : new(Collect, target, target);
    }

    /// <summary>„11-01“ → 1101; null, wenn es den Tag nicht gibt. Der 29. Februar ist erlaubt.</summary>
    public static int? DayOfYear(string? text) =>
        DateTime.TryParseExact("2024-" + text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.Month * 100 + d.Day : null;

    public static bool InSeason(WinterSettings w, DateTime day)
    {
        if (DayOfYear(w.From) is not int from || DayOfYear(w.To) is not int to) return true;
        int now = day.Month * 100 + day.Day;
        return from <= to ? now >= from && now <= to : now >= from || now <= to;
    }

    private static string RestText(WinterSettings w) =>
        DayOfYear(w.From) is int f ? "Pause bis " + new DateTime(2024, f / 100, f % 100).ToString("d. MMMM", CultureInfo.GetCultureInfo("de-DE")) : "Pause";

    /// <summary>Text zum Stand, für die Anzeige.</summary>
    public string Text()
    {
        if (!W.Enabled) return "Aus";
        if (!InSeason(W, DateTime.Now)) return RestText(W);
        var t = string.Join(", ", W.States.Where(s => s.Value.Phase != Rest).Select(s => PhaseText(s.Value.Phase, s.Value.Target)));
        return t.Length > 0 ? char.ToUpper(t[0]) + t[1..] : "Wird geprüft …";
    }

    public static double DayLimit(WinterSettings w, double capacity) => w.DayKwh > 0 ? w.DayKwh : capacity / 2;

    public static double Capacity(IEnumerable<CcuData> ccus) => ccus.SelectMany(c => c.Batteries).Sum(b => b.DesignWh) / 1000;

    public static Sun? SunFrom(IReadOnlyList<SolarHour> hours, DateTime now)
    {
        if (hours.Count == 0) return null;
        var start = now.Date.AddDays(1);
        return new(SolarForecast.Kwh(hours, start, start.AddDays(3)) / 3, SolarForecast.Kwh(hours, now, now.AddHours(48)));
    }

    private bool HasWork => W.Enabled || W.States.Values.Any(s => s.Phase != Off);

    /// <summary>In der Hauptschleife etwa jede Minute aufrufen.</summary>
    /// <param name="force">nach einer Bedienung sofort prüfen, ohne Wartezeiten</param>
    public async Task TickAsync(bool force = false)
    {
        if (_busy || !HasWork) return;
        _busy = true;
        try
        {
            bool season = InSeason(W, DateTime.Now);
            if (W.Enabled && W.UseForecast && season) await SolarForecast.RefreshAsync();
            var ccus = _data();
            var sun = W.UseForecast ? SunFrom(SolarForecast.Hours, DateTime.Now) : null;
            double capacity = Capacity(ccus);
            foreach (var c in _settings.Ccus.ToList())
            {
                if (c.Host.Length == 0) continue;
                var data = ccus.FirstOrDefault(x => x.Serial == c.Serial);
                if (data is null || data.Batteries.Count == 0 || DateTime.Now - data.Seen > CcuHub.Fresh) continue;
                if (!force && _retry.TryGetValue(c.Serial, out var next) && DateTime.Now < next) continue;
                double cap = data.Batteries.Sum(b => b.DesignWh);
                double soc = cap > 0 ? data.Batteries.Sum(b => b.Soc * b.DesignWh) / cap : data.Batteries.Average(b => b.Soc);
                await HandleAsync(c, soc, capacity, sun, force, season);
            }
        }
        finally { _busy = false; }
        Changed?.Invoke();
    }

    private async Task HandleAsync(CcuEntry c, double soc, double capacity, Sun? sun, bool force, bool season)
    {
        if (!W.States.TryGetValue(c.Serial, out var s))
        {
            if (!W.Enabled) return;
            W.States[c.Serial] = s = new WinterState();
        }
        var d = Decide(W, s, soc, capacity, sun, season);
        if (d.Phase == Off && s.Phase == Off) return;
        // Ohne Änderung nur alle zehn Minuten nachsehen, ob der Wert in der CCU noch stimmt
        bool same = d.Phase == s.Phase && d.Target == s.Target;
        if (same && !force && _checked.TryGetValue(c.Serial, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(10)) return;

        var root = await CcuHttp.GetSettingsAsync(c.Host);
        var set = root?["settings"] as JsonObject;
        // Die Seriennummer muss stimmen, falls die Adresse inzwischen einem anderen Gerät gehört
        if (set is null || J.Str(root, "serial") != c.Serial || J.Num(set, Field) is not double current) { Fail(c, "Einstellungen nicht lesbar"); return; }

        int now = (int)Math.Round(current);
        if (s.Set is int mine && now != mine)
        {
            // Von Hand, in der App oder von Home Assistant geändert: nicht dagegen arbeiten
            Conflict = $"Der Mindest-Ladestand wurde an anderer Stelle auf {now} % geändert. Der Wintermodus hat sich deshalb ausgeschaltet.";
            Log?.Invoke($"Wintermodus {c.Short}: {Conflict}");
            W.Enabled = false;
            W.States.Remove(c.Serial);
            _settings.Save();
            return;
        }

        if (d.Phase is Collect or Release && s.Before is null)
        {
            s.Before = now;
            _settings.Save();   // vor dem ersten Schreiben sichern
            d = Decide(W, s, soc, capacity, sun, season);
        }
        // Während der Pause gilt wieder die alte Einstellung, dort darf auch von Hand verstellt werden
        bool write = d.Limit is int want && want != now && !(d.Phase is Pause or Rest && s.Phase == d.Phase);
        if (write)
        {
            var changes = new JsonObject { [Field] = d.Limit!.Value };
            CcuHttp.AddEditTokens(changes, set);
            var (ok, msg) = await CcuHttp.PatchSettingsAsync(c.Host, c.Serial, changes);
            var after = ok ? (await CcuHttp.GetSettingsAsync(c.Host))?["settings"] : null;
            if (!ok || (after is not null && (int)Math.Round(J.Num(after, Field) ?? -1) != d.Limit)) { Fail(c, ok ? "Wert nicht übernommen" : msg); return; }
        }
        if (!same || write)
            Log?.Invoke($"Wintermodus {c.Short}: {PhaseText(d.Phase, d.Target)}" + (write ? $", Mindest-Ladestand {now} → {d.Limit} %" : ""));
        s.Phase = d.Phase;
        s.Target = d.Target;
        s.Set = d.Phase is Collect or Release ? d.Limit : null;
        if (d.Phase is Off or Pause or Rest) s.Before = null;   // beim nächsten Aktivwerden neu merken
        if (d.Phase == Off) W.States.Remove(c.Serial);
        _settings.Save();
        _checked[c.Serial] = DateTime.Now;
        _errors.Remove(c.Serial);
        _retry.Remove(c.Serial);
    }

    private void Fail(CcuEntry c, string text)
    {
        if (_errors.GetValueOrDefault(c.Serial) != text) Log?.Invoke($"Wintermodus {c.Short}: {text.TrimEnd('.')}. Neuer Versuch in 5 Minuten.");
        _errors[c.Serial] = text;
        _retry[c.Serial] = DateTime.Now.AddMinutes(5);
    }

    public static string PhaseText(string phase, int target) => phase switch
    {
        Collect => $"sammelt bis {target} %",
        Release => "gibt ab",
        Pause => "pausiert, genug Sonne erwartet",
        Rest => "außerhalb des Zeitraums",
        _ => "aus",
    };
}

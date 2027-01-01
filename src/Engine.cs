using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Fehler, dessen Text der Nutzer sehen soll.</summary>
public sealed class UserError(string message) : Exception(message);

/// <summary>Hält alles zusammen: Live-Werte, Preise, Automatik, Wintermodus. Läuft vollständig auf der Hauptschleife.</summary>
public sealed class Engine
{
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de-DE");
    public static readonly string Version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1";

    /// <summary>Es steuert immer genau einer: die CCU selbst, unsere Automatik oder eine feste Vorgabe.</summary>
    public static readonly IReadOnlyDictionary<string, string> Modes = new Dictionary<string, string>
    {
        ["ccu"] = "Automatisch", ["plan"] = "Ladeautomatik", ["charge"] = "Laden", ["hold"] = "Halten",
    };

    public AppSettings Settings { get; } = AppSettings.Load();
    public PriceService Prices { get; } = new();
    public AutoPlan Auto { get; }
    public WinterMode Winter { get; }
    private readonly CcuHub _hub = new();
    private readonly LiveReader _live = new();
    private readonly LinkedList<string> _log = new();
    private readonly Dictionary<string, JsonObject> _ccuSettings = new();
    private readonly Dictionary<string, DateTime> _lostSearch = new();
    private (double Watt, DateTime At)? _drain;
    private Task<List<CcuHttp.CcuInfo>>? _scan;
    private DateTime _limitsAt = DateTime.MinValue;
    private bool _stopping;

    public string? TestText { get; private set; }
    public bool Searching => _scan is { IsCompleted: false };

    public Engine()
    {
        Prices.Storage = Storage;
        // Gelernte Grenze eine Woche lang behalten, danach wieder mit der üblichen versuchen (vielleicht kam ein Firmware-Update)
        if (Settings.WindowsAt > DateTime.Now.AddDays(-7)) Quarters.MaxWindows = Math.Clamp(Settings.Windows, Quarters.FewestWindows, Quarters.DefaultWindows);
        Auto = new AutoPlan(Prices.ComputeAutoAsync, Prices.PricesUntilAsync);
        Winter = new WinterMode(() => Totals().Ccus);
        Auto.Log += Log;
        Winter.Log += Log;
        _live.Data += (serial, n) => _hub.TakeLive(serial, n);
        _live.Lost += async c => await FindLostAsync(c);
    }

    public void Log(string text)
    {
        var line = $"{DateTime.Now:dd.MM. HH:mm:ss} {text}";
        _log.AddLast(line);
        while (_log.Count > 300) _log.RemoveFirst();
        Console.WriteLine(line);
    }

    public IEnumerable<string> LogLines => _log.Reverse();

    public void Start(MainLoop loop)
    {
        loop.Every(TimeSpan.FromSeconds(2), () => { _live.Tick(Settings.Ccus); return Task.CompletedTask; });
        loop.Every(TimeSpan.FromSeconds(30), async () => { if (!_stopping) { await Prices.TickAsync(); await Auto.TickAsync(); } });
        loop.Every(TimeSpan.FromMinutes(1), async () =>
        {
            if (_stopping) return;
            if (Settings.PlanBackup is not null && !PlanDateTest.Running && await PlanDateTest.RestoreAsync()) Log("Der Zeitplan von vor der Datumsprüfung ist wieder in der CCU.");
            await Winter.TickAsync();
            await SolarForecast.RefreshAsync();
            await ReadCcusAsync();
        });
        loop.Every(TimeSpan.FromHours(24), async () => { if (Settings.Ccus.Count == 0 && !Searching) await ScanAsync(); });
    }

    // ---------------------------------------------------------------- Beenden

    /// <summary>
    /// Vor dem Ende den eigenen Zeitplan aus der CCU nehmen, sonst könnte er sich täglich wiederholen.
    /// Er bleibt nur, wenn die Prüfung ergeben hat, dass die CCU das Enddatum beachtet, oder der Nutzer es so will.
    /// </summary>
    public async Task<bool> StopAsync(bool? keep = null)
    {
        _stopping = true;
        if (PlanDateTest.Running) await PlanDateTest.AbortAsync();
        await Auto.PauseAsync();
        if (Auto.InCcu is null) return true;
        bool safe = keep ?? (Settings.AutoPlan.Override.Length == 0 && Settings.Ccus.All(c => Settings.EndDateWorks.GetValueOrDefault(c.Serial)));
        if (safe) { Log("Der Zeitplan bleibt in der CCU."); return true; }
        bool ok = await Auto.EndPlanAsync();
        Log(ok ? "Der Zeitplan in der CCU ist beendet. Beim nächsten Start wird neu geplant." : $"Der Zeitplan ließ sich nicht beenden: {Auto.Error}");
        return ok;
    }

    public void Resume() { _stopping = false; Auto.Resume(); }

    // ---------------------------------------------------------------- Betriebsart

    private AutoPlanSettings A => Settings.AutoPlan;
    public string Mode => !A.Enabled ? "ccu" : A.Override.Length > 0 ? A.Override : "plan";

    public async Task SetModeAsync(string mode)
    {
        if (!Modes.ContainsKey(mode)) throw new UserError("Diese Betriebsart gibt es nicht.");
        if (mode != "ccu" && PlanDateTest.Running) throw new UserError("Gerade läuft die Prüfung des Enddatums. Versuch es danach noch einmal.");
        if (mode == Mode && Auto.Conflict is null) return;
        Auto.Conflict = null;
        A.Override = mode is "charge" or "hold" ? mode : "";
        A.Enabled = mode != "ccu";
        Settings.Save();
        Log($"Betriebsart: {Modes[mode]}");
        if (A.Enabled) await Auto.ReplanAsync();
        else await Auto.TickAsync(true);
        _limitsAt = DateTime.MinValue;
    }

    // ---------------------------------------------------------------- Werte

    public Totals Totals() => _hub.Sum(Settings.Ccus.Select(c => c.Serial).ToList());

    private (double Capacity, double Stored)? Storage()
    {
        var b = Totals().Batteries;
        return b.Count == 0 || b.Any(x => x.DesignWh <= 0) ? null : (b.Sum(x => x.DesignWh) / 1000, b.Sum(x => x.RemainWh) / 1000);
    }

    /// <summary>Einstellungen aller CCUs alle zwei Minuten lesen: für Mindest-Ladestand und aktive Ladestrategie.</summary>
    private async Task ReadCcusAsync()
    {
        if (DateTime.Now - _limitsAt < TimeSpan.FromMinutes(2)) return;
        _limitsAt = DateTime.Now;
        foreach (var c in Settings.Ccus.Where(c => c.Host.Length > 0).ToList())
            if ((await CcuHttp.GetSettingsAsync(c.Host)) is { } root && J.Str(root, "serial") == c.Serial && root["settings"] is JsonObject s) _ccuSettings[c.Serial] = s;
    }

    /// <summary>Bis wann der Speicher bei der mittleren Entladung der letzten Minuten reicht, gerechnet bis zum Mindest-Ladestand.</summary>
    private DateTime? LastsUntil(IReadOnlyList<BatteryState> bats)
    {
        double now = bats.Sum(b => b.Dc);
        if (now <= 20) { _drain = null; return null; }
        var (avg, at) = _drain ?? (now, DateTime.Now);
        avg += (now - avg) * (1 - Math.Exp(-(DateTime.Now - at).TotalSeconds / 180));
        _drain = (avg, DateTime.Now);
        if (avg <= 20 || bats.Any(b => b.DesignWh <= 0 || !_ccuSettings.ContainsKey(b.Serial))) return null;
        double wh = bats.Sum(b => Math.Max(0, b.RemainWh - b.DesignWh * (J.Num(_ccuSettings[b.Serial], "limitBatteryDischarge") ?? 0) / 100));
        if (wh <= 0 || wh / avg > 24) return null;
        var end = DateTime.Now.AddHours(wh / avg);
        return end.Date.AddMinutes(Math.Ceiling(end.TimeOfDay.TotalMinutes / 5) * 5);
    }

    private string PvName(BatteryState b, int ccus) => Settings.PvNames.TryGetValue(b.Key, out var n) && n.Length > 0 ? n
        : ccus > 1 ? $"CCU {Settings.Ccus.FindIndex(c => c.Serial == b.Serial) + 1}, Speicher {b.Number}" : $"Speicher {b.Number}";

    public object State(string? mqtt)
    {
        var t = Totals();
        var bats = t.Batteries;
        bool sized = bats.Count > 0 && bats.All(b => b.DesignWh > 0);
        double design = bats.Sum(b => b.DesignWh), dc = bats.Sum(b => b.Dc);
        var until = LastsUntil(bats);
        var foreign = !A.Enabled && A.States.Count == 0 && _ccuSettings.Values.Any(s => J.Str(s, "chargePlan") is "time" or "price");
        bool warn = Auto.Conflict is not null || Auto.Error is not null && (A.Enabled || A.States.Count > 0);
        return new
        {
            version = Version,
            time = DateTime.Now.ToString("HH:mm:ss"),
            known = Settings.Ccus.Any(c => c.Host.Length > 0),
            searching = Searching,
            fresh = _hub.FreshCount > 0,
            pv = t.Pv, output = t.Output, grid = t.Grid, house = t.House,
            temp = t.Ccus.Select(c => c.Temp).Where(x => x.HasValue).DefaultIfEmpty(null).Max(),
            soc = bats.Count == 0 ? (double?)null : sized ? bats.Sum(b => b.RemainWh) / design * 100 : bats.Average(b => b.Soc),
            storedKwh = sized ? bats.Sum(b => b.RemainWh) / 1000 : (double?)null,
            capacityKwh = sized ? design / 1000 : (double?)null,
            batteryW = bats.Count == 0 ? (double?)null : dc,
            until = until is DateTime u ? (u.Date > DateTime.Today ? "morgen " : "") + u.ToString("HH:mm") : null,
            batteries = bats.Select(b => new { key = b.Key, name = PvName(b, t.Ccus.Count), soc = b.Soc, pv = b.Pv, dc = b.Dc, kwh = b.RemainWh / 1000, size = b.DesignWh / 1000, volt = b.Voltage, serial = b.Serial, number = b.Number }),
            ccus = Settings.Ccus.Select((c, i) => new { serial = c.Serial, name = $"CCU {i + 1}", host = c.Host, online = t.Ccus.Any(x => x.Serial == c.Serial && DateTime.Now - x.Seen < CcuHub.Fresh) }),
            mode = Mode,
            modeText = Auto.Conflict ?? (warn ? $"{Auto.Error}. Neuer Versuch folgt." : A.Enabled ? A.PlannedAt is null ? "Plane …" : Mode == "plan" ? A.Head : A.Head + "."
                : A.States.Count > 0 ? "Beende den Zeitplan …" : foreign ? "In der CCU ist ein eigener Zeitplan aktiv." : "Die CCU regelt selbst, ohne festen Zeitplan."),
            modeWarn = warn,
            test = TestText, testing = PlanDateTest.Running,
            winter = WinterView(),
            mqtt,
            saveError = Settings.SaveError,
            planInCcu = Auto.InCcu is not null,
        };
    }

    /// <summary>Messwerte für Home Assistant. Ohne aktuelle Daten der CCU bleiben sie leer, statt stehenzubleiben.</summary>
    public (bool Online, double? Pv, double? House, double? Grid, double? Output, double? Soc, double? Charge, double? Discharge, double? Temp, double? CapacityKwh, double? MinSoc, double? MaxSoc) LiveForHomeAssistant()
    {
        if (_hub.FreshCount == 0) return default;
        var t = Totals();
        var bats = t.Batteries;
        bool any = bats.Count > 0, sized = any && bats.All(b => b.DesignWh > 0);
        double design = bats.Sum(b => b.DesignWh), dc = bats.Sum(b => b.Dc);
        double? Limit(string key) => _ccuSettings.Values.Select(s => J.Num(s, key)).Where(v => v.HasValue).DefaultIfEmpty(null).Min();
        return (true, any ? t.Pv : null, t.House, t.Grid, t.Output, sized ? bats.Sum(b => b.RemainWh) / design * 100 : any ? bats.Average(b => b.Soc) : null,
            any ? Math.Max(0, -dc) : null, any ? Math.Max(0, dc) : null, t.Ccus.Select(c => c.Temp).Where(x => x.HasValue).DefaultIfEmpty(null).Max(),
            sized ? design / 1000 : null, Limit("limitBatteryDischarge"), Limit("limitBatteryCharge"));
    }

    public (string Mode, double? Price, string Plan, DateTime? NextCharge, double? StoredKwh, DateTime? LastsUntil) ForHomeAssistant()
    {
        var t = Totals();
        // Beginn der nächsten Ladezeit: läuft schon eine, deren Anfang
        var hours = A.Hours.OrderBy(h => h).ToList();
        var next = hours.Where((h, i) => (i == 0 || h - hours[i - 1] > Quarters.Length) && End(hours, h) > DateTime.Now).Select(h => (DateTime?)h).FirstOrDefault();
        return (Mode, Prices.Current, Auto.Conflict ?? (A.Enabled ? A.Head.Length > 0 ? A.Head : "Plane …" : "aus"), A.Enabled ? next : null, Storage()?.Stored, LastsUntil(t.Batteries));

        static DateTime End(List<DateTime> all, DateTime start)
        {
            var e = start + Quarters.Length;
            while (all.Contains(e)) e += Quarters.Length;
            return e;
        }
    }

    // ---------------------------------------------------------------- CCUs

    public async Task<int> ScanAsync()
    {
        CcuHttp.ExtraNets.Clear();
        CcuHttp.ExtraNets.AddRange(await HomeAssistant.NetsAsync());
        _scan ??= CcuHttp.ScanAllAsync(Log);
        try
        {
            var found = await _scan;
            foreach (var f in found)
                if (Settings.Remember(f.Serial, f.Ip)) Log($"CCU gefunden: {f.Serial} ({f.Ip}, Firmware {f.Version})");
            if (found.Count == 0) Log("Keine CCU gefunden.");
            _limitsAt = DateTime.MinValue;
            return found.Count;
        }
        finally { _scan = null; }
    }

    private async Task FindLostAsync(CcuEntry c)
    {
        if (Searching || _lostSearch.TryGetValue(c.Serial, out var last) && DateTime.Now - last < TimeSpan.FromMinutes(10)) return;
        _lostSearch[c.Serial] = DateTime.Now;
        Log($"CCU {c.Short} antwortet nicht mehr. Suche nach einer neuen Adresse.");
        await ScanAsync();
    }

    public async Task AddAsync(string host)
    {
        host = host.Trim();
        if (host.Length is 0 or > 100 || Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new UserError("Bitte die IP-Adresse der CCU eintragen, z. B. 192.168.178.50.");
        var info = await CcuHttp.GetInfoAsync(host) ?? throw new UserError($"Unter {host} antwortet keine CCU. Stimmt die Adresse, und ist die CCU im selben Netz?");
        Settings.Remember(info.Serial, host);
        _limitsAt = DateTime.MinValue;
        Log($"CCU hinzugefügt: {info.Serial} ({host})");
    }

    public void Remove(string serial)
    {
        if (A.States.TryGetValue(serial, out var s) && s.Active) throw new UserError("Stelle zuerst die Betriebsart auf „Automatisch“, damit der Zeitplan in dieser CCU endet.");
        if (Settings.Winter.States.TryGetValue(serial, out var w) && w.Phase != WinterMode.Off) throw new UserError("Schalte zuerst den Wintermodus aus.");
        Settings.Ccus.RemoveAll(c => c.Serial == serial);
        _ccuSettings.Remove(serial);
        A.States.Remove(serial);
        _hub.Forget(serial);
        Settings.Save();
    }

    public CcuEntry Ccu(string serial) => Settings.Ccus.FirstOrDefault(c => c.Serial == serial && c.Host.Length > 0) ?? throw new UserError("Diese CCU ist nicht bekannt.");

    private static async Task<JsonObject> ReadAsync(CcuEntry c)
    {
        var root = await CcuHttp.GetSettingsAsync(c.Host) ?? throw new UserError($"CCU {c.Short} ist gerade nicht erreichbar.");
        if (J.Str(root, "serial") != c.Serial || root["settings"] is not JsonObject s) throw new UserError($"Unter {c.Host} antwortet ein anderes Gerät.");
        return s;
    }

    private sealed record Field(string Key, string Label, string Unit, int Min, Func<JsonObject, int> Max, string Hint);
    private static readonly Field[] Fields =
    {
        new("inverterOutputMaxW", "Maximale Ausgangsleistung", "W", 50, s => (int)(J.Num(s, "inverterOutputAllowedW") ?? J.Num(s, "inverterOutputRatedW") ?? 1800), "So viel gibt die CCU höchstens ans Haus ab."),
        new("inverterInputMaxW", "Maximale Ladeleistung", "W", 0, s => (int)(J.Num(s, "inverterInputAllowedW") ?? J.Num(s, "inverterInputRatedW") ?? 2300), "Gilt beim Laden aus dem Netz."),
        new("offlinePowerOutput", "Leistung bei Zählerausfall", "W", 0, _ => 800, "Feste Abgabe, wenn der Smartmeter nicht antwortet."),
        new("limitBatteryDischarge", "Mindest-Ladestand", "%", 0, _ => 100, "Darunter wird nicht entladen."),
        new("limitBatteryCharge", "Maximaler Ladestand", "%", 0, _ => 100, "Darüber wird Überschuss abgegeben."),
    };

    public async Task<object> CcuViewAsync(string serial)
    {
        var c = Ccu(serial);
        var s = await ReadAsync(c);
        _ccuSettings[serial] = s;
        bool winter = Settings.Winter.States.TryGetValue(serial, out var w) && w.Phase is WinterMode.Collect or WinterMode.Release;
        return new
        {
            serial, host = c.Host,
            fields = Fields.Select(f => new { key = f.Key, label = f.Label, unit = f.Unit, min = f.Min, max = f.Max(s), hint = winter && f.Key == "limitBatteryDischarge" ? "Wird gerade vom Wintermodus gesteuert." : f.Hint,
                value = J.Num(s, f.Key) is double v ? (int?)Math.Round(v) : null, locked = winter && f.Key == "limitBatteryDischarge" }),
            ups = s["upsMode"] is JsonValue ? (bool?)((J.Num(s, "upsMode") ?? 0) != 0) : null,
            chargePlan = J.Str(s, "chargePlan") ?? "none",
            slots = ChargePlan.Read(s).Select(x => new { start = PlanSlot.Clock(x.Start), end = PlanSlot.Clock(x.End), mode = x.Mode }),
            gridCharging = s["ccuLimits"]?["gridChargingAllowed"] is not JsonValue g || !g.TryGetValue<bool>(out var ok) || ok,
            endDate = Settings.EndDateWorks.TryGetValue(serial, out var works) ? (bool?)works : null,
        };
    }

    public async Task<string> SaveCcuAsync(string serial, JsonObject wanted)
    {
        var c = Ccu(serial);
        var s = await ReadAsync(c);
        var changes = new JsonObject();
        var text = new List<string>();
        foreach (var f in Fields)
        {
            if (J.Num(wanted, f.Key) is not double v || J.Num(s, f.Key) is not double was || (int)Math.Round(was) == (int)v) continue;
            if (v != Math.Floor(v) || v < f.Min || v > f.Max(s)) throw new UserError($"{f.Label}: Erlaubt sind ganze Zahlen von {f.Min} bis {f.Max(s)} {f.Unit}.");
            changes[f.Key] = (int)v;
            text.Add($"{f.Label} {(int)v} {f.Unit}");
        }
        if (wanted["upsMode"] is JsonValue u && u.TryGetValue<bool>(out var ups) && s["upsMode"] is JsonValue old && (J.Num(s, "upsMode") ?? 0) != 0 != ups)
        {
            changes["upsMode"] = old.TryGetValue<bool>(out _) ? ups : ups ? 1 : 0;
            text.Add($"USV-Modus {(ups ? "an" : "aus")}");
        }
        if (changes.Count == 0) return "Es gibt keine Änderungen zu speichern.";
        await WriteAsync(c, s, changes);
        Log($"CCU {c.Short}: {string.Join(", ", text)}");
        _limitsAt = DateTime.MinValue;
        await Prices.RefreshNeedAsync();
        return "Gespeichert: " + string.Join(", ", text);
    }

    private static async Task<JsonObject> WriteAsync(CcuEntry c, JsonObject current, JsonObject changes)
    {
        CcuHttp.AddEditTokens(changes, current);
        var (ok, msg) = await CcuHttp.PatchSettingsAsync(c.Host, c.Serial, changes);
        if (!ok) throw new UserError(msg);
        return await ReadAsync(c);
    }

    /// <summary>Eigenen Zeitplan schreiben. <paramref name="serial"/> leer = in alle CCUs, z. B. beim Übernehmen eines Vorschlags.</summary>
    public async Task<string> SavePlanAsync(string? serial, List<PlanSlot> slots, DateTime? until)
    {
        if (A.Enabled || A.States.Count > 0) throw new UserError("Stelle zuerst die Betriebsart auf „Automatisch“. Sonst arbeiten zwei Pläne gegeneinander.");
        if (PlanDateTest.Running) throw new UserError("Gerade läuft die Prüfung des Enddatums.");
        if (slots.Count > 0 && ChargePlan.Check(slots) is string error) throw new UserError(error);
        slots = slots.OrderBy(s => s.Start).ToList();
        var ccus = string.IsNullOrEmpty(serial) ? Settings.Ccus.Where(c => c.Host.Length > 0).ToList() : new() { Ccu(serial) };
        if (ccus.Count == 0) throw new UserError("Es ist noch keine CCU bekannt.");
        foreach (var c in ccus)
        {
            var s = await ReadAsync(c);
            if (slots.Any(x => x.Mode == "charge") && s["ccuLimits"]?["gridChargingAllowed"] is JsonValue g && g.TryGetValue<bool>(out var ok) && !ok)
                throw new UserError("Diese CCU darf laut ihren eigenen Einstellungen nicht aus dem Netz laden.");
            var changes = new JsonObject();
            if (slots.Count > 0) changes["chargingPlans"] = ChargePlan.Build(s, slots, until);
            var mode = slots.Count > 0 ? "time" : "none";
            if (J.Str(s, "chargePlan") != mode) changes["chargePlan"] = mode;
            if (changes.Count == 0) continue;
            var after = await WriteAsync(c, s, changes);
            // Nicht auf HTTP 200 verlassen: zurücklesen und vergleichen
            if (J.Str(after, "chargePlan") != mode || (slots.Count > 0 && !ChargePlan.Read(after).SequenceEqual(slots)))
            {
                if (await ChargePlan.ConfirmAsync(c.Host, slots) is { } no) throw new UserError($"CCU {c.Short} {no.Text}." + (no.Slots && slots.Count > Quarters.FewestWindows ? " Versuche es mit weniger Zeitfenstern." : ""));
                after = await ReadAsync(c);
            }
            _ccuSettings[c.Serial] = after;
            Log($"CCU {c.Short}: " + (slots.Count > 0 ? "Zeitplan " + ChargePlan.Text(slots) : "Zeitplan beendet"));
        }
        return slots.Count == 0 ? "Der Zeitplan ist beendet, die CCU regelt wieder selbst."
            : until is DateTime u ? $"Der Zeitplan steht in der CCU, gültig bis {u:dd.MM. HH:mm} Uhr." : "Der tägliche Zeitplan steht in der CCU.";
    }

    /// <summary>Prüft in etwa fünf Minuten, ob die CCU das Enddatum beachtet. Kehrt sofort zurück, der Stand steht in <see cref="TestText"/>.</summary>
    public void StartDateTest(string serial)
    {
        if (A.Enabled || A.States.Count > 0) throw new UserError("Stelle für die Prüfung zuerst die Betriebsart auf „Automatisch“.");
        if (PlanDateTest.Running) throw new UserError("Die Prüfung läuft schon.");
        _ = Test(Ccu(serial));
        async Task Test(CcuEntry c)
        {
            TestText = "Prüfung beginnt …";
            var r = await PlanDateTest.RunAsync(c, t => TestText = t);
            if (r.Outcome != PlanDateTest.Outcome.Unclear) { Settings.EndDateWorks[c.Serial] = r.Outcome == PlanDateTest.Outcome.Works; Settings.Save(); }
            TestText = r.Text + (Settings.PlanBackup is null ? " Der bisherige Zeitplan ist wieder in der CCU."
                : " Achtung: Der bisherige Zeitplan ließ sich noch nicht wiederherstellen. Das Programm versucht es weiter.");
            Log("Datumsprüfung: " + TestText);
        }
    }

    // ---------------------------------------------------------------- Verlauf

    public async Task<object> HistoryAsync(string range)
    {
        var hosts = Settings.Ccus.Where(c => c.Host.Length > 0).Select(c => c.Host).ToList();
        if (hosts.Count == 0) throw new UserError("Es ist noch keine CCU bekannt.");
        DateTime now = DateTime.Now, today = now.Date;
        List<HistoryPoint> pts;
        bool power = range is "hour" or "six";
        var first = new DateTime(today.Year, today.Month, 1);
        var (from, end) = range switch
        {
            "today" => (today, now), "week" => (today.AddDays(-6), now), "month" => (today.AddDays(-29), now),
            "this" => (first, now), "last" => (first.AddMonths(-1), first),
            "hour" => (now.AddHours(-1), now), "six" => (now.AddHours(-6), now), _ => throw new UserError("Diesen Zeitraum gibt es nicht."),
        };
        string? month = range is "this" or "last" ? from.ToString("yyyy-MM", CultureInfo.InvariantCulture) : null;
        HistoryGap? gap = null; int unknown = 0;
        try
        {
            switch (range)
            {
                case "hour": pts = await CcuHistory.GetAllAsync(hosts, "minutes", from, end, default); break;
                case "six": pts = await CcuHistory.GetAllAsync(hosts, "minutes", from, end, default); break;
                case "today":
                    pts = await CcuHistory.GetAllAsync(hosts, "hours", today, now, default);
                    gap = HistoryGap.Find(pts.Where(p => p.Time.AddHours(1) <= now).ToList(), from, t => t.AddMinutes(-t.Minute).AddSeconds(-t.Second).ToUniversalTime().AddHours(1).ToLocalTime());
                    break;
                default:
                    pts = await CcuHistory.GetAllAsync(hosts, "days", from, end, default);
                    pts.RemoveAll(p => p.Time.Date == today || p.Time < from || p.Time >= end);
                    gap = HistoryGap.Find(pts, from, t => t.Date.AddDays(1));
                    var charged = HourLog.Sums(Settings.Ccus).GroupBy(x => x.Hour.Date).ToDictionary(g => g.Key, g => g.Sum(x => x.Charged) / 1000);
                    pts = pts.Select(p => p with { EnergyCharge = charged.GetValueOrDefault(p.Time.Date) }).ToList();
                    unknown = pts.Count(p => !charged.ContainsKey(p.Time.Date));
                    if (end <= today) break;
                    // Die CCU liefert nur abgeschlossene Tage: heute aus den Stunden zusammenrechnen
                    var h = await CcuHistory.GetAllAsync(hosts, "hours", today, now, default);
                    if (h.Count > 0)
                        pts.Add(new HistoryPoint(today, null, null, null, null, h.Sum(p => p.EnergyOutput), h.Sum(p => p.EnergyPv), h.Sum(p => p.EnergyImport), h.Sum(p => p.EnergyExport), EnergyCharge: h.Sum(p => p.EnergyCharge)));
                    break;
            }
        }
        catch (Exception ex) when (ex is not UserError) { throw new UserError($"Der Verlauf konnte nicht gelesen werden ({ex.Message})."); }
        double import = pts.Sum(p => p.EnergyImport), other = month is null ? 0 : Settings.OtherKwh.GetValueOrDefault(month);
        return new
        {
            power, range, from, to = end,
            gap = gap is null ? null : new { hours = gap.Hours, first = gap.First, import = gap.Share > 0 ? import / (1 - gap.Share) : (double?)null },
            chargeUnknownDays = unknown,
            month, other = month is not null && Settings.OtherKwh.ContainsKey(month) ? other : (double?)null,
            points = pts.Select(p => power ? new { time = p.Time, pv = p.Pv, output = p.Output, house = p.House, grid = p.Grid }
                : new { time = p.Time, pv = (double?)p.EnergyPv, output = (double?)p.EnergyOutput, house = (double?)p.EnergyHouse, grid = (double?)p.EnergyImport }),
            sums = new { pv = pts.Sum(p => p.EnergyPv), output = pts.Sum(p => p.EnergyOutput), house = pts.Sum(p => p.EnergyHouse) + other, import, export = pts.Sum(p => p.EnergyExport), charge = pts.Sum(p => p.EnergyCharge) },
        };
    }

    /// <summary>Monatsertrag weiterer Balkonkraftwerke, den die CCU nicht sieht. null löscht den Eintrag.</summary>
    public void SetOther(string month, double? kwh)
    {
        if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m) || m > DateTime.Today || m < DateTime.Today.AddYears(-2))
            throw new UserError("Dieser Monat ist nicht möglich.");
        if (kwh is not null and not (>= 0 and <= 5000)) throw new UserError("Bitte einen Wert zwischen 0 und 5000 kWh eintragen.");
        if (kwh is double v) Settings.OtherKwh[month] = v; else Settings.OtherKwh.Remove(month);
        Settings.Save();
    }

    // ---------------------------------------------------------------- Solarprognose

    public object SolarView()
    {
        var s = Settings.Solar;
        var hours = SolarForecast.Hours;
        DateTime now = DateTime.Now, today = now.Date;
        double K(DateTime a, DateTime b) => SolarForecast.Kwh(hours, a, b);
        string learn = !s.Learn ? "Schätzung ohne Verschattung." : SolarForecast.Correction is not { } l
            ? $"Schätzung ohne Verschattung. Sobald die CCU Werte von {SolarLearning.MinDays} Tagen liefert, passt sich die Prognose an deine Anlage an."
            : $"An deine Anlage angepasst: aus {l.Days} Tagen gelernt, echter Ertrag rund {l.Factor * 100:0} % der Berechnung." + (l.Factor is < 0.4 or > 1.5 ? " Das weicht stark ab, prüfe bitte die Angaben zur Anlage." : "");
        return new
        {
            ready = s.Ready, loaded = hours.Count > 0, error = SolarForecast.Error,
            setup = new { place = s.Place, lat = s.Lat, lon = s.Lon, loss = s.Loss, learn = s.Learn, areas = s.Areas },
            kwp = s.Areas.Sum(a => a.Kwp), learnText = learn,
            left = K(now, today.AddDays(1)),
            days = hours.Count == 0 ? null : Enumerable.Range(0, 7).Select(i =>
            {
                var d = today.AddDays(i);
                var w = SolarForecast.Days.FirstOrDefault(x => x.Date == d);
                return new { name = i == 0 ? "Heute" : i == 1 ? "Morgen" : d.ToString("ddd dd.", De), kwh = K(d, d.AddDays(1)), weather = w?.Text, max = w?.Max, min = w?.Min,
                    hours = Enumerable.Range(0, 24).Select(h => Math.Round(hours.FirstOrDefault(x => x.Hour == d.AddHours(h))?.Wh ?? 0)) };
            }),
        };
    }

    public async Task SaveSolarAsync(SolarSetup n)
    {
        if (n.Place.Trim().Length is < 2 or > 200 || Math.Abs(n.Lat) > 90 || Math.Abs(n.Lon) > 180 || (n.Lat == 0 && n.Lon == 0)) throw new UserError("Bitte zuerst den Ort suchen.");
        if (n.Areas.Count is 0 or > 12 || n.Areas.Any(a => a.Count is < 1 or > 200 || a.Wp is < 10 or > 1000 || a.Tilt is < 0 or > 90 || a.Azimuth is < 0 or >= 360))
            throw new UserError("Bitte prüfe die Module: Anzahl 1 bis 200, 10 bis 1000 Wp je Modul, Neigung 0 bis 90 Grad.");
        if (n.Loss is < 0 or > 60) throw new UserError("Die Systemverluste müssen zwischen 0 und 60 % liegen.");
        n.Place = n.Place.Trim();
        Settings.Solar = n;
        Settings.Save();
        await SolarForecast.RefreshAsync(true);
        if (Mode == "plan") await Auto.ReplanAsync();
    }

    // ---------------------------------------------------------------- Wintermodus

    private object WinterView()
    {
        var w = Settings.Winter;
        double cap = WinterMode.Capacity(Totals().Ccus);
        return new
        {
            enabled = w.Enabled, low = w.Low, high = w.High, useForecast = w.UseForecast, dayKwh = w.DayKwh > 0 ? w.DayKwh : (double?)null, autoKwh = cap / 2,
            text = Winter.Conflict ?? Settings.Ccus.Select(c => Winter.ErrorFor(c.Serial)).FirstOrDefault(e => e is not null) ??
                Winter.Text(),
            from = w.From, to = w.To,
            warn = Winter.Conflict is not null,
        };
    }

    public async Task SaveWinterAsync(bool enabled, int low, int high, bool useForecast, double dayKwh, string from, string to)
    {
        if (low is < 10 or > 45) throw new UserError("„Sammeln ab“ muss zwischen 10 und 45 % liegen.");
        if (high is < 50 or > 95) throw new UserError("„Abgeben ab“ muss zwischen 50 und 95 % liegen.");
        if (dayKwh is < 0 or > 500) throw new UserError("Bitte bei den kWh eine Zahl über 0 eintragen oder das Feld leer lassen.");
        if (from.Length == 0 != (to.Length == 0)) throw new UserError("Bitte beim Zeitraum Anfang und Ende angeben oder beides leer lassen.");
        if (from.Length > 0 && (WinterMode.DayOfYear(from) is null || WinterMode.DayOfYear(to) is null)) throw new UserError("Diesen Tag gibt es nicht. Bitte prüfe den Zeitraum.");
        var w = Settings.Winter;
        if (w.Enabled != enabled) Winter.Conflict = null;
        (w.Enabled, w.Low, w.High, w.UseForecast, w.DayKwh) = (enabled, low, high, useForecast, dayKwh);
        (w.From, w.To) = (from, to);
        foreach (var s in w.States.Values.Where(s => s.Phase == WinterMode.Collect)) s.Target = high;
        Settings.Save();
        await Winter.TickAsync(true);
        _limitsAt = DateTime.MinValue;
    }

    // ---------------------------------------------------------------- Einstellungen

    public object SettingsView() => new
    {
        priceZone = Settings.PriceZone, priceHours = Settings.PriceHours, priceExtra = Settings.PriceExtraSet ?? Settings.PriceExtra > 0 ? Settings.PriceExtra : (double?)null,
        priceExtraLow = Settings.PriceExtraLow, lowFrom = Settings.LowFrom, lowTo = Settings.LowTo, priceVat = Settings.PriceVat, priceSpread = Settings.PriceSpread,
        lossPercent = Settings.LossPercent, wearCent = Settings.WearCent, planHolds = Settings.PlanHolds, priceForecast = Settings.PriceForecast, priceHourly = Settings.PriceHourly,
        mqttEnabled = Settings.MqttEnabled, mqttHost = Settings.MqttHost, mqttPort = Settings.MqttPort, mqttUser = Settings.MqttUser, mqttHasPass = Settings.MqttPass.Length > 0,
        theme = Settings.Theme, scanNet = Settings.ScanNet, pvNames = Settings.PvNames,
    };

    /// <summary>Übernimmt einzelne Einstellungen. Unbekannte Namen werden abgelehnt.</summary>
    public async Task SaveSettingsAsync(JsonObject n)
    {
        var s = Settings;
        bool price = false, zone = false;
        double? Number(JsonNode? v, double max, string label)
        {
            if (v is null) return null;
            if (v is JsonValue x && x.TryGetValue<double>(out var d) && d >= 0 && d <= max) return d;
            throw new UserError($"{label}: Bitte eine Zahl von 0 bis {max.ToString("0.#", De)} eintragen.");
        }
        int Int(JsonNode? v, int min, int max, string label) => v is JsonValue x && x.TryGetValue<int>(out var i) && i >= min && i <= max ? i : throw new UserError($"{label}: Erlaubt sind {min} bis {max}.");
        bool Bool(JsonNode? v) => v is JsonValue x && x.TryGetValue<bool>(out var b) && b;
        string Text(JsonNode? v, int max) => v is JsonValue x && x.TryGetValue<string>(out var t) && t.Length <= max ? t.Trim() : throw new UserError("Eine Eingabe ist zu lang.");
        foreach (var (key, v) in n)
            switch (key)
            {
                case "priceZone": s.PriceZone = Text(v, 5) is "AT" ? "AT" : "DE-LU"; price = zone = true; break;
                case "priceHours": s.PriceHours = Int(v, 0, 8, "Ladestunden"); price = true; break;
                case "priceExtra": var e = Number(v, 200, "Zuschläge"); (s.PriceExtra, s.PriceExtraSet) = (e ?? 0, e is not null); price = true; break;
                case "priceExtraLow": s.PriceExtraLow = Number(v, 200, "Andere Zuschläge"); price = true; break;
                case "lowFrom": s.LowFrom = Int(v, 0, 23, "Uhrzeit"); price = true; break;
                case "lowTo": s.LowTo = Int(v, 0, 23, "Uhrzeit"); price = true; break;
                case "priceVat": s.PriceVat = Bool(v); price = true; break;
                case "priceSpread": s.PriceSpread = Number(v, 100, "Preisabstand"); price = true; break;
                case "lossPercent": s.LossPercent = Number(v, 90, "Verluste") ?? NeedCosts.DefaultLoss; price = true; break;
                case "wearCent": s.WearCent = Number(v, 100, "Abnutzung") ?? NeedCosts.DefaultWear; price = true; break;
                case "planHolds": s.PlanHolds = Bool(v); price = true; break;
                case "priceForecast": s.PriceForecast = Bool(v); price = true; break;
                case "priceHourly": s.PriceHourly = Bool(v); price = true; break;
                case "mqttEnabled": s.MqttEnabled = Bool(v); break;
                case "mqttHost": s.MqttHost = Text(v, 200); break;
                case "mqttPort": s.MqttPort = Int(v, 1, 65535, "Port"); break;
                case "mqttUser": s.MqttUser = Text(v, 200); break;
                case "mqttPass": s.MqttPass = v is JsonValue p && p.TryGetValue<string>(out var pw) && pw.Length <= 500 ? pw : ""; break;
                case "theme": s.Theme = Text(v, 5) is "dark" or "light" or "auto" ? Text(v, 5) : throw new UserError("Diese Darstellung gibt es nicht."); break;
                case "scanNet": s.ScanNet = Text(v, 100); break;
                case "pvNames":
                    if (v is JsonObject names && names.Count <= 50) s.PvNames = names.ToDictionary(x => x.Key, x => Text(x.Value, 40));
                    break;
                default: throw new UserError($"Unbekannte Einstellung „{key}“.");
            }
        s.Save();
        if (zone) await Prices.ZoneChangedAsync();
        if (!price) return;
        await Prices.RefreshNeedAsync();
        if (Mode == "plan") await Auto.ReplanAsync();
    }
}

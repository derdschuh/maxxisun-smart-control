using System.Text.Json.Nodes;

namespace SmartControl;

public sealed class AutoPlanSettings
{
    public bool Enabled { get; set; }
    /// <summary>Zuletzt erfolgreich geplant.</summary>
    public DateTime? PlannedAt { get; set; }
    /// <summary>So weit reichten die Preise beim letzten Planen.</summary>
    public DateTime PricesUntil { get; set; }
    /// <summary>Raster der gemerkten Zeiten in Minuten; 0 = Stunden aus Versionen vor 3.10.</summary>
    public int Grid { get; set; }
    /// <summary>Geplante Ladezeiten (Beginn der Viertelstunden).</summary>
    public List<DateTime> Hours { get; set; } = new();
    /// <summary>Zeiten, in denen der Speicher geschont wird (Beginn der Viertelstunden).</summary>
    public List<DateTime> Holds { get; set; } = new();
    /// <summary>„charge“ oder „hold“: von Hand oder von Home Assistant vorgegeben statt berechnet. Leer = Ladeautomatik.</summary>
    public string Override { get; set; } = "";
    /// <summary>Viertelstunden der letzten 24 Stunden, in denen ein Ladefenster der Automatik in der CCU aktiv war.</summary>
    public List<DateTime> Done { get; set; } = new();
    /// <summary>Preisgrenzen (Endpreis) der letzten Planung mit festen Ladestunden; 0 = keine.</summary>
    public double Buy { get; set; }
    public double Use { get; set; }
    /// <summary>Preisgrenze, zu der zuletzt wirklich geladen wurde.</summary>
    public double Paid { get; set; }
    public string Head { get; set; } = "";
    public string Note { get; set; } = "";
    public Dictionary<string, AutoPlanState> States { get; set; } = new();
}

/// <summary>Was die Automatik zuletzt in eine CCU geschrieben hat.</summary>
public sealed class AutoPlanState
{
    /// <summary>true, solange unser Zeitplan in der CCU aktiv ist.</summary>
    public bool Active { get; set; }
    public List<PlanSlot> Slots { get; set; } = new();
    /// <summary>Enddatum, das mit in die CCU geschrieben wurde.</summary>
    public DateTime End { get; set; }
    /// <summary>Zuletzt gesendeter Plan, den die CCU nicht bestätigt hat. Kommt er doch noch an, ist das keine fremde Änderung.</summary>
    public List<PlanSlot> Tried { get; set; } = new();
    /// <summary>Was vor diesem Versuch in der CCU stand. Lehnt sie ab, bleibt es stehen, auch das ist keine fremde Änderung.</summary>
    public List<PlanSlot> Before { get; set; } = new();
    public string BeforeMode { get; set; } = "";
    public bool Ours(string? mode, List<PlanSlot> inCcu) => Tried.Count > 0 &&
        (mode == "time" && inCcu.Count > 0 && inCcu.All(Tried.Contains) || (mode == "time" || mode == BeforeMode) && inCcu.SequenceEqual(Before));
    /// <summary>Nach dem Ausschalten beenden? Ein fremder Plan, den unser Versuch nicht berührt hat, bleibt.</summary>
    public bool Ends(List<PlanSlot> inCcu) => inCcu.SequenceEqual(Slots) && Active || Ours("time", inCcu) && (BeforeMode != "time" || !inCcu.SequenceEqual(Before));
}

/// <summary>Ergebnis einer Berechnung. <paramref name="Error"/> gesetzt = konnte nicht planen.</summary>
public sealed record AutoResult(List<DateTime> Hours, List<DateTime> Holds, DateTime PricesUntil, string Head, string Note, string? Error = null, double Buy = 0, double Use = 0);

/// <summary>
/// Plant das Netzladen selbstständig: sobald neue Börsenpreise da sind und sonst alle zwei Stunden. In die CCU geschrieben
/// wird nur, wenn sich die Ladezeiten ändern. Nach der letzten Ladezeit stellt sie die CCU wieder auf „Automatisch“,
/// damit sich ein Plan nicht am nächsten Tag wiederholt.
/// </summary>
public sealed class AutoPlan
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Func<Task<AutoResult>> _compute;
    private readonly Func<Task<DateTime>> _pricesUntil;
    private DateTime _retry = DateTime.MinValue, _checked = DateTime.MinValue;
    private bool _busy, _failed, _ending, _again, _fewer;

    public event Action? Changed;
    public event Action<string>? Log;
    /// <summary>Letzter Fehler, bis ein Durchlauf wieder klappt.</summary>
    public string? Error { get; private set; }
    /// <summary>Grund, falls sich die Automatik selbst ausgeschaltet hat.</summary>
    public string? Conflict { get; set; }

    /// <param name="pricesUntil">bis wann gerade veröffentlichte Preise vorliegen</param>
    public AutoPlan(Func<Task<AutoResult>> compute, Func<Task<DateTime>> pricesUntil)
    {
        (_compute, _pricesUntil) = (compute, pricesUntil);
        A.Grid = 15;
        // Plan aus einer Version, die noch mehr Zeitfenster erlaubte: neu planen statt ihn zu schreiben
        if (ChargePlan.FromTimes(A.Hours, A.Holds).Count > Quarters.MaxWindows) A.PlannedAt = null;
    }

    private AutoPlanSettings A => _settings.AutoPlan;

    /// <summary>Läuft gerade eine geplante Ladezeit? Dann wird nicht umgeplant.</summary>
    public static bool Charging(IEnumerable<DateTime> hours, DateTime now) => hours.Any(h => h <= now && now < h + Quarters.Length);

    public static bool Due(AutoPlanSettings a, DateTime now, DateTime pricesUntil) =>
        a.PlannedAt is not DateTime at ||
        // Feste Vorgabe: rechtzeitig verlängern, bevor das Zeitfenster ausläuft
        (a.Override.Length > 0 && (now < at || now - at >= TimeSpan.FromHours(1))) || a.Override.Length == 0 && !Charging(a.Hours, now) && (now - at >= TimeSpan.FromHours(2) || now < at || pricesUntil > a.PricesUntil);

    /// <summary>Steht noch ein Zeitplan der Automatik in einer CCU?</summary>
    public AutoPlanState? InCcu => A.States.Values.FirstOrDefault(s => s.Active);

    /// <summary>Vor dem Schließen: keine neuen Durchläufe mehr, einen laufenden noch kurz abwarten.</summary>
    public async Task PauseAsync()
    {
        _ending = true;
        for (int i = 0; _busy && i < 100; i++) await Task.Delay(100);
    }

    /// <summary>Das Programm bleibt doch offen.</summary>
    public void Resume() => _ending = false;

    /// <summary>
    /// Beendet den Zeitplan in der CCU, ohne die Automatik auszuschalten. Beim nächsten Start plant sie neu.
    /// Vorher <see cref="PauseAsync"/> aufrufen. false = nicht überall gelungen, Grund in <see cref="Error"/>.
    /// </summary>
    public async Task<bool> EndPlanAsync()
    {
        if (_busy) { Error = "Die Automatik schreibt gerade noch"; return false; }
        _busy = true;
        _failed = false;
        try { await StopAsync(); }
        finally { _busy = false; }
        return InCcu is null;
    }

    /// <summary>Annahmen geändert: gleich neu planen, auch mitten in einer Ladestunde.</summary>
    public async Task ReplanAsync()
    {
        if (!A.Enabled) return;
        _again = true;
        A.PlannedAt = null;
        await TickAsync(true);
    }

    /// <summary>Etwa alle 30 Sekunden in der Hauptschleife aufrufen.</summary>
    /// <param name="force">nach einer Bedienung sofort, ohne Wartezeit nach Fehlern</param>
    public async Task TickAsync(bool force = false)
    {
        if (PlanDateTest.Running || _settings.PlanBackup is not null) return;
        if (_ending || _busy || (!A.Enabled && A.States.Count == 0) || (!force && DateTime.Now < _retry)) return;
        _busy = true;
        _failed = false;
        try
        {
            if (!A.Enabled) { await StopAsync(); return; }

            var until = A.Override.Length > 0 ? A.PricesUntil : await _pricesUntil();
            var now = DateTime.Now;
            // Lehnt die CCU einen Plan ab, gleich noch einmal mit weniger Zeitfenstern planen
            for (bool first = true; first || _fewer; first = false)
            {
                _fewer = false;
                bool due = !first || Due(A, now, until);
                if (due)
                {
                    _again = false;
                    var r = A.Override.Length > 0 ? Fixed(A.Override, now) : await _compute();
                    if (!A.Enabled || _ending) return;   // in der Zwischenzeit ausgeschaltet, der nächste Durchlauf räumt auf
                    if (r.Error is string e) { Fail(e); }
                    else
                    {
                        (A.Hours, A.Holds, A.PricesUntil, A.Head, A.Note, A.PlannedAt) = (r.Hours, r.Holds, r.PricesUntil, r.Head, r.Note, _again ? null : now);
                        if (A.Override.Length == 0) (A.Buy, A.Use) = (r.Buy, r.Use);
                        _settings.Save();
                    }
                }
                // Abgelaufene Stunden zählen nicht mehr. So endet der Plan auch dann, wenn das Planen gerade nicht klappt.
                bool over = A.Hours.Concat(A.Holds).All(h => h + Quarters.Length <= now);
                if (A.PlannedAt is not null && (due || over || now - _checked >= TimeSpan.FromMinutes(10)))
                {
                    await ApplyAsync(now);
                    if (!_failed) (Error, _retry) = (null, DateTime.MinValue);
                }
                if (_ending || !A.Enabled) break;
            }
            NoteCharging(now);
        }
        finally { _busy = false; Changed?.Invoke(); }
    }

    /// <summary>Merkt sich, wann wirklich ein Ladefenster lief, damit feste Ladestunden nicht doppelt geladen werden.</summary>
    private void NoteCharging(DateTime now)
    {
        var q = Quarters.Floor(now);
        int m = (int)q.TimeOfDay.TotalMinutes;
        if (!A.Enabled || A.Override.Length > 0 || A.Done.Contains(q) || !A.States.Values.Any(s => s.Active && s.Slots.Any(x => x.Mode == "charge" && x.Start <= m && m < x.End))) return;
        A.Done = A.Done.Where(t => t > q.AddDays(-1) && t < q).Append(q).ToList();
        A.Paid = A.Buy;
        _settings.Save();
    }

    /// <summary>
    /// Feste Vorgabe für die nächsten drei Stunden. Bewusst kurz: Fällt das Programm aus, lädt der Speicher nicht endlos weiter.
    /// </summary>
    private static AutoResult Fixed(string mode, DateTime now)
    {
        var times = Enumerable.Range(0, 12).Select(i => Quarters.Floor(now) + i * Quarters.Length).ToList();
        return mode == "charge" ? new(times, new(), DateTime.MinValue, "Der Speicher lädt aus dem Netz", "Bis zum maximalen Ladestand, unabhängig vom Preis.")
            : new(new(), times, DateTime.MinValue, "Der Speicher hält seinen Strom", "Das Haus läuft am Netz, Sonnenstrom lädt weiter.");
    }

    private async Task ApplyAsync(DateTime now)
    {
        // Jede Uhrzeit darf nur einmal vorkommen, der Plan reicht deshalb höchstens 24 Stunden weit
        var end = Quarters.Floor(now).AddDays(1);
        List<DateTime> Open(List<DateTime> all, DateTime until) => all.Where(h => h + Quarters.Length > now && h < until).ToList();
        List<PlanSlot> Slots(DateTime until) => ChargePlan.FromTimes(Open(A.Hours, until), Open(A.Holds, until));
        var slots = Slots(end);
        bool looked = false;
        foreach (var c in _settings.Ccus.Where(c => c.Host.Length > 0).ToList())
        {
            bool known = A.States.TryGetValue(c.Serial, out var s);
            s ??= new AutoPlanState();
            // Nichts geplant und nichts gesetzt: nur alle zehn Minuten nachsehen
            if (known && !s.Active && slots.Count == 0 && now - _checked < TimeSpan.FromMinutes(10)) continue;

            var root = await CcuHttp.GetSettingsAsync(c.Host);
            if (root?["settings"] is not JsonObject set || J.Str(root, "serial") != c.Serial) { Fail($"CCU {c.Short} ist nicht erreichbar"); continue; }
            looked = true;
            var mode = J.Str(set, "chargePlan");
            var inCcu = ChargePlan.Read(set);
            // Nach dem Enddatum darf die CCU den Plan von sich aus beendet haben
            bool ended = s.Active && now >= s.End && mode != "time";
            if (ended) s = new AutoPlanState();
            if (known && !ended && !s.Ours(mode, inCcu) && (s.Active ? mode != "time" || !inCcu.SequenceEqual(s.Slots) : mode is "time" or "price"))
            {
                // Von Hand oder in der App geändert: nicht dagegen arbeiten, den neuen Stand so lassen
                Conflict = "Zeitplan oder Ladestrategie wurden an anderer Stelle geändert. Die Steuerung hat sich deshalb ausgeschaltet.";
                Log?.Invoke($"Ladeautomatik {c.Short}: {Conflict}");
                (A.Enabled, A.Override) = (false, "");
                A.States.Remove(c.Serial);
                _settings.Save();
                return;
            }

            // Bereits abgelaufene Fenster am Anfang eines laufenden Plans stören nicht, dafür nicht neu schreiben
            // Reicht der gesetzte Plan noch mindestens 12 Stunden, zählt nur dieser Zeitraum. Sonst käme alle paar Minuten eine neue Viertelstunde dazu.
            if (s.Active && slots.Count > 0 && s.End <= end && s.End > now.AddHours(12) && Same(s.Slots, Slots(s.End), now)) continue;
            if (slots.Count == 0 && mode is not ("time" or "price")) { A.States[c.Serial] = new AutoPlanState(); _settings.Save(); continue; }

            var changes = slots.Count == 0 ? new JsonObject { ["chargePlan"] = "none" }
                : new JsonObject { ["chargingPlans"] = ChargePlan.Build(set, slots, end) };
            if (slots.Count > 0 && mode != "time") changes["chargePlan"] = "time";
            if (!await WriteAsync(c, set, changes, slots))
            {
                (s.Tried, s.Before, s.BeforeMode) = (slots, inCcu, s.Tried.Count > 0 ? s.BeforeMode : mode ?? "");
                A.States[c.Serial] = s;
                _settings.Save();
                if (_fewer) return;
                continue;
            }
            A.States[c.Serial] = new AutoPlanState { Active = slots.Count > 0, Slots = slots, End = end };
            _settings.Save();
            Log?.Invoke($"Ladeautomatik {c.Short}: " + (slots.Count == 0 ? "kein Laden oder Halten, Ladestrategie „Automatisch“" : ChargePlan.Text(slots)));
        }
        if (looked && !_failed) _checked = now;
    }

    /// <summary>Gleicht der gesetzte Plan dem neuen, wenn man bereits vergangene Stunden weglässt?</summary>
    public static bool Same(IReadOnlyList<PlanSlot> set, IReadOnlyList<PlanSlot> wanted, DateTime now)
    {
        // Uhrzeiten auf die kommenden 24 Stunden abbilden, in Viertelstunden
        static HashSet<int> Quarters(IEnumerable<PlanSlot> s) => s.SelectMany(x => Enumerable.Range(x.Start / 15, (x.End - x.Start) / 15).Select(q => x.Mode == "charge" ? q : q + 1000)).ToHashSet();
        var a = Quarters(set);
        var b = Quarters(wanted);
        if (a.SetEquals(b)) return true;
        // Der gesetzte Plan darf zusätzlich nur Zeiten enthalten, die in den letzten 2 Stunden abgelaufen sind;
        // ältere würden vor dem Ende des Plans erneut drankommen
        int q = (now.Hour * 60 + now.Minute) / 15;
        return b.IsSubsetOf(a) && a.Except(b).All(x => (q - x % 1000 + 96) % 96 is > 0 and <= 12);
    }

    /// <summary>Nach dem Ausschalten: unseren Plan beenden, einen fremden nicht anfassen.</summary>
    private async Task StopAsync()
    {
        foreach (var (serial, s) in A.States.ToList())
        {
            var c = _settings.Ccus.FirstOrDefault(x => x.Serial == serial);
            if ((s.Active || s.Tried.Count > 0) && c is { Host.Length: > 0 })
            {
                var root = await CcuHttp.GetSettingsAsync(c.Host);
                if (root?["settings"] is not JsonObject set || J.Str(root, "serial") != serial) { Fail($"CCU {c.Short} ist nicht erreichbar"); continue; }
                if (J.Str(set, "chargePlan") == "time" && s.Ends(ChargePlan.Read(set)) &&
                    !await WriteAsync(c, set, new JsonObject { ["chargePlan"] = "none" }, new())) continue;
                Log?.Invoke($"Ladeautomatik {c.Short}: Zeitplan beendet, Ladestrategie „Automatisch“");
            }
            A.States.Remove(serial);
        }
        if (A.States.Count == 0) { (A.Hours, A.Holds, A.PlannedAt, A.Head, A.Note) = (new(), new(), null, "", ""); Error = null; }
        _settings.Save();
    }

    private async Task<bool> WriteAsync(CcuEntry c, JsonObject set, JsonObject changes, List<PlanSlot> expected)
    {
        CcuHttp.AddEditTokens(changes, set);
        var (ok, msg) = await CcuHttp.PatchSettingsAsync(c.Host, c.Serial, changes);
        string why = msg;
        bool slots = !ok && msg.StartsWith("CCU antwortete mit HTTP 4");   // schon beim Schreiben abgelehnt
        if (ok)
        {
            if (await ChargePlan.ConfirmAsync(c.Host, expected) is not { } no) return true;
            (why, slots) = ($"CCU {c.Short} {no.Text}", no.Slots);
        }
        if (slots && Fewer(expected.Count)) Log?.Invoke($"Ladeautomatik: {why.TrimEnd('.')}. Plane neu mit höchstens {Quarters.MaxWindows} Zeitfenstern.");
        else Fail(why);
        return false;
    }

    /// <summary>
    /// Die CCU hat einen Plan mit <paramref name="count"/> Zeitfenstern abgelehnt: Grenze senken. false, wenn schon wenige
    /// Fenster nicht gingen. Dann liegt es nicht an der Anzahl, und die Grenze gilt wieder wie üblich.
    /// </summary>
    private bool Fewer(int count)
    {
        _fewer = count > Quarters.FewestWindows && Quarters.MaxWindows > Quarters.FewestWindows && A.Override.Length == 0;
        Quarters.MaxWindows = _fewer ? Math.Max(Quarters.FewestWindows, Math.Min(Quarters.MaxWindows, count) - 2) : Quarters.DefaultWindows;
        (_settings.Windows, _settings.WindowsAt) = (Quarters.MaxWindows, _fewer ? DateTime.Now : default);
        _settings.Save();
        return _fewer;
    }

    private void Fail(string text)
    {
        text = text.TrimEnd('.');
        if (Error != text) Log?.Invoke($"Ladeautomatik: {text}. Neuer Versuch in 5 Minuten.");
        Error = text;
        _failed = true;
        _checked = DateTime.MinValue;
        _retry = DateTime.Now.AddMinutes(5);
    }
}

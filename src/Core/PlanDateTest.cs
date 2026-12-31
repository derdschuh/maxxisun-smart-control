using System.Globalization;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Zeitplan, der nach einer abgebrochenen Prüfung wiederhergestellt werden muss.</summary>
public sealed class PlanBackup
{
    public string Serial { get; set; } = "";
    public string Host { get; set; } = "";
    public string Mode { get; set; } = "none";
    public string Plans { get; set; } = "{}";
}

/// <summary>
/// Findet heraus, ob die CCU das Datum im Zeitplan beachtet: erst lädt sie mit einem gültigen Plan, dann bekommt derselbe
/// Plan ein Enddatum in der Vergangenheit. Hört sie auf zu laden, wertet sie das Datum aus. Danach kommt der alte Plan zurück.
/// </summary>
public static class PlanDateTest
{
    public enum Outcome { Works, Ignored, Unclear }
    public sealed record Result(Outcome Outcome, string Text);

    /// <summary>Zeiten in Sekunden, für Tests kürzbar.</summary>
    public sealed class Times { public double Step = 3, Start = 150, Stop = 150, Steady = 45; }

    private const string Aborted = "Die Prüfung wurde abgebrochen.";
    private const string NotKept = "Die CCU speichert das Enddatum nicht mit. Ein befristeter Zeitplan ist damit nicht möglich.";

    public static bool Running { get; private set; }
    private static volatile bool _abort;

    /// <summary>Bricht eine laufende Prüfung ab und stellt den alten Zeitplan wieder her. false = nicht gelungen.</summary>
    public static async Task<bool> AbortAsync()
    {
        _abort = true;
        for (int i = 0; Running && i < 400; i++) await Task.Delay(100);
        return !Running && await RestoreAsync();
    }

    public static async Task<Result> RunAsync(CcuEntry c, Action<string> status, Times? times = null)
    {
        times ??= new();
        (Running, _abort) = (true, false);
        try
        {
            var root = await CcuHttp.GetSettingsAsync(c.Host);
            if (root?["settings"] is not JsonObject set || J.Str(root, "serial") != c.Serial) return new(Outcome.Unclear, "Die CCU ist gerade nicht erreichbar.");
            if (set["ccuLimits"]?["gridChargingAllowed"] is JsonValue g && g.TryGetValue<bool>(out var allowed) && !allowed)
                return new(Outcome.Unclear, "Diese CCU darf laut ihren eigenen Einstellungen nicht aus dem Netz laden.");
            var first = await LiveAsync(c.Host);
            if (first is null) return new(Outcome.Unclear, "Die Live-Werte der CCU sind gerade nicht lesbar.");
            if (first.Soc >= (J.Num(set, "limitBatteryCharge") ?? 100) - 3) return new(Outcome.Unclear, "Der Speicher ist zu voll. Wiederhole die Prüfung, wenn wieder Platz ist.");
            if (first.Charging) return new(Outcome.Unclear, "Der Speicher lädt gerade schon aus dem Netz. Wiederhole die Prüfung später.");
            int now = (int)DateTime.Now.TimeOfDay.TotalMinutes, start = now / 15 * 15, end = start + 30;
            if (end > 1440) return new(Outcome.Unclear, "So kurz vor Mitternacht geht die Prüfung nicht. Versuch es nach 0 Uhr noch einmal.");

            var settings = AppSettings.Load();
            settings.PlanBackup = new PlanBackup { Serial = c.Serial, Host = c.Host, Mode = J.Str(set, "chargePlan") ?? "none", Plans = set["chargingPlans"]?.ToJsonString() ?? "{\"time_plans\":[],\"price_plans\":[]}" };
            settings.Save();
            try
            {
                return await CheckAsync(c, first, new PlanSlot(start, end, "charge"), status, times);
            }
            finally
            {
                status("Stelle deinen bisherigen Zeitplan wieder her …");
                for (int i = 0; i < 3 && settings.PlanBackup is not null; i++)
                {
                    if (i > 0) await Task.Delay(TimeSpan.FromSeconds(times.Step));
                    await RestoreAsync();
                }
            }
        }
        finally { Running = false; }
    }

    private static async Task<Result> CheckAsync(CcuEntry c, Live before, PlanSlot slot, Action<string> status, Times t)
    {
        // 1. Gegenprobe: Mit gültigem Datum muss die CCU laden, sonst sagt der zweite Schritt nichts aus
        status("Schritt 1 von 2: Plan mit gültigem Datum. Warte, bis der Speicher lädt …");
        if (await WriteAsync(c, slot, DateTime.Today, DateTime.Today.AddDays(1)) is string e1) return new(e1 == NotKept ? Outcome.Ignored : Outcome.Unclear, e1);
        if (!await WaitAsync(c, before, true, t.Start, t.Step * 3, t.Step))
            return new(Outcome.Unclear, _abort ? Aborted : "Die CCU hat mit dem Testplan nicht angefangen zu laden. Damit lässt sich das Datum nicht prüfen.");

        // 2. Gleiche Uhrzeit, aber seit gestern abgelaufen
        status("Schritt 2 von 2: Derselbe Plan, aber seit gestern abgelaufen. Warte, ob das Laden endet …");
        if (await WriteAsync(c, slot, DateTime.Today.AddDays(-3), DateTime.Today.AddDays(-1)) is string e2) return new(Outcome.Unclear, e2);
        bool stopped = await WaitAsync(c, before, false, t.Stop, t.Steady, t.Step);
        if (_abort) return new(Outcome.Unclear, Aborted);
        return stopped
            ? new(Outcome.Works, "Die CCU beachtet das Enddatum. Ein befristeter Zeitplan wiederholt sich nicht, auch wenn das Programm aus ist.")
            : new(Outcome.Ignored, "Die CCU beachtet das Enddatum nicht. Ein Zeitplan wiederholt sich jeden Tag, bis er ersetzt oder ausgeschaltet wird.");
    }

    /// <summary>Schreibt den Testplan und prüft, ob Uhrzeit und Datum so in der CCU stehen. null = in Ordnung.</summary>
    private static async Task<string?> WriteAsync(CcuEntry c, PlanSlot slot, DateTime from, DateTime to)
    {
        if (_abort) return Aborted;
        if ((await CcuHttp.GetSettingsAsync(c.Host))?["settings"] is not JsonObject set) return "Die CCU ist gerade nicht erreichbar.";
        var plans = ChargePlan.Build(set, new[] { slot }, to);
        plans["time_plans"]![0]!["valid_from"] = ChargePlan.Iso(from);
        var changes = new JsonObject { ["chargingPlans"] = plans };
        if (J.Str(set, "chargePlan") != "time") changes["chargePlan"] = "time";
        CcuHttp.AddEditTokens(changes, set);
        var (ok, msg) = await CcuHttp.PatchSettingsAsync(c.Host, c.Serial, changes);
        if (!ok) return "Der Testplan wurde nicht angenommen: " + msg;
        var plan = (await CcuHttp.GetSettingsAsync(c.Host))?["settings"]?["chargingPlans"]?["time_plans"]?[0];
        if (plan is null) return "Der Testplan ist nicht in der CCU angekommen.";
        return DateTimeOffset.TryParse(J.Str(plan, "valid_to"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var kept) && kept.LocalDateTime == to
            ? null : NotKept;
    }

    /// <summary>Wartet, bis der Zustand <paramref name="steady"/> Sekunden am Stück anhält. false = Zeit abgelaufen.</summary>
    private static async Task<bool> WaitAsync(CcuEntry c, Live before, bool charging, double max, double steady, double step)
    {
        double held = 0;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < max || held > 0 && watch.Elapsed.TotalSeconds < max + steady)
        {
            await Task.Delay(TimeSpan.FromSeconds(step));
            if (_abort) return false;
            var l = await LiveAsync(c.Host);
            if (l is null) continue;
            held = l.IsCharging(before) == charging ? held + step : 0;
            if (held >= steady) return true;
        }
        return false;
    }

    public sealed record Live(double Grid, double House, double Dc, double Soc)
    {
        /// <summary>Es kommt deutlich mehr aus dem Netz, als das Haus braucht.</summary>
        public bool Charging => Grid - House >= 300;
        /// <summary>Zusätzlich über die Änderung der Speicherleistung, falls die CCU den Hausverbrauch anders ausweist.</summary>
        public bool IsCharging(Live before) => Charging || (Math.Abs(Dc - before.Dc) >= 300 && Grid - before.Grid >= 250);
    }

    private static async Task<Live?> LiveAsync(string host)
    {
        var n = await CcuHttp.GetLiveAsync(host);
        if (n is null || J.Num(n, "grid") is not double grid || J.Num(n, "house") is not double house) return null;
        return new(grid, house, (n["batteries"] as JsonArray)?.Sum(b => J.Num(b, "batteryDcPower") ?? 0) ?? 0, J.Num(n, "soc") ?? 0);
    }

    /// <summary>Stellt den Plan von vor der Prüfung wieder her, auch nach einem Absturz beim nächsten Start.</summary>
    public static async Task<bool> RestoreAsync()
    {
        var settings = AppSettings.Load();
        if (settings.PlanBackup is not { } b) return true;
        var root = await CcuHttp.GetSettingsAsync(b.Host);
        if (root?["settings"] is not JsonObject set || J.Str(root, "serial") != b.Serial) return false;
        var plans = JsonNode.Parse(b.Plans);
        var changes = new JsonObject { ["chargingPlans"] = plans };
        if (J.Str(set, "chargePlan") != b.Mode) changes["chargePlan"] = b.Mode;
        CcuHttp.AddEditTokens(changes, set);
        if (!(await CcuHttp.PatchSettingsAsync(b.Host, b.Serial, changes)).Ok) return false;
        if ((await CcuHttp.GetSettingsAsync(b.Host))?["settings"] is not JsonObject after || J.Str(after, "chargePlan") != b.Mode ||
            (after["chargingPlans"]?["time_plans"] as JsonArray)?.Count != (JsonNode.Parse(b.Plans)?["time_plans"] as JsonArray)?.Count) return false;
        settings.PlanBackup = null;
        settings.Save();
        return true;
    }
}

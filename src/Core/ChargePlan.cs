using System.Globalization;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Ein Zeitfenster des Ladeplans. Minuten seit Mitternacht, Ende 1440 = Mitternacht.</summary>
public sealed record PlanSlot(int Start, int End, string Mode)
{
    public static string Clock(int minute) => $"{minute / 60 % 24:00}:{minute % 60:00}";
    public string ModeText => Mode == "charge" ? "Laden" : "Halten";
    public override string ToString() => $"{Clock(Start)} bis {Clock(End)} {ModeText}";
}

/// <summary>
/// Zeitplan der CCU V2+ in <c>/api/settings → chargingPlans.time_plans</c>. Das Format stammt aus einem
/// Plan, den die Maxxisun-App in eine CCU2_PLUS (2.44.7) geschrieben hat.
/// </summary>
public static class ChargePlan
{
    /// <summary>Liest „HH:mm“ im 15-Minuten-Raster. 00:00 als Ende bedeutet Mitternacht.</summary>
    public static int? ParseClock(string text, bool end)
    {
        if (!TimeSpan.TryParseExact(text.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t))
            return end && text.Trim() == "24:00" ? 1440 : null;
        int m = (int)t.TotalMinutes;
        if (m % 15 != 0) return null;
        return end && m == 0 ? 1440 : m;
    }

    /// <summary>Prüft die Fenster; null = in Ordnung, sonst Fehlertext.</summary>
    public static string? Check(IReadOnlyList<PlanSlot> slots)
    {
        if (slots.Count == 0) return "Der Zeitplan hat noch kein Zeitfenster.";
        var s = slots.OrderBy(x => x.Start).ToList();
        foreach (var x in s)
            if (x.End <= x.Start) return $"{x}: Das Ende muss nach dem Beginn liegen. Fenster über Mitternacht bitte in zwei Fenster aufteilen.";
        for (int i = 1; i < s.Count; i++)
            if (s[i].Start < s[i - 1].End) return $"{s[i - 1]} und {s[i]} überschneiden sich.";
        return null;
    }

    public static List<PlanSlot> Read(JsonObject settings)
    {
        var list = new List<PlanSlot>();
        if (settings["chargingPlans"]?["time_plans"] is not JsonArray plans) return list;
        foreach (var slot in plans.OfType<JsonObject>().Take(1).SelectMany(p => (p["slots"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()))
        {
            if (ParseClock(J.Str(slot, "start_time") ?? "", false) is int a && ParseClock(J.Str(slot, "end_time") ?? "", true) is int b)
                list.Add(new PlanSlot(a, b, J.Str(slot, "mode") ?? "hold"));
        }
        return list.OrderBy(x => x.Start).ToList();
    }

    /// <summary>Baut <c>chargingPlans</c>. Mit <paramref name="until"/> gilt der Plan ab heute bis zu diesem Zeitpunkt, sonst täglich.</summary>
    public static JsonObject Build(JsonObject settings, IEnumerable<PlanSlot> slots, DateTime? until)
    {
        var plans = settings["chargingPlans"]?.DeepClone() as JsonObject ?? new JsonObject { ["price_plans"] = new JsonArray() };
        var arr = new JsonArray();
        foreach (var s in slots.OrderBy(x => x.Start))
            arr.Add(new JsonObject { ["start_time"] = PlanSlot.Clock(s.Start), ["end_time"] = PlanSlot.Clock(s.End), ["mode"] = s.Mode });
        plans["time_plans"] = new JsonArray(new JsonObject
        {
            ["valid_from"] = until is not null ? Iso(DateTime.Today) : "1970-01-01T00:00:00.000Z",
            ["valid_to"] = until is DateTime e ? Iso(e) : null,
            ["slots"] = arr,
        });
        return plans;
    }

    /// <summary>
    /// Liest nach dem Schreiben zurück und vergleicht. Die CCU bekommt dafür ein paar Sekunden Zeit.
    /// null = übernommen, sonst was nicht passt. <c>Slots</c>: Es liegt an den Zeitfenstern, nicht an Verbindung oder Ladestrategie.
    /// </summary>
    public static async Task<(string Text, bool Slots)?> ConfirmAsync(string host, List<PlanSlot> expected)
    {
        string why = "";
        bool differ = false;
        for (int i = 0; i < 4; i++)
        {
            if (i > 0) await Task.Delay(1500);
            if ((await CcuHttp.GetSettingsAsync(host))?["settings"] is not JsonObject after) { why = "hat geantwortet, ließ sich danach aber nicht mehr lesen"; differ = false; continue; }
            var mode = J.Str(after, "chargePlan");
            var got = Read(after);
            if (mode == (expected.Count > 0 ? "time" : "none") && (expected.Count == 0 || got.SequenceEqual(expected))) return null;
            differ = expected.Count > 0 && !got.SequenceEqual(expected);
            why = "hat den Zeitplan nicht übernommen: " + (expected.Count == 0 ? $"Ladestrategie steht weiter auf „{mode}“"
                : got.Count != expected.Count ? $"{expected.Count} Zeitfenster gesendet, in der CCU stehen {got.Count}"
                : !got.SequenceEqual(expected) ? "gespeichert sind andere Zeitfenster" : $"Ladestrategie steht auf „{mode}“ statt „time“");
        }
        return (why, differ);
    }

    public static string Iso(DateTime local) =>
        DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Lade- und Haltezeiten (Beginn der Viertelstunden) in einem Plan. Jede Uhrzeit darf nur einmal vorkommen, Laden geht vor.</summary>
    public static List<PlanSlot> FromTimes(IEnumerable<DateTime> charge, IEnumerable<DateTime> hold)
    {
        static int Quarter(DateTime t) => (t.Hour * 60 + t.Minute) / 15;
        var c = charge.Select(Quarter).ToHashSet();
        return Join(c, "charge").Concat(Join(hold.Select(Quarter).Where(q => !c.Contains(q)), "hold")).OrderBy(s => s.Start).ToList();
    }

    /// <summary>Kurztext, z. B. „Laden 02:00 bis 05:00, Halten 05:00 bis 07:00“.</summary>
    public static string Text(IEnumerable<PlanSlot> slots) => string.Join(", ", slots.GroupBy(s => s.Mode).OrderBy(g => g.Key)
        .Select(g => $"{g.First().ModeText} {string.Join(" und ", g.Select(x => $"{PlanSlot.Clock(x.Start)} bis {PlanSlot.Clock(x.End)}"))}"));

    /// <summary>Fasst Viertelstunden des Tages zu möglichst wenigen Fenstern zusammen.</summary>
    private static List<PlanSlot> Join(IEnumerable<int> quarters, string mode)
    {
        var list = new List<PlanSlot>();
        foreach (var q in quarters.Distinct().OrderBy(x => x))
            if (list.Count > 0 && list[^1].End == q * 15) list[^1] = list[^1] with { End = (q + 1) * 15 };
            else list.Add(new PlanSlot(q * 15, (q + 1) * 15, mode));
        return list;
    }
}

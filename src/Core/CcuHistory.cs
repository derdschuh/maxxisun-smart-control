using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Ein Datensatz aus <c>/api/history</c>. Leistungen in W, Energien in kWh.</summary>
public sealed record HistoryPoint(
    DateTime Time, double? Grid, double? Output, double? Pv, double? Soc,
    double EnergyOutput, double EnergyPv, double EnergyImport, double EnergyExport,
    double PvSeconds = 0, double? MaxSoc = null, double GridCharge = 0, double EnergyCharge = 0,
    double MeterSeconds = 0)
{
    /// <summary>Hausverbrauch = CCU-Abgabe + Netz (Bezug positiv), ohne den Strom, der gerade aus dem Netz in den Speicher geht.</summary>
    public double? House => Grid is double g && Output is double o ? Math.Max(0, g + Math.Max(0, o) - GridCharge) : null;
    public double EnergyHouse => Math.Max(0, EnergyOutput + EnergyImport - EnergyExport - EnergyCharge);

    /// <summary>
    /// Leistung in W, mit der die CCU aus dem Netz lädt. Entweder meldet sie eine negative Abgabe, oder der Speicher bewegt deutlich
    /// mehr Leistung, als Module und Abgabe erklären. Das Vorzeichen der Speicherleistung im Verlauf ist nicht dokumentiert,
    /// deshalb zählt nur der Betrag: Beim Entladen müsste er als Abgabe wieder auftauchen.
    /// </summary>
    public static double ChargeFromGrid(double? output, double? pv, double? storage)
    {
        if (output is not double o) return 0;
        if (o < -20) return -o;
        double s = Math.Abs(storage ?? 0), p = Math.Max(0, pv ?? 0);
        return s > p + 100 && o < 0.3 * s ? (s - p) / 0.86 : 0;
    }
}

/// <summary>Liest den internen Verlauf der CCU (lokal, ohne Cloud).</summary>
public static class CcuHistory
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    /// <param name="level">seconds, minutes, hours oder days</param>
    public static async Task<List<HistoryPoint>> GetAsync(string host, string level, DateTime from, DateTime to, CancellationToken ct)
    {
        var list = new List<HistoryPoint>();
        // Minutenwerte in 3-Stunden-Stücken holen, damit die CCU keine riesige Antwort bauen muss
        var step = level == "minutes" ? TimeSpan.FromHours(3) : to - from;
        if (step <= TimeSpan.Zero) return list;
        for (var a = from; a < to; a += step)
        {
            var b = a + step < to ? a + step : to;
            var url = $"http://{host.Trim().TrimEnd('/')}/api/history?level={level}&from={Unix(a)}&to={Unix(b)}";
            using var resp = await Http.GetAsync(url, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"CCU antwortete mit HTTP {(int)resp.StatusCode}: {(text.Length > 120 ? text[..120] : text)}");
            list.AddRange(Parse(text));
        }
        return list.GroupBy(p => p.Time).Select(g => g.First()).OrderBy(p => p.Time).ToList();
    }

    /// <summary>
    /// Verlauf mehrerer CCUs: Abgabe und PV werden addiert. Netzbezug und Einspeisung misst der gemeinsame
    /// Smartmeter, deshalb zählen sie nur einmal (von der ersten CCU, die für den Zeitpunkt Daten hat).
    /// </summary>
    public static async Task<List<HistoryPoint>> GetAllAsync(IReadOnlyList<string> hosts, string level, DateTime from, DateTime to, CancellationToken ct)
    {
        var tasks = hosts.Select(h => GetAsync(h, level, from, to, ct)).ToList();
        try { await Task.WhenAll(tasks); }
        catch when (!ct.IsCancellationRequested && tasks.Any(t => t.IsCompletedSuccessfully)) { /* eine CCU fehlt: mit den anderen weiter */ }
        var lists = tasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList();
        if (lists.Count == 1) return lists[0];
        return lists.SelectMany(l => l).GroupBy(p => p.Time).OrderBy(g => g.Key).Select(g =>
        {
            var first = g.First();
            double? Sum(Func<HistoryPoint, double?> f) => g.Any(p => f(p).HasValue) ? g.Sum(p => f(p) ?? 0) : null;
            return first with
            {
                Output = Sum(p => p.Output), Pv = Sum(p => p.Pv), Soc = g.Average(p => p.Soc),
                EnergyOutput = g.Sum(p => p.EnergyOutput), EnergyPv = g.Sum(p => p.EnergyPv),
                GridCharge = g.Sum(p => p.GridCharge), EnergyCharge = g.Sum(p => p.EnergyCharge),
            };
        }).ToList();
    }

    public static List<HistoryPoint> Parse(string json)
    {
        var list = new List<HistoryPoint>();
        if (JsonNode.Parse(json)?["records"] is not JsonArray records) throw new JsonException("Antwort ohne Verlaufsdaten.");
        foreach (var r in records)
        {
            if (r is not JsonObject o || J.Num(o, "ts") is not double ts) continue;
            double? pv = null, soc = null, maxSoc = null, storage = null;
            if (o["batteries"] is JsonArray bats && bats.Count > 0)
            {
                var objs = bats.OfType<JsonObject>().ToList();
                var pvs = objs.Select(b => J.Num(b, "pvInputW")).Where(v => v.HasValue).ToList();
                var socs = objs.Select(b => J.Num(b, "socPercent")).Where(v => v.HasValue).ToList();
                var sts = objs.Select(b => J.Num(b, "storagePowerW")).Where(v => v.HasValue).ToList();
                if (sts.Count > 0) storage = sts.Sum();
                if (pvs.Count > 0) pv = pvs.Sum();
                if (socs.Count > 0) (soc, maxSoc) = (socs.Average(), socs.Max());
            }
            var e = o["energy"] as JsonObject;
            // Beginn des Zeitraums, falls die CCU ihn mitliefert
            if (e is not null && J.Num(e, "from") is double from && Math.Abs(from - ts) <= 172800) ts = from;
            // Nur bis zu einer Stunde: Im Tagesmittel heben sich Laden und Entladen auf
            double seconds = J.Num(e?["import"], "observedSeconds") ?? 0;
            double charge = seconds <= 3700 ? HistoryPoint.ChargeFromGrid(J.Num(o, "inverterOutputW"), pv, storage) : 0;
            list.Add(new HistoryPoint(
                DateTimeOffset.FromUnixTimeSeconds((long)ts).LocalDateTime,
                J.Num(o, "gridW"), J.Num(o, "inverterOutputW"), pv, soc,
                KWh(e, "output"), KWh(e, "pv"), KWh(e, "import"), KWh(e, "export"),
                J.Num(e?["pv"], "observedSeconds") ?? 0, maxSoc, charge, charge * seconds / 3_600_000,
                Math.Max(seconds, J.Num(e?["export"], "observedSeconds") ?? 0)));
        }
        return list;
    }

    private static double KWh(JsonObject? e, string key) => e?[key] is JsonObject x ? (J.Num(x, "milliWh") ?? 0) / 1_000_000 : 0;
    private static long Unix(DateTime local) => new DateTimeOffset(local).ToUnixTimeSeconds();
}

/// <summary>Zeiten ohne Messwerte. <paramref name="First"/>: Beginn der Aufzeichnung, falls sie erst im Zeitraum anfängt.</summary>
public sealed record HistoryGap(double Hours, double Share, DateTime? First)
{
    /// <summary>
    /// Vergleicht die Dauer jedes Zeitraums mit den Sekunden, für die die CCU laut <c>observedSeconds</c> Netzwerte hat.
    /// Zählt nur bis zum letzten Datensatz, der jüngste kann noch unterwegs sein. null = keine Angaben oder keine nennenswerte Lücke.
    /// </summary>
    /// <param name="next">liefert zu einem Zeitpunkt den Beginn des nächsten Zeitraums (Stunde oder Tag, wegen der Zeitumstellung in Ortszeit)</param>
    public static HistoryGap? Find(IReadOnlyList<HistoryPoint> pts, DateTime from, Func<DateTime, DateTime> next)
    {
        if (pts.Count == 0 || pts.All(p => p.MeterSeconds <= 0)) return null;
        var by = pts.ToDictionary(p => p.Time, p => p.MeterSeconds);
        double all = 0, gone = 0;
        for (var t = pts[0].Time; t <= pts[^1].Time; t = next(t))
        {
            double len = (next(t).ToUniversalTime() - t.ToUniversalTime()).TotalSeconds;
            // Angebrochener erster Tag der Aufzeichnung: keine Lücke, davor gab es noch nichts
            if (t == pts[0].Time && t > from) len = Math.Min(len, by[t]);
            all += len;
            gone += Math.Clamp(len - by.GetValueOrDefault(t), 0, len);
        }
        DateTime? first = pts[0].Time > from ? pts[0].Time : null;
        // Mehr als die Hälfte: Dann bedeutet die Angabe vermutlich etwas anderes, lieber nichts behaupten
        bool shown = gone >= 900 && gone / all is >= 0.01 and <= 0.5;
        return shown ? new(gone / 3600, gone / all, first) : first is null ? null : new(0, 0, first);
    }
}

/// <summary>Kleine JSON-Hilfen.</summary>
public static class J
{
    public static double? Num(JsonNode? n, string key)
    {
        if (n is JsonObject o && o[key] is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        }
        return null;
    }

    public static string? Str(JsonNode? n, string key) =>
        n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

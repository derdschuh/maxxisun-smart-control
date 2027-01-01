using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Alles rund um das 15-Minuten-Raster von Börsenpreisen und Zeitplan.</summary>
public static class Quarters
{
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(15);
    public const int PerDay = 96, PerHour = 4;
    /// <summary>
    /// So viele Zeitfenster schreibt das Programm höchstens. Wie viele die CCU annimmt, ist nicht dokumentiert: 10 und 13 wurden
    /// bei einem Nutzer abgelehnt. Lehnt sie einen Plan ab, senkt <see cref="AutoPlan"/> die Grenze bis <see cref="FewestWindows"/>.
    /// </summary>
    public const int DefaultWindows = 8, FewestWindows = 4;
    public static int MaxWindows { get; set; } = DefaultWindows;
    /// <summary>Beim Planen eins weniger: Ein Fenster über Mitternacht muss für die CCU geteilt werden.</summary>
    public static int PlanWindows => MaxWindows - 1;

    /// <summary>Beginn der Viertelstunde, in der <paramref name="t"/> liegt.</summary>
    public static DateTime Floor(DateTime t) => t.Date.AddMinutes(((int)t.TimeOfDay.TotalMinutes) / 15 * 15);

    /// <summary>Bringt Preise auf Viertelstunden. Stundenwerte gelten für alle vier Viertelstunden.</summary>
    public static List<(DateTime Hour, double Cent)> Split(IEnumerable<(DateTime Hour, double Cent)> prices)
    {
        var p = prices.OrderBy(x => x.Hour).ToList();
        // Kleinster Abstand der Reihe: 15 Minuten oder eine Stunde
        bool quarter = p.Zip(p.Skip(1), (a, b) => b.Hour - a.Hour).Any(d => d > TimeSpan.Zero && d <= Length);
        var rows = quarter ? p : p.SelectMany(x => Enumerable.Range(0, PerHour).Select(i => (x.Hour + i * Length, x.Cent)));
        return rows.GroupBy(x => x.Item1).Select(g => (g.Key, g.First().Item2)).ToList();
    }

    /// <summary>Stundenmittel, wieder auf Viertelstunden verteilt: für Tarife, die nach Stunden abrechnen.</summary>
    public static List<(DateTime Hour, double Cent)> Hourly(IEnumerable<(DateTime Hour, double Cent)> prices) =>
        prices.GroupBy(p => p.Hour.Date.AddHours(p.Hour.Hour)).SelectMany(g => { double mean = g.Average(x => x.Cent); return g.Select(x => (x.Hour, mean)); }).ToList();

    /// <summary>SMARD: Wochendateien, die Preise zwischen den beiden Zeitpunkten enthalten können.</summary>
    public static List<long> SmardFiles(string index, DateTime from, DateTime to)
    {
        if (JsonNode.Parse(index)?["timestamps"] is not JsonArray all) throw new JsonException("Unerwartete Antwort von SMARD.");
        long a = new DateTimeOffset(from).ToUnixTimeMilliseconds(), b = new DateTimeOffset(to).ToUnixTimeMilliseconds();
        var t = all.Select(x => x!.GetValue<long>()).OrderBy(x => x).ToList();
        return t.Where((x, i) => x < b && (i + 1 >= t.Count || t[i + 1] > a)).ToList();
    }

    /// <summary>SMARD: <c>series</c> = [Zeit in ms, EUR/MWh oder null]. Noch nicht veröffentlichte Werte sind null.</summary>
    public static List<(DateTime Hour, double Cent)> ParseSmard(string json)
    {
        if (JsonNode.Parse(json)?["series"] is not JsonArray series) throw new JsonException("Unerwartete Antwort von SMARD.");
        var rows = new List<(DateTime, double)>();
        foreach (var p in series.OfType<JsonArray>())
            if (p.Count > 1 && p[0] is JsonValue t && t.TryGetValue<long>(out var ms) && p[1] is JsonValue v && v.TryGetValue<double>(out var eur))
                rows.Add((DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime, eur / 10));
        return rows;
    }

    /// <summary>
    /// Fasst Schnipsel zusammen. Eine einzelne Viertelstunde, die anders ist als ihre beiden gleichen Nachbarn, übernimmt deren Modus;
    /// Ladezeiten bleiben dabei erhalten. Sind es danach noch zu viele Fenster, wird immer der kürzeste Schnipsel geschluckt, bis es passt.
    /// In die CCU kommen höchstens 24 Stunden, deshalb zählen die Fenster in jeweils 24 Stunden und nicht im ganzen Zeitraum.
    /// </summary>
    /// <param name="modes">je Viertelstunde 'C' = laden, 'H' = halten, 'A' = automatisch</param>
    public static void Smooth(char[] modes, int? maxWindows = null)
    {
        int max = Math.Max(1, maxWindows ?? PlanWindows);
        List<(int From, int To)> Runs()
        {
            var r = new List<(int, int)>();
            for (int i = 0, s = 0; i < modes.Length; i++)
                if (i + 1 == modes.Length || modes[i + 1] != modes[i]) { r.Add((s, i + 1)); s = i + 1; }
            return r;
        }
        void Absorb(List<(int From, int To)> r, int k)
        {
            var (from, to) = r[k];
            char left = modes[from - 1], right = modes[to];
            char take = left == right || r[k - 1].To - r[k - 1].From >= r[k + 1].To - r[k + 1].From ? left : right;
            for (int i = from; i < to; i++) modes[i] = take;
        }
        while (true)
        {
            var r = Runs();
            int k = Enumerable.Range(1, Math.Max(0, r.Count - 2)).FirstOrDefault(k => r[k].To - r[k].From == 1 && modes[r[k].From] != 'C' && modes[r[k].From - 1] == modes[r[k].To]);
            if (k == 0) break;
            Absorb(r, k);
        }
        while (true)
        {
            var r = Runs();
            // Beginn eines 24-Stunden-Zeitraums mit zu vielen Fenstern. Der früheste zählt, denn er kommt zuerst in die CCU
            bool Inside((int From, int To) x, int start) => x.To > start && x.From < start + PerDay;
            int full = r.SelectMany(x => new[] { x.From, x.To - 1 }).FirstOrDefault(s => r.Count(x => modes[x.From] != 'A' && Inside(x, s)) > max, -1);
            if (full < 0) break;
            // Ladezeit wiegt schwerer: lieber eine Pause füllen als eine Ladezeit streichen
            int Weight(int k) => (r[k].To - r[k].From) * (modes[r[k].From] == 'C' ? 6 : 1);
            var inner = Enumerable.Range(1, Math.Max(0, r.Count - 2)).Where(k => Inside(r[k], full)).ToList();
            if (inner.Count == 0) break;
            Absorb(r, inner.MinBy(Weight));
        }
    }
}

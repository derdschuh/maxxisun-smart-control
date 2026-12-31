namespace SmartControl;

/// <summary>Gelernte Korrektur. <paramref name="Factor"/> insgesamt, <paramref name="ByHour"/> je Uhrzeit.</summary>
public sealed record Learned(double Factor, double[] ByHour, int Days);

/// <summary>
/// Vergleicht die berechnete Erzeugung mit der gemessenen und leitet daraus eine Korrektur je Uhrzeit ab.
/// So fließen Verschattung und ungenaue Angaben zur Anlage mit ein.
/// </summary>
public static class SolarLearning
{
    public const int MinDays = 5;

    public static Learned? Learn(IEnumerable<SolarHour> model, IEnumerable<HourSum> real)
    {
        var measured = real.ToDictionary(r => r.Hour);
        var a = new double[24];
        var m = new double[24];
        var days = new Dictionary<DateTime, int>();
        foreach (var h in model)
        {
            if (!measured.TryGetValue(h.Hour, out var r)) continue;
            // Lücken in der Messung auslassen, ebenso volle Speicher: dann wird abgeregelt, und der Ertrag sagt nichts aus
            if (r.Sec < 3000 || r.Soc >= 97) continue;
            if (h.Wh <= 1 && r.Pv <= 1) continue;
            a[h.Hour.Hour] += r.Pv;
            m[h.Hour.Hour] += h.Wh;
            days[h.Hour.Date] = days.GetValueOrDefault(h.Hour.Date) + 1;
        }
        int n = days.Count(d => d.Value >= 4);
        double sumA = a.Sum(), sumM = m.Sum();
        if (n < MinDays || sumM < 1000) return null;
        double f = Math.Clamp(sumA / sumM, 0.1, 2);
        // Stunden mit wenig Daten bleiben nahe am Gesamtwert
        double k = 0.5 * sumM / Math.Max(1, m.Count(x => x > 0));
        var by = new double[24];
        for (int i = 0; i < 24; i++) by[i] = Math.Clamp((a[i] + k * f) / (m[i] + k), 0.05, 2.5);
        return new Learned(f, by, n);
    }

    public static List<SolarHour> Apply(IEnumerable<SolarHour> model, Learned? l) =>
        model.Select(h => l is null ? h : h with { Wh = h.Wh * l.ByHour[h.Hour.Hour] }).ToList();
}

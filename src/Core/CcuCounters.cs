using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Zählerstände aller CCUs zusammen, in kWh. null = noch nicht von jeder CCU gemeldet.</summary>
public sealed record CounterSums(double? Pv, double? PvToday, double? Output, double? OutputToday, double? Input, double? InputToday,
    double? Charged, double? Discharged, double? Import, double? ImportToday, double? Export, double? ExportToday, bool? Fault)
{
    /// <summary>Hausverbrauch heute: Abgabe der CCU und Netzbezug, ohne Einspeisung und Netzladen.</summary>
    public double? HouseToday => OutputToday is double o && InputToday is double i && ImportToday is double n && ExportToday is double e ? Math.Max(0, o - i + n - e) : null;
    /// <summary>Anteil des Hausverbrauchs, der heute nicht aus dem Netz kam, in %.</summary>
    public double? SelfSufficiencyToday => HouseToday is double h && h > 0 && ImportToday is double n ? Math.Clamp((h - n) / h * 100, 0, 100) : null;
}

/// <summary>
/// Merkt sich die Zählerstände, die die CCUs selbst per MQTT melden (<c>&lt;Seriennummer&gt;/…/telemetry</c>).
/// Die lokale HTTP-Schnittstelle wird dafür nicht gebraucht. Alle Angaben der CCU sind in Wh.
/// </summary>
public sealed class CcuCounters
{
    /// <summary>So lange muss ein kleinerer Stand anhalten, bis er als neuer Zähler gilt. Nach einem Neustart meldet ein Gerät sonst kurz 0.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(15);

    private sealed class Counter { public double Value; public DateTime? LowerSince; }
    private sealed class Ccu { public readonly Dictionary<string, Counter> Totals = new(); public readonly Dictionary<string, double> Today = new(); public bool? Fault; }
    private readonly Dictionary<string, Ccu> _data = new();

    /// <summary>true, wenn die Nachricht verwertbar war.</summary>
    public bool Take(string serial, string part, JsonNode? n, DateTime now)
    {
        if (n is not JsonObject || part is not ("battery" or "system" or "powermeter")) return false;
        if (!_data.TryGetValue(serial, out var c)) _data[serial] = c = new Ccu();
        void Total(string key, double? wh)
        {
            if (wh is not double v || v < 0) return;
            if (!c.Totals.TryGetValue(key, out var x)) { c.Totals[key] = new Counter { Value = v }; return; }
            if (v < x.Value && now - (x.LowerSince ??= now) < Settle) return;
            (x.Value, x.LowerSince) = (v, null);
        }
        void Day(string key, double? wh) { if (wh is double v && v >= 0) c.Today[key] = v; }
        switch (part)
        {
            case "battery":
                Total("pv", J.Num(n["pvEnergy"], "total")); Day("pv", J.Num(n["pvEnergy"], "today"));
                break;
            case "system":
                Total("output", J.Num(n["totalEnergy"], "delivered")); Day("output", J.Num(n["dailyEnergy"], "delivered"));
                Total("input", J.Num(n["totalEnergy"], "consumed")); Day("input", J.Num(n["dailyEnergy"], "consumed"));
                Total("charged", J.Num(n["batteryEnergy"], "charged")); Total("discharged", J.Num(n["batteryEnergy"], "discharged"));
                var faults = new[] { "inverterFault", "batteryFault", "meterFault" }.Select(k => J.Num(n, k)).Where(v => v.HasValue).ToList();
                c.Fault = faults.Count == 0 ? null : faults.Any(v => v != 0);
                break;
            default:
                Total("import", J.Num(n["totalEnergy"], "consumed")); Day("import", J.Num(n["dailyEnergy"], "consumed"));
                Total("export", J.Num(n["totalEnergy"], "delivered")); Day("export", J.Num(n["dailyEnergy"], "delivered"));
                break;
        }
        return true;
    }

    /// <summary>
    /// Zählt alle CCUs zusammen. Fehlt eine, gibt es keinen Stand: Eine halbe Summe sähe für Home Assistant aus wie ein neuer Zähler.
    /// Netzbezug und Einspeisung misst der gemeinsame Smartmeter, sie zählen nur einmal.
    /// </summary>
    /// <param name="serials">alle bekannten CCUs in fester Reihenfolge</param>
    public CounterSums Sum(IReadOnlyList<string> serials)
    {
        var all = serials.Select(s => _data.GetValueOrDefault(s)).ToList();
        double? Add(Func<Ccu, double?> get) => all.Count == 0 || all.Any(c => c is null || get(c) is null) ? null : all.Sum(c => get(c!)) / 1000;
        double? Total(string key) => Add(c => c.Totals.GetValueOrDefault(key)?.Value);
        double? Day(string key) => Add(c => c.Today.TryGetValue(key, out var v) ? v : null);
        var meter = all.FirstOrDefault(c => c is not null && c.Totals.ContainsKey("import"));
        double? Meter(string key) => meter?.Totals.GetValueOrDefault(key)?.Value / 1000;
        double? MeterDay(string key) => meter is not null && meter.Today.TryGetValue(key, out var v) ? v / 1000 : null;
        return new CounterSums(Total("pv"), Day("pv"), Total("output"), Day("output"), Total("input"), Day("input"), Total("charged"), Total("discharged"),
            Meter("import"), MeterDay("import"), Meter("export"), MeterDay("export"),
            all.Any(c => c?.Fault == true) ? true : all.Any(c => c?.Fault == false) ? false : null);
    }
}

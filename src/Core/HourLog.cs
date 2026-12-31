using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace SmartControl;

/// <summary>Stundenwerte einer CCU, Energien in Wh.</summary>
public sealed class HourRow
{
    public double Pv { get; set; }
    public double Out { get; set; }
    public double Imp { get; set; }
    public double Exp { get; set; }
    public double Soc { get; set; }
    /// <summary>Aus dem Netz in den Speicher geladen; null = vor Version 3.9 gelesen.</summary>
    public double? Chg { get; set; }
    /// <summary>Mittlerer Ladestand aller Speicher dieser CCU.</summary>
    public double? Mean { get; set; }
    /// <summary>Wie viele Sekunden der Stunde die CCU gemessen hat.</summary>
    public double Sec { get; set; }
}

/// <summary>Summe aller CCUs für eine Stunde.</summary>
public sealed record HourSum(DateTime Hour, double Pv, double House, double Soc, double Sec, double Charged = 0, double MeanSoc = 0);

/// <summary>
/// Merkt sich die Stundenwerte aus dem Verlauf der CCUs, damit Solarprognose und Bedarfsrechnung daraus lernen können.
/// Liegt als eigene Datei beim Programm; es wird immer nur nachgelesen, was noch fehlt.
/// </summary>
public static class HourLog
{
    private const int FirstDays = 62, KeepDays = 70;
    private static string FilePath => Path.Combine(AppSettings.DataDir, "SmartControl.stunden.json");
    private static string OldPath => Path.Combine(AppSettings.DataDir, "MaxxisunMqtt.stunden.json");
    private static Dictionary<string, Dictionary<long, HourRow>>? _rows;
    private static DateTime _next = DateTime.MinValue;
    private static string _hosts = "";

    private static Dictionary<string, Dictionary<long, HourRow>> Rows => _rows ??= Read();

    private static Dictionary<string, Dictionary<long, HourRow>> Read()
    {
        try { var path = File.Exists(FilePath) ? FilePath : OldPath; if (File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, Dictionary<long, HourRow>>>(File.ReadAllText(path)) ?? new(); }
        catch { /* defekte Datei: neu sammeln */ }
        return new();
    }

    /// <summary>Liest fehlende Stunden nach, höchstens einmal je Stunde.</summary>
    public static async Task UpdateAsync(IReadOnlyList<CcuEntry> ccus)
    {
        // Ohne bekannte CCU nicht bis zur nächsten Stunde warten, bei einer neuen sofort nachlesen
        var hosts = string.Join(' ', ccus.Where(c => c.Host.Length > 0).Select(c => c.Serial));
        if (hosts.Length == 0 || (DateTime.Now < _next && hosts == _hosts)) return;
        _hosts = hosts;
        _next = DateTime.Now.AddMinutes(20);
        bool ok = true, changed = false;
        var end = DateTime.Today.AddHours(DateTime.Now.Hour);   // nur abgeschlossene Stunden
        foreach (var c in ccus.Where(c => c.Host.Length > 0).ToList())
        {
            if (!Rows.TryGetValue(c.Serial, out var rows)) Rows[c.Serial] = rows = new();
            var from = rows.Count > 0 ? DateTimeOffset.FromUnixTimeSeconds(rows.Keys.Max()).LocalDateTime.AddHours(1) : DateTime.MinValue;
            // Stunden aus älteren Versionen einmal neu lesen, damit das Netzladen herausgerechnet wird
            if (rows.Any(r => r.Value.Chg is null && DateTimeOffset.FromUnixTimeSeconds(r.Key).LocalDateTime >= end.AddDays(-FirstDays))) from = DateTime.MinValue;
            if (from < end.AddDays(-FirstDays)) from = end.AddDays(-FirstDays);
            try
            {
                // In kleinen Stücken, damit die CCU keine riesige Antwort bauen muss
                for (var a = from; a < end; a = a.AddDays(3))
                {
                    var b = a.AddDays(3) < end ? a.AddDays(3) : end;
                    foreach (var p in await CcuHistory.GetAsync(c.Host, "hours", a, b, CancellationToken.None))
                    {
                        if (p.Time >= end) continue;
                        rows[new DateTimeOffset(p.Time).ToUnixTimeSeconds()] = new HourRow
                        {
                            Pv = p.EnergyPv * 1000, Out = p.EnergyOutput * 1000, Imp = p.EnergyImport * 1000, Exp = p.EnergyExport * 1000,
                            Soc = p.MaxSoc ?? p.Soc ?? 0, Mean = p.Soc ?? 0, Sec = p.PvSeconds, Chg = p.EnergyCharge * 1000,
                        };
                        changed = true;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { ok = false; }
            // Was die CCU nicht mehr liefert, bleibt wie es war und wird nicht jede Stunde neu angefragt
            if (ok) foreach (var r in rows.Values) r.Chg ??= 0;
            long old = DateTimeOffset.Now.AddDays(-KeepDays).ToUnixTimeSeconds();
            foreach (var k in rows.Keys.Where(k => k < old).ToList()) rows.Remove(k);
        }
        if (ok) _next = end.AddHours(1).AddMinutes(3);
        if (changed)
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(Rows)); } catch { /* schreibgeschützt: nur im Speicher */ }
    }

    /// <summary>Stunden, zu denen alle CCUs Werte haben. Netzwerte zählen einmal, weil alle am selben Smartmeter hängen.</summary>
    public static List<HourSum> Sums(IReadOnlyList<CcuEntry> ccus) => Combine(ccus.Select(c => Rows.GetValueOrDefault(c.Serial)).ToList());

    public static List<HourSum> Combine(IReadOnlyList<Dictionary<long, HourRow>?> all)
    {
        if (all.Count == 0 || all.Any(r => r is null || r.Count == 0)) return new();
        return all[0]!.Keys.Where(k => all.All(r => r!.ContainsKey(k))).OrderBy(k => k).Select(k =>
        {
            var x = all.Select(r => r![k]).ToList();
            return new HourSum(DateTimeOffset.FromUnixTimeSeconds(k).LocalDateTime, x.Sum(r => r.Pv),
                Math.Max(0, x.Sum(r => r.Out) + x[0].Imp - x[0].Exp - x.Sum(r => r.Chg ?? 0)), x.Max(r => r.Soc), x.Min(r => r.Sec),
                x.Sum(r => r.Chg ?? 0), x.Average(r => r.Mean ?? r.Soc));
        }).ToList();
    }
}

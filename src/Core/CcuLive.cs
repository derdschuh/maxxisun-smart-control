using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>Eine bekannte CCU. Bis zu drei CCUs (eine je Phase) können zusammenarbeiten.</summary>
public sealed class CcuEntry
{
    public string Serial { get; set; } = "";
    public string Host { get; set; } = "";
    /// <summary>Letzter Block der Seriennummer, zum Unterscheiden mehrerer CCUs.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Short => Serial.Contains('-') ? Serial[(Serial.LastIndexOf('-') + 1)..] : Serial;
}

/// <summary>Live-Werte eines Speichers.</summary>
public sealed record BatteryState(string Serial, int Number, string? Id, double Soc, double Pv, double Dc, double RemainWh, double DesignWh, double? Voltage)
{
    /// <summary>Schlüssel für die selbst vergebenen Namen.</summary>
    public string Key => $"{Serial}/{Number}";
    // Gleichstromleistung: negativ = lädt, positiv = entlädt (über MQTT mit chargePowerTotal abgeglichen)
    public double Charge => Math.Max(0, -Dc);
    public double Discharge => Math.Max(0, Dc);
    /// <summary>Was der Speicher samt PV-Eingang ungefähr an die CCU abgibt (ohne Wandlerverluste).</summary>
    public double ToCcu => Math.Max(0, Pv + Dc);
    public string StateText => Charge > 5 ? $"lädt mit {Math.Round(Charge)} W" : Discharge > 5 ? $"entlädt mit {Math.Round(Discharge)} W" : "in Ruhe";

    /// <param name="mqtt">true: Feldnamen aus battery/telemetry, false: aus /api/live</param>
    public static List<BatteryState> Read(string serial, JsonNode node, bool mqtt)
    {
        var list = new List<BatteryState>();
        if (node["batteries"] is not JsonArray arr) return list;
        foreach (var b in arr.OfType<JsonObject>())
        {
            double? volt = J.Num(b, "voltage");
            if (volt > 1000) volt /= 1000;   // je nach Firmware mV statt V
            string? id = J.Num(b, "id")?.ToString("0") ?? J.Str(b, "id");
            list.Add(new BatteryState(serial, list.Count + 1, id, J.Num(b, "soc") ?? 0,
                J.Num(b, mqtt ? "pvPower" : "pv") ?? 0, J.Num(b, mqtt ? "dcPower" : "batteryDcPower") ?? 0,
                J.Num(b, "remainWh") ?? 0, J.Num(b, "designWh") ?? 0, volt));
        }
        return list;
    }
}

/// <summary>Letzter Stand einer CCU, egal ob direkt gelesen oder per MQTT empfangen.</summary>
public sealed class CcuData
{
    public required string Serial;
    public DateTime Seen;
    public double? Output, Grid, House, Temp;
    /// <summary>Abgabe des ganzen Verbunds, falls die CCU sie meldet (ccuIsSystem).</summary>
    public double? SystemOutput;
    /// <summary>Zählerstand Bezug, um gleiche Smartmeter zu erkennen (nur MQTT).</summary>
    public double? MeterCounter;
    public List<BatteryState> Batteries = new();
}

public sealed record Totals(double Pv, double? Output, double? Grid, double? House, IReadOnlyList<BatteryState> Batteries, IReadOnlyList<CcuData> Ccus);

/// <summary>Sammelt die Werte aller CCUs und rechnet sie zusammen.</summary>
public sealed class CcuHub
{
    private readonly Dictionary<string, CcuData> _data = new();
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(45);

    public CcuData For(string serial)
    {
        if (!_data.TryGetValue(serial, out var d)) _data[serial] = d = new CcuData { Serial = serial };
        return d;
    }

    public void Forget(string serial) => _data.Remove(serial);
    public void Clear() => _data.Clear();
    public int FreshCount => _data.Values.Count(d => DateTime.Now - d.Seen < Fresh);

    /// <summary>Antwort von <c>/api/live</c>.</summary>
    public void TakeLive(string serial, JsonObject n)
    {
        var d = For(serial);
        d.Seen = DateTime.Now;
        bool system = n["ccuIsSystem"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        d.SystemOutput = system ? J.Num(n, "ccu") : null;
        d.Output = J.Num(n, "ccuSelf") ?? (system ? null : J.Num(n, "ccu"));
        d.Grid = J.Num(n, "grid");
        d.House = J.Num(n, "house");
        d.Temp = J.Num(n, "temp");
        d.Batteries = BatteryState.Read(serial, n, false);
    }

    /// <summary>Nachricht <c>&lt;serial&gt;/…/telemetry</c>. false, wenn sie nicht von einer CCU stammt.</summary>
    public bool TakeMqtt(string serial, string part, JsonNode n)
    {
        if (part is not ("battery" or "system" or "powermeter")) return false;
        var d = For(serial);
        d.Seen = DateTime.Now;
        switch (part)
        {
            case "battery":
                d.Batteries = BatteryState.Read(serial, n, true);
                if (d.Batteries.Count == 0)   // ohne Einzelwerte: Summen als ein Speicher
                    d.Batteries.Add(new BatteryState(serial, 1, null, J.Num(n, "socTotal") ?? 0, J.Num(n, "pvPowerTotal") ?? 0,
                        (J.Num(n, "dischargePowerTotal") ?? 0) - (J.Num(n, "chargePowerTotal") ?? 0),
                        J.Num(n, "remainWhTotal") ?? 0, J.Num(n, "designWhTotal") ?? 0, null));
                break;
            case "system":
                d.Output = J.Num(n, "power") ?? d.Output;
                d.Temp = J.Num(n, "temperature") ?? d.Temp;
                break;
            default:
                d.Grid = J.Num(n, "power") ?? d.Grid;
                d.MeterCounter = J.Num(n["totalEnergy"], "consumed") ?? d.MeterCounter;
                break;
        }
        return true;
    }

    /// <param name="order">Seriennummern in der Reihenfolge CCU 1, 2, 3</param>
    public Totals Sum(IReadOnlyList<string> order)
    {
        var all = _data.Values.Where(d => d.Seen != default).OrderBy(d => { int i = order.ToList().IndexOf(d.Serial); return i < 0 ? 99 : i; }).ToList();
        var ccus = all.Where(d => DateTime.Now - d.Seen < Fresh).ToList();
        if (ccus.Count == 0) ccus = all;

        // Im Verbund kennt jede CCU die Gesamtwerte. Sonst werden die einzelnen Abgaben addiert.
        var sys = ccus.FirstOrDefault(d => d.SystemOutput.HasValue);
        double? output = sys?.SystemOutput ?? (ccus.Any(d => d.Output.HasValue) ? ccus.Sum(d => d.Output ?? 0) : null);
        double? grid = sys?.Grid ?? SumGrid(ccus);
        double? house = (sys ?? (ccus.Count == 1 ? ccus[0] : null))?.House ?? (output is double o && grid is double g ? Math.Max(0, o + g) : null);

        var bats = new List<BatteryState>();
        foreach (var b in ccus.SelectMany(d => d.Batteries))
        {
            // Speicher-IDs sind im Verbund eindeutig: denselben Speicher nicht doppelt zählen
            if (sys is not null && b.Id is not null && bats.Any(x => x.Id == b.Id)) continue;
            bats.Add(b);
        }
        return new Totals(bats.Sum(b => b.Pv), output, grid, house, bats, ccus);
    }

    /// <summary>Gleicher Zählerstand = derselbe Smartmeter, dann nur einmal zählen.</summary>
    private static double? SumGrid(List<CcuData> ccus)
    {
        var with = ccus.Where(d => d.Grid.HasValue).ToList();
        if (with.Count == 0) return null;
        if (with.Any(d => d.MeterCounter is null)) return with[0].Grid;
        var used = new List<CcuData>();
        foreach (var d in with)
            if (!used.Any(u => Math.Abs(u.MeterCounter!.Value - d.MeterCounter!.Value) <= Math.Max(50, u.MeterCounter.Value * 0.0005))) used.Add(d);
        return used.Sum(d => d.Grid);
    }
}

/// <summary>Fragt alle bekannten CCUs regelmäßig über <c>/api/live</c> ab (lokal, ohne Broker und ohne Konto).</summary>
public sealed class LiveReader
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly HashSet<string> _busy = new();
    private readonly Dictionary<string, (int Fails, DateTime Next)> _fails = new();

    public event Action<string, JsonObject>? Data;
    /// <summary>Eine CCU antwortet seit etwa einer halben Minute nicht mehr, z. B. weil sie eine neue IP hat.</summary>
    public event Action<CcuEntry>? Lost;

    /// <summary>In der Hauptschleife im Takt aufrufen; langsame oder fehlende CCUs bremsen die anderen nicht.</summary>
    public void Tick(IEnumerable<CcuEntry> ccus)
    {
        foreach (var c in ccus.Where(c => c.Host.Length > 0).ToList())
            if (!_busy.Contains(c.Serial) && (!_fails.TryGetValue(c.Serial, out var f) || DateTime.Now >= f.Next)) _ = ReadAsync(c);
    }

    private async Task ReadAsync(CcuEntry c)
    {
        _busy.Add(c.Serial);
        try
        {
            using var resp = await _http.GetAsync($"http://{c.Host}/api/live");
            resp.EnsureSuccessStatusCode();
            if (JsonNode.Parse(await resp.Content.ReadAsStringAsync()) is not JsonObject n || n["batteries"] is null) throw new JsonException();
            _fails.Remove(c.Serial);
            Data?.Invoke(c.Serial, n);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            int n = _fails.TryGetValue(c.Serial, out var f) ? f.Fails + 1 : 1;
            _fails[c.Serial] = (n, DateTime.Now.AddSeconds(n < 5 ? 3 : 15));
            if (n == 6 || n % 40 == 0) Lost?.Invoke(c);
        }
        finally { _busy.Remove(c.Serial); }
    }
}

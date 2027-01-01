using System.IO;
using System.Text.Json;

namespace SmartControl;

/// <summary>Einstellungen als JSON im Datenordner.</summary>
public sealed class AppSettings
{
    /// <summary>Farben der Oberfläche: „dark“, „light“ oder „auto“ (wie das Gerät).</summary>
    public string Theme { get; set; } = "dark";

    // MQTT für Home Assistant. Als Home-Assistant-App kommen die Zugangsdaten vom Supervisor.
    public bool MqttEnabled { get; set; } = true;
    public string MqttHost { get; set; } = "";
    public int MqttPort { get; set; } = 1883;
    public string MqttUser { get; set; } = "";
    public string MqttPass { get; set; } = "";

    /// <summary>Weitere Netze für die CCU-Suche, z. B. „192.168.178“. Nötig, wenn das Programm in einem Container läuft.</summary>
    public string ScanNet { get; set; } = "";

    /// <summary>Bekannte CCUs in der Reihenfolge CCU 1, 2, 3.</summary>
    public List<CcuEntry> Ccus { get; set; } = new();
    /// <summary>Selbst vergebene Namen für die Module je Speicher, z. B. „Carport“. Schlüssel = Seriennummer/Speicher-Nummer.</summary>
    public Dictionary<string, string> PvNames { get; set; } = new();

    /// <summary>Legt eine CCU an oder aktualisiert ihre Adresse. true, wenn sich etwas geändert hat.</summary>
    public bool Remember(string serial, string? host)
    {
        var c = Ccus.FirstOrDefault(x => x.Serial == serial);
        if (c is null) Ccus.Add(new CcuEntry { Serial = serial, Host = host ?? "" });
        else if (!string.IsNullOrEmpty(host) && c.Host != host) c.Host = host;
        else return false;
        Save();
        return true;
    }

    /// <summary>Erzeugung, die die CCU nicht misst (weitere Balkonkraftwerke), in kWh je Monat. Schlüssel „2026-12“.</summary>
    public Dictionary<string, double> OtherKwh { get; set; } = new();

    // Strompreise
    public string PriceZone { get; set; } = "DE-LU";
    public int PriceHours { get; set; } = 0;
    /// <summary>Netzentgelt, Steuern, Umlagen und Aufschlag in ct/kWh brutto; 0 = nur Börsenpreis zeigen.</summary>
    public double PriceExtra { get; set; } = 0;
    /// <summary>true = Zuschläge sind eingetragen, auch wenn es 0 ist. null = Einstellungen vor 3.9.</summary>
    public bool? PriceExtraSet { get; set; }
    /// <summary>Abweichende Zuschläge zu bestimmten Uhrzeiten (zeitvariables Netzentgelt); null = keine.</summary>
    public double? PriceExtraLow { get; set; }
    public int LowFrom { get; set; } = 0;
    public int LowTo { get; set; } = 6;
    public bool PriceVat { get; set; } = true;
    /// <summary>Selbst gewählter Preisabstand zwischen Laden und Nutzen in ct/kWh; null = berechnen.</summary>
    public double? PriceSpread { get; set; }
    public double LossPercent { get; set; } = NeedCosts.DefaultLoss;
    public double WearCent { get; set; } = NeedCosts.DefaultWear;
    public bool PlanHolds { get; set; } = true;
    /// <summary>So viele Zeitfenster hat die CCU zuletzt höchstens angenommen, gilt ab <see cref="WindowsAt"/> eine Woche.</summary>
    public int Windows { get; set; } = Quarters.DefaultWindows;
    public DateTime WindowsAt { get; set; }
    public bool PriceForecast { get; set; } = true;
    public string ForecastUrl { get; set; } = "https://epexpredictor.batzill.com/prices";
    /// <summary>Tarif rechnet nach Stunden ab: Viertelstundenpreise zum Stundenmittel zusammenfassen.</summary>
    public bool PriceHourly { get; set; }
    public string SmardUrl { get; set; } = "https://www.smard.de/app/chart_data";
    public string AwattarUrl { get; set; } = "https://api.awattar.{0}/v1/marketdata";   // {0} = de oder at
    public string PriceApiUrl { get; set; } = "https://api.energy-charts.info/price";

    /// <summary>Die CCU meldet ihre Zählerstände an denselben Broker. Dann bekommt Home Assistant dafür eigene Sensoren.</summary>
    public bool MqttCounters { get; set; }

    // Solarprognose und Wintermodus
    public SolarSetup Solar { get; set; } = new();
    public WinterSettings Winter { get; set; } = new();
    public AutoPlanSettings AutoPlan { get; set; } = new();
    /// <summary>Seriennummer → ob die CCU das Enddatum im Zeitplan beachtet (Ergebnis der Prüfung).</summary>
    public Dictionary<string, bool> EndDateWorks { get; set; } = new();
    public PlanBackup? PlanBackup { get; set; }
    public string SolarUrl { get; set; } = "https://api.open-meteo.com/v1/forecast";
    public string PlaceUrl { get; set; } = "https://nominatim.openstreetmap.org/search";

    /// <summary>Ordner für Einstellungen und Messwerte: beim Programm, in Containern /data.</summary>
    public static string DataDir { get; set; } = Environment.GetEnvironmentVariable("SMARTCONTROL_DATA") is { Length: > 0 } d ? d : AppContext.BaseDirectory;
    private static string FilePath => Path.Combine(DataDir, "SmartControl.settings.json");
    /// <summary>Einstellungen von „Maxxisun MQTT“, werden beim ersten Start übernommen, wenn sie danebenliegen.</summary>
    private static string OldPath => Path.Combine(DataDir, "MaxxisunMqtt.settings.json");
    private static AppSettings? _current;

    /// <summary>Liefert immer dieselbe Instanz.</summary>
    public static AppSettings Load() => _current ??= Read();

    private static AppSettings Read()
    {
        foreach (var path in new[] { FilePath, FilePath + ".bak", OldPath })
        {
            try
            {
                if (!File.Exists(path) || JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) is not { } s) continue;
                if (path == OldPath)
                {
                    // Das alte Programm könnte noch laufen: nur die Angaben übernehmen, nichts selbstständig steuern
                    s.AutoPlan = new();
                    s.Winter.Enabled = false;
                    s.Winter.States.Clear();
                    s.PlanBackup = null;
                }
                return s;
            }
            catch { /* defekte Datei: nächste versuchen */ }
        }
        return new AppSettings();
    }

    /// <summary>Letzter Fehler beim Speichern, damit die Oberfläche ihn zeigen kann.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SaveError { get; private set; }

    public void Save()
    {
        try
        {
            // Erst vollständig schreiben, dann tauschen: Ein Stromausfall hinterlässt so keine halbe Datei
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".bak", true);
            File.Move(tmp, FilePath, true);
            SaveError = null;
        }
        catch (Exception ex) { SaveError = ex.Message; }
    }
}

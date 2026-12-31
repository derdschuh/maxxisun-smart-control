using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>
/// Meldet das Programm per MQTT Discovery bei Home Assistant an: eine Auswahl für die Betriebsart (auch für EOS, evcc oder eigene
/// Automationen), Werte zur Planung und die Messwerte. Zählerstände gibt es, wenn die CCU selbst an denselben Broker meldet.
/// </summary>
public sealed class HomeAssistant
{
    private const string Base = "maxxisun_smart_control";
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Engine _engine;
    private readonly MainLoop _loop;
    private Mqtt? _mqtt;
    private readonly Dictionary<string, string> _sent = new();
    private readonly HashSet<string> _listening = new();
    private readonly CcuCounters _counters = new();

    public string Status { get; private set; } = "aus";
    public bool Connected => _mqtt is not null;
    /// <summary>Läuft das Programm als Home-Assistant-App?</summary>
    public static bool IsApp => Socket is not null || Token is not null;
    /// <summary>Eigener Unix-Socket der App zum Supervisor (ab Supervisor 2026.11), braucht kein Token.</summary>
    private static string? Socket => Environment.GetEnvironmentVariable("SUPERVISOR_SOCKET") is { Length: > 0 } s && File.Exists(s) ? s : null;
    /// <summary>Token für ältere Supervisor-Versionen ohne Socket. Dieser Weg entfällt künftig.</summary>
    public static string? Token => Environment.GetEnvironmentVariable("SUPERVISOR_TOKEN") is { Length: > 0 } t ? t : null;

    public HomeAssistant(Engine engine, MainLoop loop) => (_engine, _loop) = (engine, loop);

    /// <summary>Läuft dauerhaft auf der Hauptschleife und verbindet sich nach Abbrüchen neu.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        int wait = 5;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var (host, port, user, pass) = await BrokerAsync();
                if (host.Length == 0) { Status = IsApp ? "Kein MQTT-Broker in Home Assistant gefunden" : "aus"; await Pause(30, stop); continue; }
                Status = "verbindet …";
                await using var m = await Mqtt.ConnectAsync(host, port, user, pass, $"{Base}_{Environment.MachineName}", $"{Base}/status", "offline");
                m.Message += (topic, text) => _loop.Post(async _ => await OnMessageAsync(topic, text), null);
                _sent.Clear();
                _listening.Clear();
                _mqtt = m;
                await m.SubscribeAsync($"{Base}/betriebsart/set");
                await m.SubscribeAsync("homeassistant/status");
                await ListenAsync(m);
                await AnnounceAsync();
                Status = $"verbunden mit {host}";
                _engine.Log($"MQTT: {Status}");
                wait = 5;
                while (!stop.IsCancellationRequested && !m.Closed.IsCompleted && Wanted(host))
                {
                    await ListenAsync(m);
                    await PublishAsync();
                    await Task.WhenAny(m.Closed, Task.Delay(5000, stop));
                }
                if (!m.Closed.IsCompleted) await m.PublishAsync($"{Base}/status", "offline");
                Status = "getrennt";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or HttpRequestException or JsonException or ObjectDisposedException)
            {
                var text = "nicht verbunden: " + ex.Message;
                if (Status != text && !Status.StartsWith("nicht")) _engine.Log("MQTT " + text);
                Status = text;
                wait = Math.Min(wait * 2, 300);
            }
            finally { _mqtt = null; }
            await Pause(wait, stop);
        }
    }

    private bool Wanted(string host) => _settings.MqttEnabled && (_settings.MqttHost.Length == 0 || _settings.MqttHost == host);

    private async Task Pause(int seconds, CancellationToken stop)
    {
        var key = (_settings.MqttEnabled, _settings.MqttHost, _settings.MqttPort, _settings.MqttUser, _settings.MqttPass);
        for (int i = 0; i < seconds && !stop.IsCancellationRequested; i++)
        {
            try { await Task.Delay(1000, stop); } catch (OperationCanceledException) { return; }
            if (key != (_settings.MqttEnabled, _settings.MqttHost, _settings.MqttPort, _settings.MqttUser, _settings.MqttPass)) return;
        }
    }

    /// <summary>Eigene Angaben gehen vor, sonst der Broker, den Home Assistant bereitstellt.</summary>
    private async Task<(string Host, int Port, string User, string Pass)> BrokerAsync()
    {
        if (!_settings.MqttEnabled) return ("", 0, "", "");
        if (_settings.MqttHost.Length > 0) return (_settings.MqttHost, _settings.MqttPort, _settings.MqttUser, _settings.MqttPass);
        if (await SupervisorAsync("services/mqtt") is not JsonObject d || J.Str(d, "host") is not { Length: > 0 } host) return ("", 0, "", "");
        return (host, (int)(J.Num(d, "port") ?? 1883), J.Str(d, "username") ?? "", J.Str(d, "password") ?? "");
    }

    /// <summary>Abfrage beim Supervisor; null außerhalb von Home Assistant oder wenn er nichts liefert.</summary>
    public static async Task<JsonObject?> SupervisorAsync(string path)
    {
        if (!IsApp) return null;
        try
        {
            using var handler = new SocketsHttpHandler { UseProxy = false };
            if (Socket is { } file)
                handler.ConnectCallback = async (_, ct) =>
                {
                    var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                    try { await s.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(file), ct); return new System.Net.Sockets.NetworkStream(s, true); }
                    catch { s.Dispose(); throw; }
                };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            if (Socket is null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var r = await http.GetAsync($"{Environment.GetEnvironmentVariable("SUPERVISOR_URL") ?? "http://supervisor"}/{path}");
            return r.IsSuccessStatusCode ? JsonNode.Parse(await r.Content.ReadAsStringAsync())?["data"] as JsonObject : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    /// <summary>Netze, in denen Home Assistant selbst hängt: Dort wird nach CCUs gesucht.</summary>
    public static async Task<List<string>> NetsAsync()
    {
        var list = new List<string>();
        if (await SupervisorAsync("network/info") is { } n && n["interfaces"] is JsonArray all)
            foreach (var i in all)
                foreach (var a in i?["ipv4"]?["address"] as JsonArray ?? new())
                    if (a is JsonValue v && v.TryGetValue<string>(out var ip)) list.Add(ip.Split('/')[0]);
        return list;
    }

    /// <summary>Die eigenen Meldungen der bekannten CCUs mitlesen, dort stehen die Zählerstände.</summary>
    private async Task ListenAsync(Mqtt m)
    {
        foreach (var c in _settings.Ccus.Where(c => c.Serial.Length > 0 && c.Serial.IndexOfAny(new[] { '+', '#', '/' }) < 0).ToList())
            if (_listening.Add(c.Serial)) await m.SubscribeAsync($"{c.Serial}/+/telemetry");
    }

    private async Task OnTelemetryAsync(string serial, string part, string text)
    {
        try
        {
            if (_settings.Ccus.All(c => c.Serial != serial) || !_counters.Take(serial, part, JsonNode.Parse(text), DateTime.Now) || _settings.MqttCounters) return;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return; }
        // Erst jetzt ist sicher, dass die Zähler ankommen: Sensoren nachmelden
        _settings.MqttCounters = true;
        _settings.Save();
        _engine.Log("MQTT: Die CCU meldet Zählerstände, Home Assistant bekommt dafür Sensoren.");
        await AnnounceAsync();
    }

    private async Task OnMessageAsync(string topic, string text)
    {
        if (topic.Split('/') is [var serial, var part, "telemetry"]) { await OnTelemetryAsync(serial, part, text); return; }
        if (topic != $"{Base}/betriebsart/set" && topic != "homeassistant/status") return;
        if (topic == "homeassistant/status") { if (text == "online") { _sent.Clear(); await AnnounceAsync(); await PublishAsync(); } return; }
        var mode = Engine.Modes.FirstOrDefault(m => m.Value == text).Key;
        if (mode is null) { _engine.Log($"MQTT: unbekannte Betriebsart „{(text.Length > 40 ? text[..40] : text)}“"); return; }
        _engine.Log($"Home Assistant: Betriebsart „{text}“");
        await _engine.SetModeAsync(mode);
        await PublishAsync();
    }

    private Task AnnounceAsync()
    {
        JsonObject Sensor(string id, string name, string? unit = null, string? cls = null, string? icon = null)
        {
            var o = new JsonObject { ["p"] = "sensor", ["unique_id"] = $"{Base}_{id}", ["name"] = name, ["state_topic"] = $"{Base}/{id}" };
            if (unit is not null) { o["unit_of_measurement"] = unit; o["state_class"] = "measurement"; }
            if (cls is not null) o["device_class"] = cls;
            if (icon is not null) o["icon"] = icon;
            return o;
        }
        var price = Sensor("strompreis", "Strompreis", "ct/kWh", null, "mdi:currency-eur");
        price["suggested_display_precision"] = 1;
        var next = Sensor("naechstes_laden", "Nächstes Netzladen", null, "timestamp", "mdi:battery-clock");
        var plan = Sensor("plan", "Plan", null, null, "mdi:calendar-clock");
        var stored = Sensor("speicherinhalt", "Speicherinhalt", "kWh", "energy_storage", null);
        stored["suggested_display_precision"] = 1;
        var until = Sensor("reicht_bis", "Speicher reicht bis", null, "timestamp", "mdi:battery-arrow-down");
        JsonObject Value(string id, string name, string unit, string cls, int digits, string state = "measurement")
        {
            var o = Sensor(id, name, unit, cls);
            o["state_class"] = state;
            o["suggested_display_precision"] = digits;
            return o;
        }
        JsonObject Binary(string id, string name, string cls) => new()
        {
            ["p"] = "binary_sensor", ["unique_id"] = $"{Base}_{id}", ["name"] = name, ["state_topic"] = $"{Base}/{id}", ["device_class"] = cls, ["entity_category"] = "diagnostic",
        };
        var body = new JsonObject
        {
            ["dev"] = new JsonObject { ["ids"] = Base, ["name"] = "Maxxisun Smart Control", ["mf"] = "Community-Projekt", ["sw"] = Engine.Version },
            ["o"] = new JsonObject { ["name"] = "Maxxisun Smart Control", ["sw"] = Engine.Version },
            ["availability_topic"] = $"{Base}/status",
            ["cmps"] = new JsonObject
            {
                ["betriebsart"] = new JsonObject
                {
                    ["p"] = "select", ["unique_id"] = $"{Base}_betriebsart", ["name"] = "Betriebsart", ["icon"] = "mdi:battery-sync",
                    ["state_topic"] = $"{Base}/betriebsart", ["command_topic"] = $"{Base}/betriebsart/set",
                    ["options"] = new JsonArray(Engine.Modes.Values.Select(v => (JsonNode)v).ToArray()),
                },
                ["strompreis"] = price, ["plan"] = plan, ["naechstes_laden"] = next, ["speicherinhalt"] = stored, ["reicht_bis"] = until,
            },
        };
        var all = body["cmps"]!.AsObject();
        all["pv_leistung"] = Value("pv_leistung", "PV-Leistung", "W", "power", 0);
        all["hausverbrauch"] = Value("hausverbrauch", "Hausverbrauch", "W", "power", 0);
        all["netzleistung"] = Value("netzleistung", "Netzleistung", "W", "power", 0);   // Bezug positiv, Einspeisung negativ
        all["abgabe"] = Value("abgabe", "CCU-Leistung", "W", "power", 0);
        all["ladestand"] = Value("ladestand", "Ladestand", "%", "battery", 0);
        all["ladeleistung"] = Value("ladeleistung", "Ladeleistung", "W", "power", 0);
        all["entladeleistung"] = Value("entladeleistung", "Entladeleistung", "W", "power", 0);
        all["temperatur"] = Value("temperatur", "Temperatur", "°C", "temperature", 0);
        all["kapazitaet"] = Value("kapazitaet", "Speichergröße", "kWh", "energy_storage", 2);
        all["mindest_ladestand"] = Sensor("mindest_ladestand", "Mindest-Ladestand", "%", null, "mdi:battery-arrow-down-outline");
        all["max_ladestand"] = Sensor("max_ladestand", "Maximaler Ladestand", "%", null, "mdi:battery-arrow-up-outline");
        all["ccu_verbunden"] = Binary("ccu_verbunden", "CCU verbunden", "connectivity");
        if (_settings.MqttCounters)
        {
            void Energy(string id, string name) => all[id] = Value(id, name, "kWh", "energy", 2, "total_increasing");
            Energy("pv_ertrag_gesamt", "PV-Ertrag gesamt"); Energy("pv_ertrag_heute", "PV-Ertrag heute");
            Energy("abgabe_gesamt", "CCU-Abgabe gesamt"); Energy("abgabe_heute", "CCU-Abgabe heute");
            Energy("aufnahme_gesamt", "CCU-Aufnahme gesamt"); Energy("aufnahme_heute", "CCU-Aufnahme heute");
            Energy("geladen_gesamt", "Speicher geladen gesamt"); Energy("entladen_gesamt", "Speicher entladen gesamt");
            Energy("netzbezug_gesamt", "Netzbezug gesamt"); Energy("netzbezug_heute", "Netzbezug heute");
            Energy("einspeisung_gesamt", "Netzeinspeisung gesamt"); Energy("einspeisung_heute", "Netzeinspeisung heute");
            Energy("hausverbrauch_heute", "Hausverbrauch heute");
            all["autarkie_heute"] = Sensor("autarkie_heute", "Autarkie heute", "%", null, "mdi:home-percent");
            all["autarkie_heute"]!["suggested_display_precision"] = 0;
            all["stoerung"] = Binary("stoerung", "Störung", "problem");
        }
        return _mqtt is null ? Task.CompletedTask : Both();
        async Task Both()
        {
            await _mqtt!.PublishAsync($"homeassistant/device/{Base}/config", body.ToJsonString());
            await _mqtt.PublishAsync($"{Base}/status", "online");
        }
    }

    private async Task PublishAsync()
    {
        // „None“ setzt in Home Assistant den Zustand auf unbekannt
        static string Time(DateTime? t) => t is DateTime d ? new DateTimeOffset(d).ToString("yyyy-MM-dd'T'HH:mm:sszzz") : "None";
        static string Number(double? v) => v is double d ? d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "None";
        var s = _engine.ForHomeAssistant();
        await Send("betriebsart", Engine.Modes[s.Mode]);
        await Send("strompreis", Number(s.Price));
        await Send("plan", s.Plan.Length > 250 ? s.Plan[..249] + "…" : s.Plan);
        await Send("naechstes_laden", Time(s.NextCharge));
        await Send("speicherinhalt", Number(s.StoredKwh));
        await Send("reicht_bis", Time(s.LastsUntil));

        static string Whole(double? v) => Number(v is double d ? Math.Round(d) : null);
        static string OnOff(bool? v) => v is bool b ? b ? "ON" : "OFF" : "None";
        var l = _engine.LiveForHomeAssistant();
        await Send("ccu_verbunden", OnOff(l.Online));
        await Send("pv_leistung", Whole(l.Pv));
        await Send("hausverbrauch", Whole(l.House));
        await Send("netzleistung", Whole(l.Grid));
        await Send("abgabe", Whole(l.Output));
        await Send("ladestand", Number(l.Soc is double soc ? Math.Round(soc, 1) : null));
        await Send("ladeleistung", Whole(l.Charge));
        await Send("entladeleistung", Whole(l.Discharge));
        await Send("temperatur", Whole(l.Temp));
        await Send("kapazitaet", Number(l.CapacityKwh));
        await Send("mindest_ladestand", Whole(l.MinSoc));
        await Send("max_ladestand", Whole(l.MaxSoc));

        if (!_settings.MqttCounters) return;
        var c = _counters.Sum(_settings.Ccus.Select(x => x.Serial).ToList());
        // Unbekannte Stände nicht melden: Der letzte Wert in Home Assistant bleibt richtig, bis neue kommen
        async Task Count(string id, double? v) { if (v is not null) await Send(id, Number(v)); }
        await Count("pv_ertrag_gesamt", c.Pv); await Count("pv_ertrag_heute", c.PvToday);
        await Count("abgabe_gesamt", c.Output); await Count("abgabe_heute", c.OutputToday);
        await Count("aufnahme_gesamt", c.Input); await Count("aufnahme_heute", c.InputToday);
        await Count("geladen_gesamt", c.Charged); await Count("entladen_gesamt", c.Discharged);
        await Count("netzbezug_gesamt", c.Import); await Count("netzbezug_heute", c.ImportToday);
        await Count("einspeisung_gesamt", c.Export); await Count("einspeisung_heute", c.ExportToday);
        await Count("hausverbrauch_heute", c.HouseToday);
        await Count("autarkie_heute", c.SelfSufficiencyToday is double a ? Math.Round(a, 1) : null);
        if (c.Fault is not null) await Send("stoerung", OnOff(c.Fault));
    }

    private async Task Send(string id, string value)
    {
        if (_mqtt is null || _sent.GetValueOrDefault(id) == value) return;
        await _mqtt.PublishAsync($"{Base}/{id}", value);
        _sent[id] = value;
    }
}

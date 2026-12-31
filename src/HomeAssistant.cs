using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>
/// Meldet das Programm per MQTT Discovery bei Home Assistant an: eine Auswahl für die Betriebsart (auch für EOS, evcc oder eigene
/// Automationen) und ein paar Werte zur Planung. Die Messwerte der CCU liefert deren eigene MQTT-Anbindung.
/// </summary>
public sealed class HomeAssistant
{
    private const string Base = "maxxisun_smart_control";
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Engine _engine;
    private readonly MainLoop _loop;
    private Mqtt? _mqtt;
    private readonly Dictionary<string, string> _sent = new();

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
                _mqtt = m;
                await m.SubscribeAsync($"{Base}/betriebsart/set");
                await m.SubscribeAsync("homeassistant/status");
                await AnnounceAsync();
                Status = $"verbunden mit {host}";
                _engine.Log($"MQTT: {Status}");
                wait = 5;
                while (!stop.IsCancellationRequested && !m.Closed.IsCompleted && Wanted(host))
                {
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

    private async Task OnMessageAsync(string topic, string text)
    {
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
    }

    private async Task Send(string id, string value)
    {
        if (_mqtt is null || _sent.GetValueOrDefault(id) == value) return;
        await _mqtt.PublishAsync($"{Base}/{id}", value);
        _sent[id] = value;
    }
}

using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SmartControl;

/// <summary>
/// Lokale HTTP-Schnittstelle der Maxxicharge CCU V2+ (kein Maxxisun-Server nötig).
/// Liest <c>http://&lt;ip&gt;/api/info</c> und hilft beim lokalen MQTT-Broker-Eintrag
/// unter <c>http://&lt;ip&gt;/integrations/mqtt</c>.
/// </summary>
public static class CcuHttp
{
    /// <summary>Geräteinfo aus /api/info.</summary>
    public sealed record CcuInfo(
        string Serial,
        string Version,
        string DeviceModel,
        string Ip,
        bool OfflineMode,
        bool OfflineUnlocked,
        string MqttConfigPath)
    {
        /// <summary>true, wenn die Firmware die lokale MQTT-Konfig unterstützt.</summary>
        public bool SupportsMqtt => MqttConfigPath == "/integrations/mqtt";
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Fragt /api/info ab. Gibt null zurück, wenn unter <paramref name="host"/> keine CCU antwortet.</summary>
    public static async Task<CcuInfo?> GetInfoAsync(string host, CancellationToken ct = default)
    {
        host = host.Trim().TrimEnd('/');
        if (host.Length == 0) return null;

        try
        {
            using var resp = await Http.GetAsync($"http://{host}/api/info", ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            var n = JsonNode.Parse(json);
            if (n is null) return null;

            var serial = Str(n, "serial");
            if (string.IsNullOrEmpty(serial)) return null; // keine CCU

            return new CcuInfo(
                Serial: serial,
                Version: Str(n, "version") ?? "",
                DeviceModel: Str(n, "deviceModel") ?? "",
                Ip: Str(n, "ip") ?? host,
                OfflineMode: Bool(n, "offlineMode"),
                OfflineUnlocked: Bool(n, "offlineUnlocked"),
                MqttConfigPath: Str(n, "mqttConfigPath") ?? "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Liest die Betriebseinstellungen der CCU (<c>GET /api/settings</c>).
    /// Enthält u. a. <c>serial</c> und die Gerätefelder <c>offGridMode</c> (USV),
    /// <c>inverterOutputMax</c> (max. Ausgangsleistung), <c>batterySocMin</c> (Entladelimit),
    /// <c>batterySocMax</c> (Überschuss-Einspeisung ab). Gibt null zurück, wenn keine CCU antwortet.
    /// </summary>
    public static async Task<JsonObject?> GetSettingsAsync(string host, CancellationToken ct = default)
    {
        host = host.Trim().TrimEnd('/');
        if (host.Length == 0) return null;
        try
        {
            using var resp = await Http.GetAsync($"http://{host}/api/settings", ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Momentanwerte (<c>GET /api/live</c>), null bei Fehlern.</summary>
    public static async Task<JsonObject?> GetLiveAsync(string host)
    {
        try
        {
            using var resp = await Http.GetAsync($"http://{host}/api/live");
            return resp.IsSuccessStatusCode ? JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    /// <summary>
    /// Schreibt geänderte Einstellungen in die CCU (<c>PATCH /api/settings</c>).
    /// <paramref name="changes"/> enthält nur die geänderten Gerätefelder; die Seriennummer
    /// wird automatisch ergänzt. Gibt (true, Meldung) bei Erfolg zurück.
    /// </summary>
    public static async Task<(bool Ok, string Message)> PatchSettingsAsync(string host, string serial, JsonObject changes, CancellationToken ct = default)
    {
        host = host.Trim().TrimEnd('/');
        if (host.Length == 0) return (false, "Keine CCU-Adresse.");
        if (string.IsNullOrWhiteSpace(serial)) return (false, "Seriennummer unbekannt – erst „Verbinden & lesen“.");

        var body = new JsonObject();
        foreach (var kv in changes) body[kv.Key] = kv.Value?.DeepClone();
        body["serial"] = serial;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Patch, $"http://{host}/api/settings")
            {
                Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json")
            };
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var why = System.Text.RegularExpressions.Regex.Replace(await resp.Content.ReadAsStringAsync(ct), @"\s+", " ").Trim();
                return (false, $"CCU antwortete mit HTTP {(int)resp.StatusCode}" + (why.Length == 0 ? "." : $": {(why.Length > 150 ? why[..150] + " …" : why)}"));
            }

            // Antwort sollte die gleiche Seriennummer zurückgeben (Schutz vor falschem Gerät)
            var txt = await resp.Content.ReadAsStringAsync(ct);
            var ser = JsonNode.Parse(txt) is JsonObject o && o["serial"] is JsonValue sv && sv.TryGetValue<string>(out var rs) ? rs : null;
            if (ser != null && !string.Equals(ser, serial, StringComparison.OrdinalIgnoreCase))
                return (false, "Antwort kam von einem anderen Gerät – nichts übernommen.");

            return (true, "Einstellungen übernommen.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (false, "CCU nicht erreichbar: " + ex.Message);
        }
    }

    /// <summary>Modell-Feld (GET/PATCH) → kanonischer Name in <c>settingsEdits</c>.</summary>
    private static readonly Dictionary<string, string> Canon = new()
    {
        ["upsMode"] = "offGridMode",
        ["inverterOutputMaxW"] = "inverterOutputMax",
        ["inverterInputMaxW"] = "inverterInputMax",
        ["offlinePowerOutput"] = "inverterOutputFallback",
        ["limitBatteryCharge"] = "batterySocMax",
        ["limitBatteryDischarge"] = "batterySocMin",
        ["chargePlan"] = "chargePlan",
        ["chargingPlans"] = "userChargingPlan",
    };

    /// <summary>
    /// Ergänzt den Konflikt-Schutz der CCU: je geändertem Feld neue id, base = bisherige id, t = jetzt (ms).
    /// Ohne diesen Block lehnt die CCU das Schreiben mit HTTP 400 ab.
    /// </summary>
    public static void AddEditTokens(JsonObject changes, JsonObject currentSettings)
    {
        var known = currentSettings["settingsEdits"] as JsonObject;
        var edits = new JsonObject();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var key in changes.Select(c => c.Key).ToList())
        {
            if (!Canon.TryGetValue(key, out var canon)) continue;
            string baseId = Str(known?[canon] ?? new JsonObject(), "id") ?? "0000000000000000";
            string id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            edits[canon] = new JsonObject { ["id"] = id, ["base"] = baseId, ["t"] = now };
        }
        if (edits.Count > 0) changes["_settingsEdits"] = edits;
    }

    /// <summary>
    /// Durchsucht die lokalen /24-Netze nach allen CCUs (Hosts, die unter /api/info eine Seriennummer liefern).
    /// </summary>
    public static async Task<List<CcuInfo>> ScanAllAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
        var found = new List<CcuInfo>();
        foreach (var baseIp in Subnets())
        {
            log?.Invoke($"Suche CCUs im Netz {baseIp}.0/24 …");
            using var sem = new SemaphoreSlim(40);
            var results = await Task.WhenAll(Enumerable.Range(1, 254).Select(i => ProbeAsync(http, sem, $"{baseIp}.{i}", ct)));
            // eine CCU kann per LAN und WLAN gleichzeitig antworten: je Seriennummer nur ein Treffer
            foreach (var r in results)
                if (r is not null && !found.Any(f => f.Serial == r.Serial)) found.Add(r);
        }
        return found.OrderBy(f => f.Serial, StringComparer.Ordinal).ToList();
    }

    /// <summary>Sucht eine CCU, mit <paramref name="expectedSerial"/> gezielt diese.</summary>
    public static async Task<CcuInfo?> ScanForCcuAsync(string? expectedSerial, Action<string>? log = null, CancellationToken ct = default) =>
        (await ScanAllAsync(log, ct)).FirstOrDefault(r => expectedSerial is null || string.Equals(r.Serial, expectedSerial, StringComparison.OrdinalIgnoreCase));

    private static async Task<CcuInfo?> ProbeAsync(HttpClient http, SemaphoreSlim sem, string ip, CancellationToken ct)
    {
        await sem.WaitAsync(ct);
        try
        {
            using var resp = await http.GetAsync($"http://{ip}/api/info", HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var n = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (n is null) return null;
            var serial = Str(n, "serial");
            if (string.IsNullOrEmpty(serial)) return null;
            return new CcuInfo(serial, Str(n, "version") ?? "", Str(n, "deviceModel") ?? "",
                Str(n, "ip") ?? ip, Bool(n, "offlineMode"), Bool(n, "offlineUnlocked"), Str(n, "mqttConfigPath") ?? "");
        }
        catch { return null; }
        finally { sem.Release(); }
    }

    /// <summary>Netze von außen, z. B. vom Supervisor oder aus den Einstellungen („192.168.178“).</summary>
    public static List<string> ExtraNets { get; } = new();
    /// <summary>In einem Container ist das eigene Netz nur das von Docker, dort kann keine CCU sein.</summary>
    public static bool InContainer { get; set; }

    private static List<string> Subnets()
    {
        var list = new List<string>();
        foreach (var n in AppSettings.Load().ScanNet.Split(',', ';', ' ').Concat(ExtraNets).Concat(InContainer ? Array.Empty<string>() : LocalV4Subnets()))
        {
            var p = n.Trim().Split('.');
            if (p.Length >= 3 && p.Take(3).All(x => byte.TryParse(x, out _)) && string.Join('.', p.Take(3)) is var net && !list.Contains(net)) list.Add(net);
        }
        // Nichts bekannt: die üblichen Netze der Router versuchen (FRITZ!Box, Speedport, Telekom, TP-Link)
        return list.Count > 0 ? list : new() { "192.168.178", "192.168.2", "192.168.1", "192.168.0" };
    }

    private static IEnumerable<string> LocalV4Subnets()
    {
        var seen = new HashSet<string>();
        System.Net.NetworkInformation.NetworkInterface[] all;
        try { all = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces(); }
        catch (System.Net.NetworkInformation.NetworkInformationException) { yield break; }
        foreach (var ni in all)
        {
            if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                bool priv = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                if (!priv) continue;
                var prefix = $"{b[0]}.{b[1]}.{b[2]}";
                if (seen.Add(prefix)) yield return prefix;
            }
        }
    }

    private static string? Str(JsonNode n, string key) =>
        n[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonNode n, string key) =>
        n[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

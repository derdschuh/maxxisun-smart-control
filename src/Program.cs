using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SmartControl;

// Drei Arten zu laufen, ein Programm:
//  - Home-Assistant-App: hinter dem Ingress von Home Assistant, der die Anmeldung übernimmt
//  - Docker (NAS, Raspberry Pi): eigene Adresse, nur mit Passwort
//  - Windows (oder Linux) am Schreibtisch: nur vom eigenen Rechner erreichbar, öffnet den Browser
var data = Environment.GetEnvironmentVariable("SMARTCONTROL_DATA");
var password = Environment.GetEnvironmentVariable("SMARTCONTROL_PASSWORT") ?? "";
bool addon = HomeAssistant.IsApp, container = data is { Length: > 0 }, desktop = !addon && !container;
int port = int.TryParse(Environment.GetEnvironmentVariable("SMARTCONTROL_PORT"), out var pp) ? pp : desktop ? 8377 : 8099;

if (container && !addon && password.Length < 8)
{
    Console.Error.WriteLine("Bitte in SMARTCONTROL_PASSWORT ein Passwort mit mindestens 8 Zeichen setzen. Ohne könnte jeder im Netz deinen Speicher steuern.");
    return 1;
}
if (container) AppSettings.DataDir = data!;
CcuHttp.InContainer = container;

var url = $"http://localhost:{port}/";
// Läuft schon: nur das Fenster öffnen. Eine ältere Version wird beendet und abgelöst.
if (desktop && await RunningAsync(url) && !await ReplaceOldAsync(url)) { OpenBrowser(url); return 0; }

MainLoop loop = null!;
Engine engine = null!;
loop = new MainLoop(ex => engine?.Log("Fehler: " + ex.Message));
engine = await loop.Run(() => new Engine());
var ha = await loop.Run(() => new HomeAssistant(engine, loop));

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k =>
{
    if (desktop) k.ListenLocalhost(port); else k.ListenAnyIP(port);
    k.Limits.MaxRequestBodySize = 200_000;
    k.AddServerHeader = false;
});
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(3));
var app = builder.Build();

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors " + (addon ? "'self'" : "'none'");
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
    // Als App nur Anfragen vom Ingress annehmen, sonst käme man aus anderen Containern ohne Anmeldung heran
    if (addon && ip is not null && !IPAddress.IsLoopback(ip) && ip.ToString() != "172.30.32.2") { ctx.Response.StatusCode = 403; return; }
    // Fremde Webseiten dürfen nicht über einen umgebogenen Namen auf das Programm zugreifen
    if (desktop && ctx.Request.Host.Host is not ("localhost" or "127.0.0.1" or "[::1]")) { ctx.Response.StatusCode = 403; return; }
    if (!addon && !desktop && !Allowed(ctx.Request.Headers.Authorization.ToString()))
    {
        await Task.Delay(400);
        h.WWWAuthenticate = "Basic realm=\"Maxxisun Smart Control\", charset=\"UTF-8\"";
        ctx.Response.StatusCode = 401;
        return;
    }
    // Schreiben nur aus der eigenen Oberfläche: Den Kopf kann eine fremde Seite nicht mitschicken
    if (!HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Headers["X-Smart-Control"] != "1") { ctx.Response.StatusCode = 403; return; }
    await next();
});

bool Allowed(string header)
{
    if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
    try
    {
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
        var given = text[(text.IndexOf(':') + 1)..];
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(password)));
    }
    catch (FormatException) { return false; }
}

// Alles läuft auf der Hauptschleife. Meldungen für den Nutzer kommen als 400 mit Text zurück.
async Task<IResult> Do(Func<Task<object?>> work)
{
    try { return Results.Json(await loop.Run(work) ?? new { ok = true }); }
    catch (UserError ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
    catch (Exception ex) { loop.Post(_ => engine.Log("Fehler: " + ex.Message), null); return Results.Json(new { error = "Das hat nicht geklappt: " + ex.Message }, statusCode: 500); }
}
Task<IResult> Get(Func<object> work) => Do(() => Task.FromResult<object?>(work()));
async Task<JsonObject> Body(HttpRequest r)
{
    try { return await JsonNode.ParseAsync(r.Body) as JsonObject ?? new(); }
    catch (System.Text.Json.JsonException) { return new(); }
}
static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

app.MapGet("/api/ping", () => "Maxxisun Smart Control");
app.MapGet("/api/state", () => Get(() => new { engine = engine.State(ha.Status), desktop, addon, theme = engine.Settings.Theme }));
app.MapGet("/api/prices", () => Get(() => engine.Prices.View()));
app.MapPost("/api/prices/reload", () => Do(async () => { await engine.Prices.LoadAsync(true); return null; }));
app.MapGet("/api/settings", () => Get(engine.SettingsView));
app.MapPost("/api/settings", async (HttpRequest r) => { var b = await Body(r); return await Do(async () => { await engine.SaveSettingsAsync(b); return engine.SettingsView(); }); });
app.MapPost("/api/mode", async (HttpRequest r) => { var b = await Body(r); return await Do(async () => { await engine.SetModeAsync(J.Str(b, "mode") ?? ""); return null; }); });
app.MapGet("/api/history", (string? range) => Do(async () => await engine.HistoryAsync(range ?? "today")));
app.MapPost("/api/history/other", async (HttpRequest r) => { var b = await Body(r); return await Do(async () =>
{
    var v = J.Num(b, "kwh");
    if (v is null && b?["kwh"] is not null) throw new UserError("Bitte eine Zahl eintragen.");
    engine.SetOther(J.Str(b, "month") ?? "", v);
    return await Task.FromResult<object?>(null);
}); });
app.MapGet("/api/solar", () => Get(engine.SolarView));
app.MapPost("/api/solar", async (HttpRequest r) =>
{
    SolarSetup? s;
    try { s = await r.ReadFromJsonAsync<SolarSetup>(); } catch (System.Text.Json.JsonException) { s = null; }
    return await Do(async () => { await engine.SaveSolarAsync(s ?? throw new UserError("Die Angaben sind unvollständig.")); return engine.SolarView(); });
});
app.MapPost("/api/solar/place", async (HttpRequest r) =>
{
    var b = await Body(r);
    return await Do(async () =>
    {
        var q = (J.Str(b, "query") ?? "").Trim();
        if (q.Contains('#')) return SolarForecast.FromLink(q) is { } s ? new { setup = s } : throw new UserError("Dieser Link enthält keine Anlage.");
        if (q.Length is < 3 or > 200) throw new UserError("Bitte Postleitzahl und Ort eingeben.");
        try { return await SolarForecast.FindPlaceAsync(q) is { } p ? new { place = p.Name, lat = p.Lat, lon = p.Lon } : throw new UserError("Nichts gefunden. Versuch es mit Postleitzahl und Ort."); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw new UserError("Die Ortssuche ist gerade nicht erreichbar."); }
    });
});
app.MapPost("/api/winter", async (HttpRequest r) =>
{
    var b = await Body(r);
    return await Do(async () => { await engine.SaveWinterAsync(Flag(b["enabled"]), (int)(J.Num(b, "low") ?? 20), (int)(J.Num(b, "high") ?? 60), Flag(b["useForecast"]), J.Num(b, "dayKwh") ?? 0, J.Str(b, "from") ?? "", J.Str(b, "to") ?? ""); return null; });
});
app.MapPost("/api/scan", () => Do(async () => new { found = await engine.ScanAsync() }));
app.MapPost("/api/ccus", async (HttpRequest r) => { var b = await Body(r); return await Do(async () => { await engine.AddAsync(J.Str(b, "host") ?? ""); return null; }); });
app.MapDelete("/api/ccus/{serial}", (string serial) => Do(() => { engine.Remove(serial); return Task.FromResult<object?>(null); }));
app.MapGet("/api/ccus/{serial}", (string serial) => Do(async () => await engine.CcuViewAsync(serial)));
app.MapPost("/api/ccus/{serial}", async (string serial, HttpRequest r) => { var b = await Body(r); return await Do(async () => new { text = await engine.SaveCcuAsync(serial, b) }); });
app.MapPost("/api/ccus/{serial}/test", (string serial) => Do(() => { engine.StartDateTest(serial); return Task.FromResult<object?>(null); }));
app.MapPost("/api/plan", async (HttpRequest r) =>
{
    var b = await Body(r);
    return await Do(async () =>
    {
        var slots = new List<PlanSlot>();
        foreach (var s in b["slots"] as JsonArray ?? new())
        {
            string from = J.Str(s, "start") ?? "", to = J.Str(s, "end") ?? "";
            if (ChargePlan.ParseClock(from, false) is not int a || ChargePlan.ParseClock(to, true) is not int e)
                throw new UserError($"„{from} bis {to}“ ist kein gültiges Zeitfenster. Erlaubt sind volle Viertelstunden, z. B. 01:15.");
            slots.Add(new PlanSlot(a, e, J.Str(s, "mode") == "charge" ? "charge" : "hold"));
        }
        // „once“ = nur für die nächsten 24 Stunden, sonst täglich
        return new { text = await engine.SavePlanAsync(J.Str(b, "serial"), slots, Flag(b["once"]) ? PriceService.ViewEnd : null) };
    });
});
app.MapPost("/api/plan/proposal", () => Do(async () =>
{
    var slots = engine.Prices.View().Slots;
    if (slots.Count == 0) throw new UserError("Es gibt gerade keinen Vorschlag.");
    return new { text = await engine.SavePlanAsync(null, slots, PriceService.ViewEnd) };
}));
app.MapGet("/api/log", () => Get(() => engine.LogLines.ToList()));
app.MapPost("/api/quit", async (HttpRequest r) =>
{
    if (!desktop) return Results.StatusCode(404);
    var b = await Body(r);
    return await Do(async () =>
    {
        if (!await engine.StopAsync(Flag(b["keepPlan"])) && !Flag(b["force"])) { engine.Resume(); throw new UserError("Die CCU ist nicht erreichbar, der Zeitplan steht noch darin."); }
        _ = Task.Delay(400).ContinueWith(_ => app.StopAsync());
        return null;
    });
});

// Oberfläche: steckt in der EXE
var files = Assembly.GetExecutingAssembly();
var types = new Dictionary<string, string> { [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".png"] = "image/png", [".svg"] = "image/svg+xml" };
app.MapGet("/{**path}", (string? path, HttpContext ctx) =>
{
    path = string.IsNullOrEmpty(path) ? "index.html" : path;
    if (files.GetManifestResourceStream("www/" + path) is not { } s) return Results.NotFound();
    // Nach einem Update soll sofort die neue Oberfläche erscheinen
    ctx.Response.Headers.CacheControl = path.EndsWith(".png") ? "max-age=86400" : "no-cache";
    return Results.Stream(s, types.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream"));
});

try { await app.StartAsync(); }
catch (IOException ex) { Console.Error.WriteLine($"Port {port} ist belegt: {ex.Message}"); File.AppendAllText(Path.Combine(AppSettings.DataDir, "SmartControl.fehler.txt"), $"{DateTime.Now} Port {port} ist belegt: {ex.Message}\n"); return 1; }

var stop = new CancellationTokenSource();
loop.Post(_ => engine.Log($"Maxxisun Smart Control {Engine.Version} gestartet, Zeitzone {TimeZoneInfo.Local.Id}"), null);
engine.Start(loop);
_ = loop.Run(async () => { await ha.RunAsync(stop.Token); return true; });
if (desktop) OpenBrowser(url);

await app.WaitForShutdownAsync();
// Docker und Home Assistant lassen 10 Sekunden Zeit
await Task.WhenAny(loop.Run(async () => { if (!desktop || engine.Auto.InCcu is not null) await engine.StopAsync(desktop ? true : null); return true; }), Task.Delay(7000));
stop.Cancel();
await Task.Delay(300);
return 0;

static async Task<bool> RunningAsync(string url)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
        return await http.GetStringAsync(url + "api/ping") == "Maxxisun Smart Control";
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
}

static async Task<bool> ReplaceOldAsync(string url)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var text = J.Str(JsonNode.Parse(await http.GetStringAsync(url + "api/state"))?["engine"], "version");
        if (!Version.TryParse(text, out var old) || !Version.TryParse(Engine.Version, out var mine) || old >= mine) return false;
        using var quit = new HttpRequestMessage(HttpMethod.Post, url + "api/quit") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        quit.Headers.Add("X-Smart-Control", "1");
        using var r = await http.SendAsync(quit);
        if (!r.IsSuccessStatusCode) return false;
        // Die alte Version beendet erst noch ihren Zeitplan in der CCU
        for (int i = 0; i < 40; i++) { await Task.Delay(500); if (!await RunningAsync(url)) { await Task.Delay(1000); return true; } }
        return false;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return false; }
}

static void OpenBrowser(string url)
{
    if (Environment.GetEnvironmentVariable("SMARTCONTROL_KEIN_BROWSER") == "1") return;
    try
    {
        // Edge kann die Seite wie ein eigenes Programmfenster zeigen, ohne Adresszeile
        if (OperatingSystem.IsWindows()) { Process.Start(new ProcessStartInfo("msedge", $"--app={url}") { UseShellExecute = true }); return; }
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
    catch (Exception)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { /* dann öffnet der Nutzer die Adresse selbst */ }
    }
}

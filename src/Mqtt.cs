using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace SmartControl;

/// <summary>
/// Kleiner MQTT-3.1.1-Client, nur was Home Assistant braucht: verbinden, melden, Befehle empfangen (QoS 0).
/// Ohne Zusatzbibliothek, damit das Programm ohne Paketserver gebaut werden kann.
/// </summary>
public sealed class Mqtt : IAsyncDisposable
{
    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private NetworkStream _stream = null!;
    private Task _reader = Task.CompletedTask, _pinger = Task.CompletedTask;
    private DateTime _heard = DateTime.UtcNow;

    public event Action<string, string>? Message;
    /// <summary>Endet, sobald die Verbindung weg ist.</summary>
    public Task Closed => _reader;

    public static async Task<Mqtt> ConnectAsync(string host, int port, string user, string pass, string clientId, string willTopic, string will)
    {
        var m = new Mqtt();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await m._tcp.ConnectAsync(host, port, limit.Token);
            m._stream = m._tcp.GetStream();
            var b = new List<byte>();
            Text(b, "MQTT");
            b.Add(4);
            // Clean Session, Letzter Wille mit Retain, dazu Benutzer und Passwort, falls vorhanden
            b.Add((byte)(0x02 | 0x04 | 0x20 | (user.Length > 0 ? 0x80 | (pass.Length > 0 ? 0x40 : 0) : 0)));
            b.AddRange(new byte[] { 0, 60 });
            Text(b, clientId); Text(b, willTopic); Text(b, will);
            if (user.Length > 0) { Text(b, user); if (pass.Length > 0) Text(b, pass); }
            await m.SendAsync(0x10, b);
            var (type, body) = await m.ReadAsync(limit.Token);
            if (type >> 4 != 2 || body.Length < 2) throw new IOException("Unerwartete Antwort des Brokers");
            if (body[1] != 0) throw new IOException(body[1] is 4 or 5 ? "Benutzer oder Passwort falsch" : $"Broker lehnt ab (Code {body[1]})");
            m._reader = Task.Run(m.ReadLoopAsync);
            m._pinger = Task.Run(m.PingLoopAsync);
            return m;
        }
        catch (Exception ex)
        {
            await m.DisposeAsync();
            throw ex is OperationCanceledException ? new IOException("Der Broker antwortet nicht") : ex;
        }
    }

    public Task PublishAsync(string topic, string payload, bool retain = true)
    {
        var b = new List<byte>();
        Text(b, topic);
        b.AddRange(Encoding.UTF8.GetBytes(payload));
        return SendAsync((byte)(retain ? 0x31 : 0x30), b);
    }

    public Task SubscribeAsync(string topic)
    {
        var b = new List<byte> { 0, 1 };
        Text(b, topic);
        b.Add(0);
        return SendAsync(0x82, b);
    }

    private static void Text(List<byte> b, string s)
    {
        var t = Encoding.UTF8.GetBytes(s);
        b.Add((byte)(t.Length >> 8)); b.Add((byte)t.Length);
        b.AddRange(t);
    }

    private async Task SendAsync(byte type, List<byte> body)
    {
        var p = new List<byte> { type };
        int n = body.Count;
        do { int d = n % 128; n /= 128; p.Add((byte)(n > 0 ? d | 128 : d)); } while (n > 0);
        p.AddRange(body);
        await _send.WaitAsync(_stop.Token);
        try { await _stream.WriteAsync(p.ToArray(), _stop.Token); }
        finally { _send.Release(); }
    }

    private async Task<(byte Type, byte[] Body)> ReadAsync(CancellationToken ct)
    {
        var one = new byte[1];
        await _stream.ReadExactlyAsync(one, ct);
        byte type = one[0];
        int length = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 21) throw new IOException("Ungültige Länge");
            await _stream.ReadExactlyAsync(one, ct);
            length |= (one[0] & 127) << shift;
            if (one[0] < 128) break;
        }
        if (length > 1_000_000) throw new IOException("Nachricht zu groß");
        var body = new byte[length];
        await _stream.ReadExactlyAsync(body, ct);
        return (type, body);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var (type, body) = await ReadAsync(_stop.Token);
                _heard = DateTime.UtcNow;
                if (type >> 4 != 3 || body.Length < 2) continue;
                int n = BinaryPrimitives.ReadUInt16BigEndian(body);
                int at = 2 + n + ((type & 6) != 0 ? 2 : 0);
                if (at > body.Length) continue;
                Message?.Invoke(Encoding.UTF8.GetString(body, 2, n), Encoding.UTF8.GetString(body, at, body.Length - at));
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        finally { _tcp.Dispose(); }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(25), _stop.Token);
                if (DateTime.UtcNow - _heard > TimeSpan.FromSeconds(90)) { _tcp.Dispose(); return; }
                await SendAsync(0xC0, new());
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_stream is not null && _tcp.Connected && !_stop.IsCancellationRequested) await SendAsync(0xE0, new()); } catch { /* war schon weg */ }
        _stop.Cancel();
        _tcp.Dispose();
    }
}

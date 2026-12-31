using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;

namespace ReoWatch.Nvr;

/// <summary>
/// Reolinks eigenes Protokoll auf Port 9000 (Baichuan). Nur hierüber gibt es Ereignisse mit eigener Start-/Endzeit
/// und das Video ab beliebiger Uhrzeit. Protokollwissen aus github.com/starkillerOG/reolink_aio.
/// </summary>
public sealed class BaichuanClient : IDisposable
{
    private const uint Magic = 0x0abcdef0, MagicRev = 0x0fedcba0;
    private const byte HostChannel = 250;
    private static readonly byte[] XmlKey = [0x1F, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78, 0xFF];
    private static readonly byte[] Iv = "0123456789abcdef"u8.ToArray();

    private sealed class Pending
    {
        public readonly TaskCompletionSource<string> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<byte[]>? Payload;
        public CancellationToken Cancel;
    }

    private readonly TcpClient _tcp = new() { NoDelay = true };
    private readonly ConcurrentDictionary<(int Cmd, uint Id), Pending> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private NetworkStream _stream = null!;
    private Aes? _aes;
    private int _messId;

    public bool IsOpen => !_closed.IsCancellationRequested;

    private BaichuanClient() { }

    public static async Task<BaichuanClient> ConnectAsync(string host, int port, string user, string password, CancellationToken ct)
    {
        var c = new BaichuanClient();
        try
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(5000);
                try { await c._tcp.ConnectAsync(host, port, cts.Token); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
                { throw new NvrException(NvrErrorKind.PortClosed, $"Der Medienport {port} ist geschlossen. Er liefert Ereignisse und Video.", e); }
                catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !ct.IsCancellationRequested))
                { throw new NvrException(NvrErrorKind.Unreachable, $"Medienport {port} nicht erreichbar.", e); }
            }
            c._stream = c._tcp.GetStream();
            _ = Task.Run(c.ReadLoopAsync, CancellationToken.None);
            await c.LoginAsync(user, password, ct);
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    private async Task LoginAsync(string user, string password, CancellationToken ct)
    {
        var nonceXml = await SendAsync(1, null, "", ct, nonceRequest: true);
        var nonce = Value(nonceXml, "nonce") ?? throw new NvrException(NvrErrorKind.Protocol, "Der NVR liefert keinen Anmeldeschlüssel (Nonce).");
        _aes = Aes.Create();
        _aes.Key = Encoding.UTF8.GetBytes(Md5($"{nonce}-{password}")[..16]);
        var xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<body>\n<LoginUser version=\"1.1\">\n" +
                  $"<userName>{Md5(user + nonce)}</userName>\n<password>{Md5(password + nonce)}</password>\n<userVer>1</userVer>\n</LoginUser>\n" +
                  "<LoginNet version=\"1.1\">\n<type>LAN</type>\n<udpPort>0</udpPort>\n</LoginNet>\n</body>\n";
        try { await SendAsync(1, null, xml, ct, legacyEncryption: true); }
        catch (BaichuanStatusException e)
        { throw new NvrException(NvrErrorKind.LoginFailed, $"Anmeldung am Medienport abgelehnt (Status {e.Status}).", e); }
    }

    private static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s)))[..31];

    public Task<string> SendAsync(int cmd, int? channel, string xml, CancellationToken ct) => SendAsync(cmd, channel, xml, ct, false);

    private async Task<string> SendAsync(int cmd, int? channel, string xml, CancellationToken ct,
        bool nonceRequest = false, bool legacyEncryption = false)
    {
        var (key, p) = Register(cmd, channel, null, ct);
        try { return await TransmitAsync(key, p, channel, xml, nonceRequest, legacyEncryption, ct); }
        finally { _pending.TryRemove(key, out _); }
    }

    private ((int, uint) Key, Pending P) Register(int cmd, int? channel, Channel<byte[]>? payload, CancellationToken ct)
    {
        var ch = channel is { } c ? (byte)(c + 1) : HostChannel;
        var id = ((uint)Interlocked.Increment(ref _messId) & 0xFFFFFF) << 8 | ch;
        var p = new Pending { Payload = payload, Cancel = ct };
        _pending[(cmd, id)] = p;
        return ((cmd, id), p);
    }

    private async Task<string> TransmitAsync((int Cmd, uint Id) key, Pending p, int? channel, string xml,
        bool nonceRequest, bool legacyEncryption, CancellationToken ct)
    {
        var ext = channel is { } c
            ? Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<Extension version=\"1.1\">\n<channelId>{c}</channelId>\n</Extension>\n")
            : [];
        var body = Encoding.UTF8.GetBytes(xml);
        var chId = (byte)key.Id;
        if (legacyEncryption) { Xor(ext, chId); Xor(body, chId); }
        else if (!nonceRequest) { ext = Cfb(ext, true); body = Cfb(body, true); }

        var headerLen = nonceRequest ? 20 : 24;
        var msg = new byte[headerLen + ext.Length + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(msg, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(4), key.Cmd);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(8), ext.Length + body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(12), key.Id);
        if (nonceRequest) (msg[16], msg[17], msg[18], msg[19]) = (0x12, 0xdc, 0x14, 0x65);
        else
        {
            (msg[18], msg[19]) = (0x14, 0x64);
            BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(20), ext.Length);
        }
        ext.CopyTo(msg, headerLen);
        body.CopyTo(msg, headerLen + ext.Length);

        await _writeLock.WaitAsync(ct);
        try { await _stream.WriteAsync(msg, CancellationToken.None); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { Close(); throw Lost(e); }
        finally { _writeLock.Release(); }
        if (!IsOpen) throw Lost(null);

        try { return await p.Response.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
        catch (TimeoutException e) { throw new NvrException(NvrErrorKind.Protocol, $"Der NVR antwortet nicht auf Befehl {key.Cmd}.", e); }
    }

    /// <summary>Startet einen Mediastrom. Abbruch über <paramref name="ct"/>, danach <paramref name="stopCmd"/> senden.</summary>
    public async Task<ChannelReader<byte[]>> OpenStreamAsync(int cmd, int channel, string xml, CancellationToken ct)
    {
        // Begrenzt, damit bei Pause nicht die ganze Aufnahme im Speicher landet; TCP bremst dann den NVR.
        var payload = Channel.CreateBounded<byte[]>(64);
        var (key, p) = Register(cmd, channel, payload, ct);
        ct.Register(() => { _pending.TryRemove(key, out _); payload.Writer.TryComplete(); });
        try { await TransmitAsync(key, p, channel, xml, false, false, ct); }
        catch { _pending.TryRemove(key, out _); throw; }
        return payload.Reader;
    }

    private async Task ReadLoopAsync()
    {
        Exception? error = null;
        try
        {
            var header = new byte[24];
            while (true)
            {
                await _stream.ReadExactlyAsync(header.AsMemory(0, 20), _closed.Token);
                var magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (magic is not (Magic or MagicRev)) throw new InvalidDataException("Ungültiger Nachrichtenkopf.");
                var cmd = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                var len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
                var id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                if (len is < 0 or > 64 * 1024 * 1024) throw new InvalidDataException("Unplausible Nachrichtenlänge.");
                var modern = (header[18], header[19]) is (0x14, 0x64) or (0, 0);
                int offset = 0, status = 200;
                if (modern)
                {
                    await _stream.ReadExactlyAsync(header.AsMemory(20, 4), _closed.Token);
                    offset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(20));
                    status = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(16));
                    if (offset < 0 || offset > len) throw new InvalidDataException("Unplausibler Payload-Offset.");
                }
                var data = new byte[len];
                await _stream.ReadExactlyAsync(data, _closed.Token);
                await DispatchAsync(cmd, id, status, offset, data);
            }
        }
        catch (Exception e) { error = e; }
        Close(error);
    }

    private async Task DispatchAsync(int cmd, uint id, int status, int offset, byte[] data)
    {
        if (!_pending.TryGetValue((cmd, id), out var p))
        {
            // Einzelne Geräte schicken den Mediastrom mit Nachrichten-ID 0.
            if (id != 0) return;
            var streams = _pending.Where(x => x.Key.Cmd == cmd && x.Value.Payload is not null).Take(2).ToList();
            if (streams.Count != 1) return;
            p = streams[0].Value;
        }
        if (status is not (200 or 201 or 300))
        {
            var e = new BaichuanStatusException(cmd, status);
            if (!p.Response.TrySetException(e)) p.Payload?.Writer.TryComplete(e);
            return;
        }

        var chId = (byte)id;
        if (!p.Response.Task.IsCompleted)
        {
            var text = offset == 0 ? data : data[..offset];
            var rest = offset == 0 ? [] : data[offset..];
            try { p.Response.TrySetResult(DecryptXml(text, chId)); }
            catch (InvalidDataException e) { p.Response.TrySetException(new NvrException(NvrErrorKind.Protocol, e.Message, e)); return; }
            if (p.Payload is null || rest.Length == 0) return;
            data = rest; offset = 0;
        }
        if (p.Payload is null) return;

        var payload = data;
        if (offset > 0)
        {
            payload = data[offset..];
            var ext = DecryptXml(data[..offset], chId);
            if (int.TryParse(Value(ext, "encryptLen"), out var n) && n > 0)
            {
                n = Math.Min(n, payload.Length);
                Cfb(payload[..n], false).CopyTo(payload, 0);
            }
        }
        if (payload.Length == 0) { p.Payload.Writer.TryComplete(); return; }
        try { await p.Payload.Writer.WriteAsync(payload, p.Cancel); }
        catch (Exception e) when (e is OperationCanceledException or ChannelClosedException) { }
    }

    private string DecryptXml(byte[] data, byte chId)
    {
        if (data.Length == 0) return "";
        static bool IsXml(ReadOnlySpan<byte> d) => d.TrimStart(" \r\n\t"u8).StartsWith("<?xml"u8);
        if (IsXml(data)) return Encoding.UTF8.GetString(data).Trim('\0', ' ', '\r', '\n');
        if (_aes is not null && Cfb(data, false) is var a && IsXml(a)) return Encoding.UTF8.GetString(a).Trim('\0', ' ', '\r', '\n');
        var x = (byte[])data.Clone();
        Xor(x, chId);
        if (IsXml(x)) return Encoding.UTF8.GetString(x).Trim('\0', ' ', '\r', '\n');
        throw new InvalidDataException("Antwort des NVR lässt sich nicht entschlüsseln.");
    }

    private static void Xor(Span<byte> buf, byte offset)
    {
        for (var i = 0; i < buf.Length; i++) buf[i] ^= (byte)(XmlKey[(offset + i) % 8] ^ offset);
    }

    // CFB-128 als Stromchiffre: auf Blockgröße auffüllen, Ergebnis wieder kürzen.
    private byte[] Cfb(byte[] data, bool encrypt)
    {
        if (data.Length == 0) return data;
        var padded = new byte[(data.Length + 15) / 16 * 16];
        data.CopyTo(padded, 0);
        lock (_aes!)
        {
            var r = encrypt ? _aes.EncryptCfb(padded, Iv, PaddingMode.None, 128) : _aes.DecryptCfb(padded, Iv, PaddingMode.None, 128);
            return r[..data.Length];
        }
    }

    public static string? Value(string xml, string name) =>
        xml == "" ? null : XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static NvrException Lost(Exception? e) => new(NvrErrorKind.Unreachable, "Verbindung zum Medienport getrennt.", e);

    private void Close(Exception? e = null)
    {
        _closed.Cancel();
        _tcp.Dispose();
        foreach (var p in _pending.Values)
        {
            p.Response.TrySetException(Lost(e));
            p.Payload?.Writer.TryComplete(Lost(e));
        }
        _pending.Clear();
    }

    public void Dispose() => Close();
}

public sealed class BaichuanStatusException(int cmd, int status) : Exception($"Befehl {cmd}: Status {status}")
{
    public int Status { get; } = status;
}

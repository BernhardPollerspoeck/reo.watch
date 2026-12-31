using System.Threading.Channels;
using System.Xml.Linq;

namespace ReoWatch.Nvr;

public sealed record NvrConnection(string Host, int Port, bool Https, int MediaPort, string User, string? Fingerprint);

/// <summary>Fasst JSON-API und Baichuan zusammen und verbindet Letzteres bei Bedarf neu.</summary>
public sealed class NvrSession : IAsyncDisposable
{
    private readonly NvrConnection _cfg;
    private readonly string _password;
    private readonly SemaphoreSlim _controlLock = new(1, 1);
    private BaichuanClient? _control;

    public ReolinkHttp Http { get; }

    public NvrSession(NvrConnection cfg, string password)
    {
        (_cfg, _password) = (cfg, password);
        Http = new ReolinkHttp(cfg.Host, cfg.Port, cfg.Https, cfg.User, password, cfg.Fingerprint);
    }

    private Task<BaichuanClient> ConnectAsync(CancellationToken ct) =>
        BaichuanClient.ConnectAsync(_cfg.Host, _cfg.MediaPort, _cfg.User, _password, ct);

    public async Task<List<Detection>> GetDetectionsAsync(CameraInfo cam, DateTime day, CancellationToken ct)
    {
        await _controlLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var reused = _control is { IsOpen: true };
                if (!reused) _control = await ConnectAsync(ct);
                try { return await FindAlarmsAsync(_control!, cam, day, ct); }
                catch (NvrException) when (reused && attempt == 0) { _control!.Dispose(); } // Leerlauf-Trennung
            }
        }
        finally { _controlLock.Release(); }
    }

    private static async Task<List<Detection>> FindAlarmsAsync(BaichuanClient bc, CameraInfo cam, DateTime day, CancellationToken ct)
    {
        var end = day.AddDays(1);
        var open = await bc.SendAsync(272, cam.Channel, Xml($"""
            <findAlarmVideo version="1.1">
            <channelId>{cam.Channel}</channelId>{Uid(cam)}
            <logicChnBitmap>255</logicChnBitmap>
            <streamType>0</streamType>
            <notSearchVideo>0</notSearchVideo>
            {Range(day, end.AddSeconds(-1))}
            <alarmType>md, pir, io, people, face, vehicle, dog_cat, visitor, other, package, cry, crossline, intrusion, loitering, legacy, loss</alarmType>
            </findAlarmVideo>
            """), ct);
        var handle = BaichuanClient.Value(open, "fileHandle") ?? throw new NvrException(NvrErrorKind.Protocol, "Die Ereignissuche wird von diesem NVR nicht unterstützt.");
        var next = Xml($"""
            <findAlarmVideo version="1.1">
            <channelId>{cam.Channel}</channelId>
            <fileHandle>{handle}</fileHandle>
            </findAlarmVideo>
            """);
        var found = new HashSet<Detection>();
        try
        {
            for (var page = 0; page < 200; page++)
            {
                var xml = await bc.SendAsync(273, cam.Channel, next, ct);
                if (xml == "") break;
                var info = XDocument.Parse(xml).Descendants("alarmVideoInfo").FirstOrDefault();
                var items = info?.Descendants("alarmVideo").ToList() ?? [];
                foreach (var i in items)
                {
                    if (Time(i.Element("startTime")) is not { } s || Time(i.Element("endTime")) is not { } e) continue;
                    var types = ParseTypes(i.Element("alarmType")?.Value ?? "");
                    if (types == DetectionType.None || e < day || s >= end) continue;
                    found.Add(new Detection(s < day ? day : s, e > end ? end : e, types));
                }
                if (items.Count == 0 || info!.Element("bFinished")?.Value.Trim() != "0") break;
            }
        }
        finally
        {
            // Der NVR erlaubt nur wenige offene Suchen.
            try { await bc.SendAsync(274, cam.Channel, next, CancellationToken.None); }
            catch (Exception e) when (e is NvrException or BaichuanStatusException) { }
        }
        return found.OrderBy(d => d.Start).ToList();
    }

    public static DetectionType ParseTypes(string s)
    {
        var r = DetectionType.None;
        foreach (var t in s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
            r |= t switch
            {
                "md" or "pir" or "other" => DetectionType.Motion,
                "people" => DetectionType.Person,
                "vehicle" => DetectionType.Vehicle,
                "dog_cat" => DetectionType.Animal,
                "sched" or "manual" or "none" => DetectionType.None,
                _ => DetectionType.Other // Gesicht, Klingel, Paket, Linienübertritt …
            };
        return r;
    }

    /// <summary>Eigene Verbindung für einen Videostrom; Wiedergabe und Export stören sich so nicht.</summary>
    public VideoLink OpenVideoLink() => new(ConnectAsync);

    internal static string Xml(string body) => $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<body>\n{body}\n</body>";
    internal static string Uid(CameraInfo c) => c.Uid == "" ? "" : $"\n<uid>{System.Security.SecurityElement.Escape(c.Uid)}</uid>";
    internal static string Range(DateTime s, DateTime e) => $"<startTime>\n{Parts(s)}</startTime>\n<endTime>\n{Parts(e)}</endTime>";
    private static string Parts(DateTime t) =>
        $"<year>{t.Year}</year>\n<month>{t.Month}</month>\n<day>{t.Day}</day>\n<hour>{t.Hour}</hour>\n<minute>{t.Minute}</minute>\n<second>{t.Second}</second>\n";

    private static DateTime? Time(XElement? e)
    {
        if (e is null) return null;
        int V(string n) => int.TryParse(e.Element(n)?.Value, out var i) ? i : -1;
        try { return new DateTime(V("year"), V("month"), V("day"), V("hour"), V("minute"), V("second")); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        _control?.Dispose();
        await Http.LogoutAsync();
        Http.Dispose();
    }
}

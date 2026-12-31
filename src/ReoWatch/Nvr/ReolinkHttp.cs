using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReoWatch.Nvr;

/// <summary>JSON-API unter /cgi-bin/api.cgi: Anmeldung, Kameraliste, Kalender, Aufnahmezeiten.</summary>
public sealed class ReolinkHttp : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _base, _user, _password;
    private readonly SemaphoreSlim _loginLock = new(1, 1), _requestLock = new(1, 1);
    private string? _token, _rejectedFingerprint;
    private DateTime _leaseEnd;

    public ReolinkHttp(string host, int port, bool https, string user, string password, string? trustedFingerprint)
    {
        _base = $"{(https ? "https" : "http")}://{(host.Contains(':') ? $"[{host}]" : host)}:{port}/cgi-bin/api.cgi";
        (_user, _password) = (user, password);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, // nur direkte Verbindung zum NVR
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (errors == SslPolicyErrors.None) return true;
                    if (cert is null) return false;
                    var fp = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                    if (fp == trustedFingerprint) return true;
                    _rejectedFingerprint = fp;
                    return false;
                }
            }
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    /// <summary>
    /// Der Webserver im NVR verträgt parallele Anfragen schlecht: nacheinander senden und bei Verbindungsabriss
    /// wiederholen. Das ist gefahrlos, weil alle Befehle nur lesen oder an-/abmelden.
    /// </summary>
    private async Task<JsonNode> PostAsync(string cmd, JsonNode body, string? token, CancellationToken ct)
    {
        await _requestLock.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try { return await PostOnceAsync(cmd, body, token, ct); }
                catch (NvrException e) when (attempt < 2 && e.InnerException is HttpRequestException
                    { HttpRequestError: HttpRequestError.ResponseEnded or HttpRequestError.Unknown or HttpRequestError.SecureConnectionError })
                { await Task.Delay(150, ct); }
            }
        }
        finally { _requestLock.Release(); }
    }

    private async Task<JsonNode> PostOnceAsync(string cmd, JsonNode body, string? token, CancellationToken ct)
    {
        var url = $"{_base}?cmd={cmd}" + (token is null ? "" : $"&token={Uri.EscapeDataString(token)}");
        _rejectedFingerprint = null;
        try
        {
            // Mit Content-Length statt chunked: der eingebettete Webserver ist einfach gestrickt.
            using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new NvrException(NvrErrorKind.Protocol, $"Der NVR antwortet auf {cmd} mit HTTP {(int)resp.StatusCode}. Ist HTTP statt HTTPS (oder umgekehrt) eingestellt?");
            return JsonNode.Parse(text)?[0] ?? throw new JsonException();
        }
        catch (HttpRequestException) when (_rejectedFingerprint is { } fp)
        {
            throw new NvrException(NvrErrorKind.UntrustedCertificate, "Der NVR verwendet ein selbstsigniertes Zertifikat.") { Fingerprint = fp };
        }
        catch (HttpRequestException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            throw new NvrException(NvrErrorKind.PortClosed, "Der Webport ist geschlossen. HTTP/HTTPS im NVR unter Netzwerk → Erweitert → Port aktivieren.", e);
        }
        catch (HttpRequestException e)
        {
            throw new NvrException(NvrErrorKind.Unreachable, $"NVR nicht erreichbar: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new NvrException(NvrErrorKind.Unreachable, "NVR nicht erreichbar (Zeitüberschreitung).", e);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new NvrException(NvrErrorKind.Protocol, $"Unerwartete Antwort auf {cmd}. Ist das wirklich ein Reolink-NVR?", e);
        }
    }

    public async Task LoginAsync(CancellationToken ct)
    {
        await _loginLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTime.UtcNow < _leaseEnd) return;
            var body = new JsonArray(new JsonObject
            {
                ["cmd"] = "Login", ["action"] = 0,
                ["param"] = new JsonObject { ["User"] = new JsonObject { ["userName"] = _user, ["password"] = _password } }
            });
            var r = await PostAsync("Login", body, null, ct);
            if (Int(r["code"], -1) != 0 || r["value"]?["Token"] is not { } token)
            {
                var detail = r["error"]?["detail"]?.ToString() ?? "unbekannt";
                throw new NvrException(NvrErrorKind.LoginFailed, $"Anmeldung abgelehnt: {detail} (Code {Int(r["error"]?["rspCode"])}).");
            }
            _token = token["name"]!.ToString();
            _leaseEnd = DateTime.UtcNow.AddSeconds(Math.Max(30, Int(token["leaseTime"], 3600) - 120));
        }
        finally { _loginLock.Release(); }
    }

    private async Task<JsonNode> CallAsync(string cmd, JsonObject? param, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await LoginAsync(ct);
            var body = new JsonArray(new JsonObject { ["cmd"] = cmd, ["action"] = 0, ["param"] = param?.DeepClone() ?? new JsonObject() });
            var r = await PostAsync(cmd, body, _token, ct);
            if (Int(r["code"], -1) == 0) return r["value"] ?? new JsonObject();
            var rsp = Int(r["error"]?["rspCode"]);
            if (rsp == -6 && attempt == 0) { _token = null; continue; } // Sitzung abgelaufen
            throw new NvrException(NvrErrorKind.Protocol, $"{cmd} fehlgeschlagen: {r["error"]?["detail"]} (Code {rsp}).");
        }
    }

    public async Task<List<CameraInfo>> GetCamerasAsync(CancellationToken ct)
    {
        var v = await CallAsync("GetChannelstatus", null, ct);
        var dual = await GetDualLensChannelsAsync(ct);
        return (v["status"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s =>
            {
                var ch = Int(s["channel"]);
                var name = s["name"]?.ToString();
                return new CameraInfo(ch, string.IsNullOrWhiteSpace(name) ? $"Kanal {ch + 1}" : name,
                    s["uid"]?.ToString() ?? "", Int(s["online"]) == 1, dual.Contains(ch));
            })
            // Leere Steckplätze ausblenden, getrennte Kameras (haben UID) behalten.
            .Where(c => c.Online || c.Uid != "").ToList();
    }

    private async Task<HashSet<int>> GetDualLensChannelsAsync(CancellationToken ct)
    {
        try
        {
            var v = await CallAsync("GetAbility", new JsonObject { ["User"] = new JsonObject { ["userName"] = _user } }, ct);
            return (v["Ability"]?["abilityChn"] as JsonArray ?? [])
                .Select((a, i) => (Channel: i, Ver: Int(a?["supportAutoTrackStream"]?["ver"])))
                .Where(x => x.Ver > 0).Select(x => x.Channel).ToHashSet();
        }
        catch (NvrException e) when (e.Kind == NvrErrorKind.Protocol) { return []; } // dann hilft HasSecondLensAsync
    }

    /// <summary>
    /// Für Geräte, die die zweite Linse nicht in den Fähigkeiten melden: liefert die Suche dort andere Dateien?
    /// Firmware ohne diese Unterstützung ignoriert die Angabe und liefert dieselben.
    /// </summary>
    public async Task<bool> HasSecondLensAsync(int channel, DateTime day, IReadOnlyList<Recording> wide, CancellationToken ct)
    {
        List<Recording> tele;
        try { tele = await GetRecordingsAsync(channel, day, Lens.Tele, ct); }
        catch (NvrException) { return false; }
        // Die letzte Datei kann gerade noch wachsen und zählt nicht.
        return tele.Count > 1 && wide.Count > 1 && !tele.SkipLast(1).Any(t => wide.Contains(t));
    }

    public async Task<HashSet<int>> GetRecordedDaysAsync(int channel, int year, int month, CancellationToken ct)
    {
        var first = new DateTime(year, month, 1);
        var v = await SearchAsync(channel, first, first.AddMonths(1).AddSeconds(-1), true, Lens.Wide, ct);
        var days = new HashSet<int>();
        foreach (var s in v["SearchResult"]?["Status"] as JsonArray ?? [])
        {
            if (Int(s?["mon"]) != month || Int(s?["year"]) != year) continue;
            var table = s!["table"]?.ToString() ?? "";
            for (var i = 0; i < table.Length; i++) if (table[i] == '1') days.Add(i + 1);
        }
        return days;
    }

    public async Task<List<Recording>> GetRecordingsAsync(int channel, DateTime day, Lens lens, CancellationToken ct)
    {
        var end = day.AddDays(1);
        var v = await SearchAsync(channel, day, end.AddSeconds(-1), false, lens, ct);
        var list = new List<Recording>();
        foreach (var f in v["SearchResult"]?["File"] as JsonArray ?? [])
        {
            if (Time(f?["StartTime"]) is not { } s || Time(f?["EndTime"]) is not { } e) continue;
            if (s < day) s = day;
            if (e > end) e = end;
            if (e > s) list.Add(new Recording(s, e, f?["size"]?.ToString() ?? ""));
        }
        return list.Distinct().OrderBy(r => r.Start).ToList();
    }

    private Task<JsonNode> SearchAsync(int channel, DateTime start, DateTime end, bool statusOnly, Lens lens, CancellationToken ct)
    {
        var search = new JsonObject
        {
            ["channel"] = channel, ["onlyStatus"] = statusOnly ? 1 : 0, ["streamType"] = "main",
            ["StartTime"] = Time(start), ["EndTime"] = Time(end)
        };
        if (lens == Lens.Tele) search["iLogicChannel"] = 1;
        return CallAsync("Search", new JsonObject { ["Search"] = search }, ct);
    }

    private static JsonObject Time(DateTime t) => new()
    {
        ["year"] = t.Year, ["mon"] = t.Month, ["day"] = t.Day, ["hour"] = t.Hour, ["min"] = t.Minute, ["sec"] = t.Second
    };

    private static DateTime? Time(JsonNode? n)
    {
        if (n is null) return null;
        try { return new DateTime(Int(n["year"]), Int(n["mon"]), Int(n["day"])).Add(new TimeSpan(Int(n["hour"]), Int(n["min"]), Int(n["sec"]))); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // Manche Firmware liefert Zahlen als String.
    private static int Int(JsonNode? n, int fallback = 0) => int.TryParse(n?.ToString(), out var i) ? i : fallback;

    public async Task LogoutAsync()
    {
        if (_token is not { } t) return;
        _token = null;
        try
        {
            using var cts = new CancellationTokenSource(1500);
            await PostAsync("Logout", new JsonArray(new JsonObject { ["cmd"] = "Logout", ["action"] = 0, ["param"] = new JsonObject() }), t, cts.Token);
        }
        catch { /* beim Beenden egal */ }
    }

    public void Dispose() => _http.Dispose();
}

using System.Runtime.CompilerServices;

namespace ReoWatch.Nvr;

public readonly record struct TimedFrame(byte[] Data, bool Audio, bool Key, bool H265, DateTime Time, int Width = 0, int Height = 0);

/// <summary>
/// Liest eine Zeitspanne über Dateigrenzen hinweg als durchgehenden Strom. Der NVR liefert je Anfrage nur eine Datei;
/// benachbarte Dateien enthalten im Überlappungsbereich identische Bilder und lassen sich daher bildgenau verbinden.
/// </summary>
public static class RecordingReader
{
    private const int EndOfFile = 331;
    private static readonly int[] SampleRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    /// <param name="lead">So viel früher anfragen: HD beginnt am ersten Keyframe nach der angefragten Zeit.</param>
    public static async IAsyncEnumerable<TimedFrame> ReadAsync(VideoLink link, CameraInfo cam, Lens lens, bool hq,
        IReadOnlyList<Recording> recordings, DateTime start, DateTime end, TimeSpan lead, [EnumeratorCancellation] CancellationToken ct)
    {
        DateTime last = DateTime.MinValue, audioTime = DateTime.MinValue;
        uint lastUs = 0;
        var fails = 0;
        var from = start - lead;
        for (var i = 0; i < recordings.Count;)
        {
            var seg = recordings[i];
            if (seg.End <= start || seg.End <= last) { i++; continue; }
            if (seg.Start >= end) yield break;
            // Genau ab Dateibeginn anfragen, sonst fehlt am Übergang bis zu eine Keyframe-Länge.
            if (from < seg.Start) from = seg.Start;

            var before = last;
            var parser = new BcMediaParser();
            Exception? broken = null;
            DateTime refTime = default;
            uint refUs = 0;
            bool opened = false, needKey = false;
            var reader = await link.OpenAsync(cam, lens, hq, from, seg.End, ct);
            while (true)
            {
                byte[]? chunk = null;
                try { if (await reader.WaitToReadAsync(ct)) reader.TryRead(out chunk); }
                catch (BaichuanStatusException e) when (e.Status == EndOfFile) { }
                catch (Exception e) when (e is NvrException or BaichuanStatusException) { broken = e; } // z. B. nach langer Pause getrennt
                if (chunk is null) break;
                foreach (var f in parser.Push(chunk))
                {
                    if (f.Audio)
                    {
                        if (last == DateTime.MinValue || refTime != last) continue; // gehört zu einem übersprungenen Bild
                        var duration = AacDuration(f.Data);
                        if (audioTime == DateTime.MinValue || (last - audioTime).TotalSeconds > 0.6) audioTime = last;
                        else if ((audioTime - last).TotalSeconds > 1) continue;
                        yield return new TimedFrame(f.Data, true, true, false, audioTime);
                        audioTime += duration;
                        continue;
                    }
                    var delta = unchecked((int)(f.Microseconds - (opened ? refUs : lastUs)));
                    if (opened) refTime = refTime.AddMicroseconds(delta);
                    else
                    {
                        opened = true;
                        refTime = from + StartOffset(f.UnixTime, from);
                        // Läuft die Uhr der Kamera weiter, ist sie genauer als die sekundengenaue Zeit im Bildkopf.
                        // Sie läuft nach 71 Minuten über, deshalb müssen beide zusammenpassen.
                        if (last != DateTime.MinValue && (last.AddMicroseconds(delta) - refTime).Duration() < TimeSpan.FromSeconds(3))
                            refTime = last.AddMicroseconds(delta);
                        else needKey = true;
                        Console.Error.WriteLine($"[Video] angefordert {from:HH:mm:ss}, Strom beginnt {refTime:HH:mm:ss.fff}, {(lens == Lens.Tele ? "Tele" : "Weitwinkel")}, {(f.H265 ? "H.265" : "H.264")}");
                    }
                    refUs = f.Microseconds;
                    if (refTime <= last || (needKey && !f.Key)) continue; // schon geliefert
                    needKey = false;
                    if (refTime >= end) { yield break; }
                    (last, lastUs) = (refTime, refUs);
                    yield return new TimedFrame(f.Data, false, f.Key, f.H265, refTime, parser.Width, parser.Height);
                }
            }
            ct.ThrowIfCancellationRequested();
            var progressed = last > before && (before == DateTime.MinValue || (last - before).TotalSeconds > 1);
            fails = progressed ? 0 : fails + 1;
            if (broken is not null && fails >= 3) throw broken;
            // Bricht der Strom vor dem Dateiende ab, an derselben Stelle weiterlesen; sonst nächste Datei.
            if ((seg.End - last).TotalSeconds > 5 && (progressed || broken is not null)) from = last > start ? last - lead : start - lead;
            // In der Überlappung kann der NVR noch einmal die vorige Datei liefern: dahinter erneut anfragen.
            else if (!progressed && fails == 1 && last > seg.Start && (seg.End - last).TotalSeconds > 5) from = last.AddSeconds(1);
            else { i++; from = DateTime.MinValue; }
        }
    }

    private static TimeSpan AacDuration(byte[] adts)
    {
        var index = adts[2] >> 2 & 0xF;
        return TimeSpan.FromSeconds(1024.0 / (index < SampleRates.Length ? SampleRates[index] : 16000));
    }

    /// <summary>
    /// Der erste Frame trägt eine Unixzeit, deren Zeitzone je nach Gerät anders ist; der Rest nach Abzug ganzer
    /// Viertelstunden ist der tatsächliche Versatz zur angefragten Zeit.
    /// </summary>
    internal static TimeSpan StartOffset(uint? unix, DateTime requested)
    {
        if (unix is not { } u) return TimeSpan.Zero;
        var diff = u - (requested - DateTime.UnixEpoch).TotalSeconds;
        if (Math.Abs(diff) > 15 * 3600) return TimeSpan.Zero;
        return TimeSpan.FromSeconds(diff - Math.Round(diff / 900) * 900);
    }
}

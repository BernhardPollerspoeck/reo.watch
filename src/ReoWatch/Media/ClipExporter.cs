using ReoWatch.Nvr;

namespace ReoWatch.Media;

internal static class ClipExporter
{
    /// <summary>
    /// Schreibt [start, end) als MP4 in Originalqualität. Ohne Neukodierung kann ein Clip nur an einem Keyframe beginnen,
    /// er startet daher am letzten Keyframe vor <paramref name="start"/>.
    /// </summary>
    public static async Task ExportAsync(NvrSession nvr, CameraInfo cam, Lens lens, IReadOnlyList<Recording> recordings,
        DateTime start, DateTime end, string path, IProgress<double> progress, CancellationToken ct)
    {
        var part = path + ".part";
        using var link = nvr.OpenVideoLink();
        Mp4Writer? writer = null;
        var done = false;
        try
        {
            var pending = new List<TimedFrame>(); // seit dem letzten Keyframe vor dem Start
            DateTime? origin = null;
            var lastVideo = DateTime.MinValue;
            var cut = TimeSpan.Zero; // herausgekürzte Aufnahmelücken
            var step = TimeSpan.FromMilliseconds(66);

            void Write(in TimedFrame f)
            {
                if (f.Audio) { if (f.Time - origin!.Value - cut is { Ticks: >= 0 } a) writer!.Audio(f.Data, a); return; }
                if (lastVideo != DateTime.MinValue)
                {
                    var d = f.Time - lastVideo;
                    if (d > TimeSpan.FromSeconds(3)) cut += d - step; else step = d;
                }
                lastVideo = f.Time;
                writer!.Video(f.Data, f.Time - origin!.Value - cut, f.Key);
            }

            void Begin()
            {
                var first = pending.First(p => !p.Audio);
                origin = first.Time;
                writer = new Mp4Writer(part, first.H265, first.Width, first.Height);
                foreach (var p in pending) Write(p);
                pending.Clear();
            }

            await foreach (var f in RecordingReader.ReadAsync(link, cam, lens, true, recordings, start, end, TimeSpan.FromSeconds(5), ct))
            {
                if (writer is null)
                {
                    if (!f.Audio && f.Key && f.Time <= start) pending.Clear();
                    if (pending.Count == 0 && f.Audio) continue;
                    pending.Add(f);
                    if (f.Audio || f.Time < start) continue;
                    Begin();
                }
                else Write(f);
                if (f.Audio) continue;
                progress.Report(Math.Clamp((f.Time - start) / (end - start), 0, 1));
            }
            if (writer is null) throw new InvalidOperationException("In diesem Bereich gibt es keine Aufnahme.");
            writer.Finish();
            writer.Dispose();
            writer = null;
            File.Move(part, path);
            done = true;
            progress.Report(1);
        }
        finally
        {
            writer?.Dispose();
            if (!done) File.Delete(part);
        }
    }

    public static string FreePath(string folder, CameraInfo cam, Lens lens, DateTime start, DateTime end)
    {
        var name = string.Concat(cam.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')).Trim('_');
        var file = $"{name}{(lens == Lens.Tele ? "_Tele" : "")}_{start:yyyy-MM-dd_HH-mm-ss}_bis_{end:HH-mm-ss}";
        var path = Path.Combine(folder, file + ".mp4");
        for (var i = 2; File.Exists(path) || File.Exists(path + ".part"); i++) path = Path.Combine(folder, $"{file}_{i}.mp4");
        return path;
    }
}

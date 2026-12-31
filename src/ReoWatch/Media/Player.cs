using System.Collections.Concurrent;
using System.Diagnostics;
using ReoWatch.Nvr;

namespace ReoWatch.Media;

/// <summary>Spielt eine Kamera eines Tages ab. Jeder Sprung startet einen neuen Lauf mit frischem Decoder.</summary>
internal sealed class Player : IAsyncDisposable
{
    private sealed record Anchor(TimeSpan Wall, TimeSpan Pts, double Speed);

    private sealed class Run
    {
        public readonly CancellationTokenSource Cts = new();
        public Decoder? Decoder;
        public Task Task = Task.CompletedTask, Show = Task.CompletedTask, Sound = Task.CompletedTask;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly ConcurrentQueue<(byte[] Data, TimeSpan Pts)> Audio = new();
        /// <summary>Zuordnung Wanduhr zu Videozeit; null bei Pause.</summary>
        public volatile Anchor? Anchor;
    }

    private readonly SemaphoreSlim _switch = new(1, 1);
    private Run? _run;
    private (NvrSession Session, VideoLink Link)? _link;
    private int _generation;
    private volatile bool _paused, _muted;
    private double _speed = 1;

    /// <summary>Kommt auf einem Hintergrundthread; der Empfänger gibt den Frame frei.</summary>
    public event Action<DecodedFrame, int>? FrameReady;
    public event Action<string>? Failed;
    public event Action? Ended;

    public bool Muted { get => _muted; set => _muted = value; }
    public bool Paused { get => _paused; set => _paused = value; }
    public double Speed { get => Volatile.Read(ref _speed); set => Volatile.Write(ref _speed, value); }
    /// <summary>Damit die Oberfläche Bilder eines überholten Laufs verwerfen kann.</summary>
    public int Generation => Volatile.Read(ref _generation);

    public async Task PlayAsync(NvrSession nvr, CameraInfo cam, Lens lens, bool highQuality, IReadOnlyList<Recording> recordings, DateTime start)
    {
        var gen = Interlocked.Increment(ref _generation);
        if (_run is { } old) await old.Cts.CancelAsync(); // nicht im UI-Thread: baut den Decoder ab
        await _switch.WaitAsync();
        try
        {
            // Überholte Aufrufe können erst nach dem neuesten drankommen und dürfen dessen Lauf nicht stoppen.
            if (gen != Generation) return;
            await StopCoreAsync();
            if (gen != Generation) return;
            if (_link?.Session != nvr)
            {
                _link?.Link.Dispose();
                _link = (nvr, nvr.OpenVideoLink());
            }
            var link = _link.Value.Link; // Verbindung bleibt über Sprünge hinweg bestehen
            var run = _run = new Run();
            run.Task = Task.Run(() => RunAsync(run, gen, link, cam, lens, highQuality, recordings, start));
        }
        finally { _switch.Release(); }
    }

    public async Task StopAsync()
    {
        var gen = Interlocked.Increment(ref _generation);
        if (_run is { } old) await old.Cts.CancelAsync(); // nicht im UI-Thread: baut den Decoder ab
        await _switch.WaitAsync();
        try { if (gen == Generation) await StopCoreAsync(); } finally { _switch.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_run is not { } r) return;
        await r.Cts.CancelAsync();
        await r.Task;
        _run = null;
    }

    private async Task RunAsync(Run run, int gen, VideoLink link, CameraInfo cam, Lens lens, bool hq, IReadOnlyList<Recording> recs, DateTime start)
    {
        var ct = run.Cts.Token;
        // Löst einen im Decoder blockierten Push.
        using var reg = ct.Register(() => run.Decoder?.Dispose());
        try
        {
            await FeedAsync(run, gen, link, cam, lens, hq, recs, start, ct);
            run.Decoder?.EndOfStream();
            await run.Show;
            if (!ct.IsCancellationRequested) Ended?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!ct.IsCancellationRequested) Failed?.Invoke(e.Message); }
        finally
        {
            run.Cts.Cancel();
            run.Decoder?.Dispose();
            try { await run.Show; } catch { /* bereits gemeldet */ }
            await run.Sound;
            await link.StopAsync(cam);
        }
    }

    private async Task FeedAsync(Run run, int gen, VideoLink link, CameraInfo cam, Lens lens, bool hq, IReadOnlyList<Recording> recs,
        DateTime start, CancellationToken ct)
    {
        var day = start.Date;
        // HD beginnt am Keyframe nach der angefragten Zeit, die niedrige Qualität ohnehin davor.
        var lead = TimeSpan.FromSeconds(hq ? 2 : 0);
        await foreach (var f in RecordingReader.ReadAsync(link, cam, lens, hq, recs, start, day.AddDays(1), lead, ct))
        {
            var pts = f.Time - day;
            if (pts < TimeSpan.Zero) pts = TimeSpan.Zero;
            if (f.Audio) { run.Audio.Enqueue((f.Data, pts)); continue; }
            if (run.Decoder is null)
            {
                run.Decoder = new Decoder(f.H265);
                ct.ThrowIfCancellationRequested();
                run.Show = Task.Run(() => ShowAsync(run, gen, start - day, ct), CancellationToken.None);
                run.Sound = Task.Run(() => SoundAsync(run, ct), CancellationToken.None);
            }
            if (run.Show.IsFaulted) await run.Show;
            if (run.Decoder.Push(f.Data, pts)) continue;
            ct.ThrowIfCancellationRequested();
            await run.Show; // wirft den eigentlichen Decoderfehler
            throw new InvalidOperationException("Der Decoder nimmt keine Daten mehr an.");
        }
        if (run.Decoder is null) throw new InvalidOperationException("Der NVR hat für diese Zeit kein Video geliefert.");
    }

    /// <summary>Gibt Ton passend zur Uhr des Bildes aus; bei Pause, Stummschaltung oder anderem Tempo ist er still.</summary>
    private async Task SoundAsync(Run run, CancellationToken ct)
    {
        AudioOut? output = null;
        var pushed = TimeSpan.Zero;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (run.Anchor is { } a)
                {
                    var now = a.Pts + (run.Clock.Elapsed - a.Wall) * a.Speed;
                    // 120 ms Vorlauf gleichen den Puffer der Soundausgabe aus.
                    while (run.Audio.TryPeek(out var f) && f.Pts <= now + TimeSpan.FromMilliseconds(120))
                    {
                        run.Audio.TryDequeue(out _);
                        if (Muted || a.Speed != 1 || f.Pts < now - TimeSpan.FromMilliseconds(150)) continue;
                        // Nach einer Unterbrechung hinkt die Soundausgabe sonst über eine Sekunde hinterher.
                        if (output is not null && run.Clock.Elapsed - pushed > TimeSpan.FromMilliseconds(400))
                        {
                            output.Dispose();
                            output = null;
                        }
                        (output ??= new AudioOut()).Push(f.Data);
                        pushed = run.Clock.Elapsed;
                    }
                }
                await Task.Delay(15, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Console.Error.WriteLine($"[Ton] {e.Message}"); } // Bild läuft ohne Ton weiter
        finally { output?.Dispose(); }
    }

    private async Task ShowAsync(Run run, int gen, TimeSpan from, CancellationToken ct)
    {
        try { await ShowCoreAsync(run, gen, from, ct); }
        catch
        {
            run.Decoder!.Dispose(); // weckt einen blockierten Push, damit der Fehler gemeldet wird
            throw;
        }
    }

    private async Task ShowCoreAsync(Run run, int gen, TimeSpan from, CancellationToken ct)
    {
        var (decoder, clock) = (run.Decoder!, run.Clock);
        TimeSpan? anchorPts = null;
        var anchorWall = TimeSpan.Zero;
        var speed = Speed;
        var lastShown = TimeSpan.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var frame = decoder.Pull(out var ended);
            if (frame is null)
            {
                if (ended) return;
                continue;
            }
            // Der Strom beginnt (auch nach einem Neuansetzen) am Keyframe davor. Diese Bilder braucht nur der Decoder;
            // angezeigt würden sie als Rücksprung wirken.
            if (frame.Pts < from) { frame.Dispose(); continue; }
            from = frame.Pts;
            var handed = false;
            void Set(TimeSpan now)
            {
                (anchorPts, anchorWall, speed) = (frame.Pts, now, Speed);
                run.Anchor = new Anchor(now, frame.Pts, speed);
            }
            try
            {
                var first = anchorPts is null;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_paused && !first) // erstes Bild auch im Pausenmodus zeigen
                    {
                        run.Anchor = null;
                        await Task.Delay(30, ct);
                        anchorPts = null;
                        continue;
                    }
                    var now = clock.Elapsed;
                    if (anchorPts is null || speed != Speed) Set(now);
                    var wait = anchorWall + (frame.Pts - anchorPts!.Value) / speed - now;
                    // Lücke zwischen Aufnahmen überspringen oder nach einem Stau neu ansetzen.
                    if (wait > TimeSpan.FromSeconds(1.5) || wait < TimeSpan.FromSeconds(-0.5)) { Set(now); break; }
                    if (wait <= TimeSpan.FromMilliseconds(1)) break;
                    await Task.Delay(wait < TimeSpan.FromMilliseconds(50) ? wait : TimeSpan.FromMilliseconds(50), ct);
                }
                // Bei hohem Tempo reichen rund 60 Bilder pro Sekunde.
                if (!first && clock.Elapsed - lastShown < TimeSpan.FromMilliseconds(14)) continue;
                lastShown = clock.Elapsed;
                if (FrameReady is { } h) { handed = true; h(frame, gen); }
            }
            finally { if (!handed) frame.Dispose(); }
        }
    }

    /// <summary>Beendet die Wiedergabe und trennt die Videoverbindung.</summary>
    public async Task DisconnectAsync()
    {
        await StopAsync();
        _link?.Link.Dispose();
        _link = null;
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}

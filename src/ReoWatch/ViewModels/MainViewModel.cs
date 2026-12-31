using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReoWatch.Controls;
using ReoWatch.Media;
using ReoWatch.Nvr;
using ReoWatch.Settings;

namespace ReoWatch.ViewModels;

public sealed record DayCell(int? Day, bool HasRecordings, bool IsSelected)
{
    public string Text => Day?.ToString() ?? "";
    public bool Enabled => Day is not null;
}

public sealed record EventItem(Detection Detection)
{
    public string Time => Detection.Start.ToString("HH:mm:ss");
    public string Duration => (Detection.End - Detection.Start) is var d && d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds:00} s" : $"{d.Seconds} s";
    public string Title => string.Join(", ", DetectionStyle.All
        .Where(t => Detection.Types.HasFlag(t.Type) && (t.Type != DetectionType.Motion || Detection.Types == DetectionType.Motion)) // Bewegung ist sonst selbstverständlich
        .Select(t => t.Name));
    public IBrush Color => DetectionStyle.All.First(t => Detection.Types.HasFlag(t.Type)).Brush;
}

public sealed partial class TypeFilter(DetectionType type, string name, IBrush brush, Action changed) : ObservableObject
{
    public DetectionType Type => type;
    public string Name => name;
    public IBrush Brush => brush;
    [ObservableProperty] public partial bool IsOn { get; set; } = true;
    [ObservableProperty] public partial int Count { get; set; }
    partial void OnIsOnChanged(bool value) => changed();
}

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly TimeSpan PreRoll = TimeSpan.FromSeconds(3);

    private readonly Player _player = new();
    private NvrSession? _nvr;
    private CancellationTokenSource? _load, _monthLoad, _connect;
    private DecodedFrame? _pendingFrame;
    private int _pendingGeneration;
    private HashSet<int> _recordedDays = [];
    private string? _trusted, _offered;

    internal event Action<DecodedFrame>? ShowFrame;
    public event Action? ClearVideo;

    // Verbindung
    [ObservableProperty] public partial bool IsConnecting { get; set; }
    [ObservableProperty] public partial bool ShowConnect { get; set; } = true;
    [ObservableProperty] public partial string Host { get; set; } = "";
    [ObservableProperty] public partial decimal? Port { get; set; } = 443;
    [ObservableProperty] public partial bool Https { get; set; } = true;
    [ObservableProperty] public partial decimal? MediaPort { get; set; } = 9000;
    [ObservableProperty] public partial string User { get; set; } = "admin";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string? ConnectError { get; set; }
    [ObservableProperty] public partial string? CertificatePrompt { get; set; }

    // Auswahl
    public ObservableCollection<CameraInfo> Cameras { get; } = [];
    public ObservableCollection<DayCell> Days { get; } = [];
    [ObservableProperty] public partial CameraInfo? Camera { get; set; }
    [ObservableProperty] public partial DateTime Date { get; set; } = DateTime.Today;
    [ObservableProperty] public partial DateTime Month { get; set; } = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    // Tagesdaten
    [ObservableProperty] public partial IReadOnlyList<Recording> Recordings { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<Detection> Detections { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<EventItem> Events { get; set; } = [];
    [ObservableProperty] public partial DetectionType VisibleTypes { get; set; }
    [ObservableProperty] public partial EventItem? SelectedEvent { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string? Warning { get; set; }
    public IReadOnlyList<TypeFilter> Filters { get; }

    // Wiedergabe
    [ObservableProperty] public partial TimeSpan? Position { get; set; }
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool HighQuality { get; set; }
    [ObservableProperty] public partial bool HasTwoLenses { get; set; }
    /// <summary>0 = Weitwinkel, 1 = Tele.</summary>
    [ObservableProperty] public partial int LensIndex { get; set; }
    private bool _switchingCamera;
    [ObservableProperty] public partial bool IsFullscreen { get; set; }
    [ObservableProperty] public partial string? VideoMessage { get; set; } = "Ereignis oder Timeline anklicken";
    public double[] Speeds { get; } = [0.5, 1, 2, 4, 8];
    [ObservableProperty] public partial double Speed { get; set; } = 1;

    public string MonthTitle => Month.ToString("MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
    public string DateTitle => Date.ToString("ddd, dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
    public string PositionText => Position is { } p ? p.ToString(@"hh\:mm\:ss") : "--:--:--";
    public string PlayText => IsPaused ? "▶" : "⏸";

    public MainViewModel()
    {
        ExportFolder = "";
        LoadPreferences();
        Filters = DetectionStyle.All.Select(t => new TypeFilter(t.Type, t.Name, t.Brush, ApplyFilter)).ToList();
        ApplyFilter();
        BuildDays();
        _player.FrameReady += OnFrame;
        _player.Failed += m => { Console.Error.WriteLine($"[Fehler] {m}"); Dispatcher.UIThread.Post(() => VideoMessage = m); };
        _player.Ended += () => Dispatcher.UIThread.Post(() => VideoMessage = "Ende der Aufnahmen dieses Tages");
    }

    partial void OnMonthChanged(DateTime value) => OnPropertyChanged(nameof(MonthTitle));
    partial void OnPositionChanged(TimeSpan? value) => OnPropertyChanged(nameof(PositionText));
    partial void OnIsPausedChanged(bool value) { _player.Paused = value; OnPropertyChanged(nameof(PlayText)); }
    partial void OnSpeedChanged(double value) => _player.Speed = value;
    partial void OnHttpsChanged(bool value) => Port = value ? (Port == 80 ? 443 : Port) : (Port == 443 ? 80 : Port);
    partial void OnHighQualityChanged(bool value) { if (Position is { } p && Camera is not null) Seek(p); }
    partial void OnLensIndexChanged(int value) { if (!_switchingCamera && value >= 0) _ = SwitchLensAsync(); }

    private async Task SwitchLensAsync()
    {
        if (_nvr is not { } nvr || Camera is not { } cam || _load is not { } load) return;
        var lens = (Lens)LensIndex;
        try
        {
            var r = await nvr.Http.GetRecordingsAsync(cam.Channel, Date, lens, load.Token);
            if (load.IsCancellationRequested || lens != (Lens)LensIndex) return;
            if (r.Count > 0) Recordings = r; // sonst die Zeiten der anderen Linse weiterverwenden
        }
        catch (OperationCanceledException) { return; }
        catch (NvrException e) { Warn($"Aufnahmen: {e.Message}"); }
        if (Position is { } p) Seek(p);
    }

    partial void OnCameraChanged(CameraInfo? value)
    {
        _switchingCamera = true;
        LensIndex = 0;
        HasTwoLenses = value?.DualLens ?? false;
        _switchingCamera = false;
        if (value is null) return;
        _ = LoadMonthAsync();
        _ = LoadDayAsync();
    }
    partial void OnDateChanged(DateTime value)
    {
        OnPropertyChanged(nameof(DateTitle));
        BuildDays();
        _ = LoadDayAsync();
    }

    // ---- Verbindung ----

    public async Task StartAsync()
    {
        if (AppSettings.Load() is not { } c) return;
        // Https vor Port: der Wechsel setzt sonst den Standardport ein.
        (Host, Https, User, _trusted) = (c.Host, c.Https, c.User, c.Fingerprint);
        (Port, MediaPort) = (c.Port, c.MediaPort);
        try { Password = await Task.Run(() => Secrets.Load(c.Host, c.User)) ?? ""; }
        catch (Exception e) { ConnectError = e.Message; }
        if (Password != "") await ConnectAsync();
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsConnecting) return;
        ConnectError = null;
        CertificatePrompt = null;
        var host = Host.Trim();
        if (host == "" || User == "" || Password == "") { ConnectError = "Adresse, Benutzer und Passwort ausfüllen."; return; }
        IsConnecting = true;
        _connect = new CancellationTokenSource();
        NvrSession? s = null;
        try
        {
            var cfg = new NvrConnection(host, (int)(Port ?? 443), Https, (int)(MediaPort ?? 9000), User.Trim(), _trusted);
            s = new NvrSession(cfg, Password);
            var cams = await s.Http.GetCamerasAsync(_connect.Token);
            await DisconnectAsync();
            _nvr = s;
            s = null;
            foreach (var c in cams) Cameras.Add(c);
            ShowConnect = false;
            Warning = cams.Count == 0 ? "Der NVR meldet keine Kameras." : null;
            Camera = Cameras.FirstOrDefault(c => c.Online) ?? Cameras.FirstOrDefault();
            AppSettings.Save(cfg);
            var pw = Password;
            try { await Task.Run(() => Secrets.Store(cfg.Host, cfg.User, pw)); }
            catch (Exception e) { Warn($"Passwort nicht gespeichert. {e.Message}"); }
        }
        catch (NvrException e) when (e.Kind == NvrErrorKind.UntrustedCertificate)
        {
            _offered = e.Fingerprint;
            CertificatePrompt = _trusted is null
                ? "Der NVR hat ein selbstsigniertes Zertifikat. Das ist bei Reolink üblich."
                : "Achtung: Das Zertifikat hat sich seit der letzten Verbindung geändert.";
            CertificatePrompt += $"\nSHA-256: {string.Join(' ', e.Fingerprint!.Chunk(4).Select(c => new string(c)))}";
        }
        catch (Exception e) when (e is NvrException or OperationCanceledException or UriFormatException or IOException)
        { ConnectError = e.Message; }
        finally
        {
            IsConnecting = false;
            if (s is not null) await s.DisposeAsync();
        }
    }

    [RelayCommand]
    private Task TrustCertificate()
    {
        _trusted = _offered;
        return ConnectAsync();
    }

    [RelayCommand] private void OpenConnect() => ShowConnect = true;
    [RelayCommand] private void CloseConnect() { if (_nvr is not null) ShowConnect = false; }

    public async Task DisconnectAsync()
    {
        _load?.Cancel();
        _monthLoad?.Cancel();
        await CancelExportsAsync();
        await _player.DisconnectAsync();
        ResetVideo();
        Camera = null;
        Cameras.Clear();
        if (_nvr is { } n) { _nvr = null; await n.DisposeAsync(); }
    }

    // ---- Kalender und Tag ----

    [RelayCommand] private Task PreviousMonth() => ChangeMonth(-1);
    [RelayCommand] private Task NextMonth() => ChangeMonth(1);
    [RelayCommand] private void PickDay(DayCell? d) { if (d?.Day is { } n) Date = new DateTime(Month.Year, Month.Month, n); }
    [RelayCommand] private Task Refresh() => Task.WhenAll(LoadMonthAsync(), LoadDayAsync(false));

    private Task ChangeMonth(int by)
    {
        Month = Month.AddMonths(by);
        _recordedDays = [];
        BuildDays();
        return LoadMonthAsync();
    }

    private void BuildDays()
    {
        Days.Clear();
        for (var i = ((int)Month.DayOfWeek + 6) % 7; i > 0; i--) Days.Add(new DayCell(null, false, false));
        for (var d = 1; d <= DateTime.DaysInMonth(Month.Year, Month.Month); d++)
            Days.Add(new DayCell(d, _recordedDays.Contains(d), Month.AddDays(d - 1) == Date));
    }

    private async Task LoadMonthAsync()
    {
        _monthLoad?.Cancel();
        if (_nvr is not { } nvr || Camera is not { } cam) return;
        var ct = (_monthLoad = new CancellationTokenSource()).Token;
        try
        {
            var days = await nvr.Http.GetRecordedDaysAsync(cam.Channel, Month.Year, Month.Month, ct);
            if (ct.IsCancellationRequested) return;
            _recordedDays = days;
            BuildDays();
        }
        catch (OperationCanceledException) { }
        catch (NvrException e) { Warn($"Kalender: {e.Message}"); }
    }

    private async Task LoadDayAsync(bool reset = true)
    {
        _load?.Cancel();
        if (_nvr is not { } nvr || Camera is not { } cam) return;
        var ct = (_load = new CancellationTokenSource()).Token;
        if (reset)
        {
            Recordings = [];
            Detections = [];
            ApplyFilter();
            ResetVideo();
            _ = _player.StopAsync();
        }
        IsLoading = true;
        Warning = null;
        var day = Date;
        var rec = nvr.Http.GetRecordingsAsync(cam.Channel, day, (Lens)LensIndex, ct);
        var det = Task.Run(() => nvr.GetDetectionsAsync(cam, day, ct));
        try
        {
            var r = await rec;
            if (!ct.IsCancellationRequested) Recordings = r;
        }
        catch (OperationCanceledException) { }
        catch (NvrException e) { if (!ct.IsCancellationRequested) Warn($"Aufnahmen: {e.Message}"); }
        try
        {
            var d = await det;
            if (!ct.IsCancellationRequested) { Detections = d; ApplyFilter(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is NvrException or BaichuanStatusException or System.Xml.XmlException)
        { if (!ct.IsCancellationRequested) Warn($"Ereignisse: {e.Message}"); }
        if (ct.IsCancellationRequested) return;
        IsLoading = false;
        if (!HasTwoLenses && LensIndex == 0)
        {
            try { if (await nvr.Http.HasSecondLensAsync(cam.Channel, day, Recordings, ct) && !ct.IsCancellationRequested) HasTwoLenses = true; }
            catch (OperationCanceledException) { return; }
        }
        Console.Error.WriteLine($"[Tag] Kanal {cam.Channel}: {Recordings.Count} Aufnahmen, {Detections.Count} Ereignisse, zweite Linse: {(cam.DualLens ? "gemeldet" : HasTwoLenses ? "über Suche erkannt" : "nein")}");
    }

    private void Warn(string s) => Warning = Warning is { } w && !w.Contains(s) ? $"{w}\n{s}" : s;

    private void ApplyFilter()
    {
        VisibleTypes = Filters?.Where(f => f.IsOn).Aggregate(DetectionType.None, (a, f) => a | f.Type) ?? DetectionType.None;
        Events = Detections.Where(d => (d.Types & VisibleTypes) != 0).Select(d => new EventItem(d)).ToList();
        foreach (var f in Filters ?? []) f.Count = Detections.Count(d => d.Types.HasFlag(f.Type));
    }

    // ---- Wiedergabe ----

    private void ResetVideo()
    {
        Position = null;
        ClearRange();
        SelectedEvent = null;
        VideoMessage = "Ereignis oder Timeline anklicken";
        ClearVideo?.Invoke();
    }

    public void Seek(TimeSpan t)
    {
        if (_nvr is not { } nvr || Camera is not { } cam) return;
        t = TimeSpan.FromSeconds(Math.Clamp(Math.Floor(t.TotalSeconds), 0, 86399));
        Position = t;
        var start = Date + t;
        if (!Recordings.Any(r => r.End > start)) { VideoMessage = "Ab hier gibt es keine Aufnahme"; return; }
        VideoMessage = "Lädt …";
        _ = _player.PlayAsync(nvr, cam, (Lens)LensIndex, HighQuality, Recordings, start);
    }

    public void JumpTo(EventItem e)
    {
        SelectedEvent = e;
        IsPaused = false;
        // Vorlauf, aber nicht vor den Beginn der Aufnahme.
        var t = e.Detection.Start - PreRoll;
        if (t < Date) t = Date;
        Seek(t - Date);
    }

    [RelayCommand] private void DismissWarning() => Warning = null;
    [RelayCommand] private void TogglePlay() { if (Position is not null) IsPaused = !IsPaused; }
    [RelayCommand] private void Back() { if (Position is { } p) Seek(p - TimeSpan.FromSeconds(10)); }
    [RelayCommand] private void Forward() { if (Position is { } p) Seek(p + TimeSpan.FromSeconds(10)); }
    [RelayCommand] private void NextEvent() => Step(1);
    [RelayCommand] private void PreviousEvent() => Step(-1);
    [RelayCommand] private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;

    private void Step(int dir)
    {
        if (Events.Count == 0) return;
        var now = Date + (Position ?? (dir > 0 ? TimeSpan.Zero : TimeSpan.FromDays(1)));
        EventItem? target;
        // Solange das gewählte Ereignis läuft, zählt die Liste; sonst die Abspielposition.
        if (SelectedEvent is { } s && now >= s.Detection.Start - 2 * PreRoll && now <= s.Detection.End + PreRoll
            && Events.ToList().IndexOf(s) is var i and >= 0)
            target = Events.ElementAtOrDefault(i + dir);
        else target = dir > 0 ? Events.FirstOrDefault(e => e.Detection.Start > now) : Events.LastOrDefault(e => e.Detection.Start < now);
        if (target is not null) JumpTo(target);
    }

    private void OnFrame(DecodedFrame frame, int generation)
    {
        _pendingGeneration = generation;
        var old = Interlocked.Exchange(ref _pendingFrame, frame);
        if (old is not null) { old.Dispose(); return; } // Oberfläche kommt nicht nach: nur das neueste Bild zeigen
        Dispatcher.UIThread.Post(() =>
        {
            using var f = Interlocked.Exchange(ref _pendingFrame, null);
            if (f is null || _pendingGeneration != _player.Generation) return;
            Position = f.Pts;
            VideoMessage = null;
            ShowFrame?.Invoke(f);
        }, DispatcherPriority.Render);
    }
}

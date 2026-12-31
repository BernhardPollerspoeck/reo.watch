using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReoWatch.Media;
using ReoWatch.Nvr;
using ReoWatch.Settings;

namespace ReoWatch.ViewModels;

public sealed partial class ExportJob(string title, string folder, Func<string, IProgress<double>, CancellationToken, Task> run, Func<string> path) : ObservableObject
{
    private readonly CancellationTokenSource _cts = new();
    public string Title => title;
    public string Folder => folder;
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Wartet";
    [ObservableProperty] public partial bool IsActive { get; set; } = true;

    internal async Task RunAsync()
    {
        if (_cts.IsCancellationRequested) return;
        try
        {
            Status = "Läuft";
            Directory.CreateDirectory(folder);
            var target = path();
            // Höchstens rund 10 Meldungen pro Sekunde an die Oberfläche.
            var next = 0L;
            var progress = new Sink(v =>
            {
                if (v < 1 && Environment.TickCount64 < next) return;
                next = Environment.TickCount64 + 100;
                Dispatcher.UIThread.Post(() => { Progress = v; if (IsActive) Status = $"{v:P0}"; });
            });
            await Task.Run(() => run(target, progress, _cts.Token));
            Status = $"Fertig, {new FileInfo(target).Length / 1e6:0.#} MB";
        }
        catch (OperationCanceledException) { Status = "Abgebrochen"; }
        catch (Exception e)
        {
            Status = e.Message;
            Console.Error.WriteLine($"[Export] {e}");
        }
        IsActive = false;
    }

    [RelayCommand]
    public void Cancel()
    {
        _cts.Cancel();
        if (Status != "Wartet") return;
        Status = "Abgebrochen";
        IsActive = false;
    }

    private sealed class Sink(Action<double> report) : IProgress<double> { public void Report(double v) => report(v); }
}

public sealed partial class MainViewModel
{
    private Task _queue = Task.CompletedTask;

    [ObservableProperty] public partial bool ShowExport { get; set; }
    [ObservableProperty] public partial TimeSpan? ExportStart { get; set; }
    [ObservableProperty] public partial TimeSpan? ExportEnd { get; set; }
    [ObservableProperty] public partial decimal? ExportPreRoll { get; set; }
    [ObservableProperty] public partial decimal? ExportPostRoll { get; set; }
    [ObservableProperty] public partial string ExportFolder { get; set; }
    [ObservableProperty] public partial bool IsMuted { get; set; }
    public ObservableCollection<ExportJob> Jobs { get; } = [];
    public bool HasActiveJobs => Jobs.Any(j => j.IsActive);

    public string ExportText => (ExportStart, ExportEnd) switch
    {
        ({ } a, { } b) when b > a => $@"{a:hh\:mm\:ss} bis {b:hh\:mm\:ss}  ({(int)(b - a).TotalMinutes} min {(b - a).Seconds} s)",
        ({ } a, null) => $@"ab {a:hh\:mm\:ss}, Ende fehlt",
        (null, { } b) => $@"bis {b:hh\:mm\:ss}, Start fehlt",
        _ => "Start und Ende setzen oder ✂ bei einem Ereignis anklicken"
    };

    private void LoadPreferences()
    {
        var p = Preferences.Load();
        ExportFolder = p.ExportFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos, Environment.SpecialFolderOption.DoNotVerify), "Reo Watch");
        (ExportPreRoll, ExportPostRoll, IsMuted) = (p.PreRoll, p.PostRoll, p.Muted);
    }

    public void SavePreferences() => new Preferences(ExportFolder, (int)(ExportPreRoll ?? 5), (int)(ExportPostRoll ?? 5), IsMuted).Save();

    partial void OnIsMutedChanged(bool value)
    {
        _player.Muted = value;
        OnPropertyChanged(nameof(SoundText));
    }
    public string SoundText => IsMuted ? "🔇" : "🔊";

    partial void OnExportStartChanged(TimeSpan? value) => RangeChanged();
    partial void OnExportEndChanged(TimeSpan? value) => RangeChanged();
    private void RangeChanged()
    {
        if (ExportStart is not null || ExportEnd is not null) ShowExport = true;
        OnPropertyChanged(nameof(ExportText));
        ExportCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void ToggleMute() => IsMuted = !IsMuted;
    [RelayCommand] private void ToggleExport() => ShowExport = !ShowExport;
    [RelayCommand] private void ClearRange() => (ExportStart, ExportEnd) = (null, null);

    [RelayCommand]
    private void MarkStart()
    {
        if (Position is not { } p) return;
        if (ExportEnd <= p) ExportEnd = null;
        ExportStart = p;
    }

    [RelayCommand]
    private void MarkEnd()
    {
        if (Position is not { } p) return;
        if (ExportStart >= p) ExportStart = null;
        ExportEnd = p;
    }

    [RelayCommand]
    private void UseEvent(EventItem? e)
    {
        if (e is null) return;
        var a = e.Detection.Start - Date - TimeSpan.FromSeconds((double)(ExportPreRoll ?? 0));
        var b = e.Detection.End - Date + TimeSpan.FromSeconds((double)(ExportPostRoll ?? 0));
        ExportStart = a < TimeSpan.Zero ? TimeSpan.Zero : a;
        ExportEnd = b > TimeSpan.FromSeconds(86399) ? TimeSpan.FromSeconds(86399) : b;
    }

    private bool CanExport() => _nvr is not null && Camera is not null && ExportStart is { } a && ExportEnd is { } b && b > a;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void Export()
    {
        if (_nvr is not { } nvr || Camera is not { } cam || ExportStart is not { } a || ExportEnd is not { } b) return;
        var (start, end, lens, recs, folder) = (Date + a, Date + b, (Lens)LensIndex, Recordings, ExportFolder);
        var job = new ExportJob($"{cam.Name}{(lens == Lens.Tele ? " (Tele)" : "")}, {start:dd.MM. HH:mm:ss} bis {end:HH:mm:ss}", folder,
            (path, progress, ct) => ClipExporter.ExportAsync(nvr, cam, lens, recs, start, end, path, progress, ct),
            () => ClipExporter.FreePath(folder, cam, lens, start, end));
        Jobs.Insert(0, job);
        SavePreferences();
        _queue = RunNextAsync(_queue, job);
    }

    private static async Task RunNextAsync(Task previous, ExportJob job)
    {
        await previous;
        await job.RunAsync();
    }

    [RelayCommand]
    private void ClearJobs()
    {
        foreach (var j in Jobs.Where(j => !j.IsActive).ToList()) Jobs.Remove(j);
    }

    private Task CancelExportsAsync()
    {
        foreach (var j in Jobs.Where(j => j.IsActive)) j.Cancel();
        return _queue;
    }
}

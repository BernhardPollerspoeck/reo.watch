using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ReoWatch.ViewModels;

namespace ReoWatch.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;

    public MainWindow()
    {
        InitializeComponent();
        Line.SeekRequested += t => _vm?.Seek(t);
        EventList.Tapped += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<Button>(true) is not null) return; // Exportknopf der Zeile
            if ((e.Source as Control)?.DataContext is EventItem item) _vm?.JumpTo(item);
        };
        Video.DoubleTapped += (_, _) => _vm?.ToggleFullscreenCommand.Execute(null);
        // Vor den Steuerelementen abfangen, sonst wandern Pfeiltasten in die Listen.
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainViewModel vm || _vm == vm) return;
        _vm = vm;
        vm.ShowFrame += Video.Show;
        vm.ClearVideo += Video.Clear;
        vm.PropertyChanged += (_, a) =>
        {
            if (a.PropertyName == nameof(vm.IsFullscreen)) WindowState = vm.IsFullscreen ? WindowState.FullScreen : WindowState.Normal;
            if (a.PropertyName == nameof(vm.SelectedEvent) && vm.SelectedEvent is { } s) EventList.ScrollIntoView(s);
        };
    }

    private async void PickFolder(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var start = Directory.Exists(_vm.ExportFolder) ? await StorageProvider.TryGetFolderFromPathAsync(_vm.ExportFolder) : null;
        var r = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Zielordner für Clips", SuggestedStartLocation = start });
        if (r.Count == 0 || r[0].TryGetLocalPath() is not { } path) return;
        _vm.ExportFolder = path;
        _vm.SavePreferences();
    }

    private async void OpenFolder(object? sender, RoutedEventArgs e)
    {
        var path = _vm?.Jobs.FirstOrDefault()?.Folder;
        if (Directory.Exists(path)) await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_vm is not { ShowConnect: false } vm || e.KeyModifiers != KeyModifiers.None || e.Source is TextBox) return;
        System.Windows.Input.ICommand? c = e.Key switch
        {
            Key.Space => vm.TogglePlayCommand,
            Key.Left => vm.BackCommand,
            Key.Right => vm.ForwardCommand,
            Key.N => vm.NextEventCommand,
            Key.P => vm.PreviousEventCommand,
            Key.M => vm.ToggleMuteCommand,
            Key.I => vm.MarkStartCommand,
            Key.O => vm.MarkEndCommand,
            Key.F => vm.ToggleFullscreenCommand,
            Key.Escape when vm.IsFullscreen => vm.ToggleFullscreenCommand,
            _ => null
        };
        if (c is null) return;
        c.Execute(null);
        e.Handled = true;
    }
}

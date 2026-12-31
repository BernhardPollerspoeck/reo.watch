using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ReoWatch.ViewModels;
using ReoWatch.Views;

namespace ReoWatch;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            window.Opened += async (_, _) => await vm.StartAsync();
            bool closing = false, warned = false;
            window.Closing += async (_, e) =>
            {
                if (closing) return;
                if (vm.HasActiveJobs && !warned)
                {
                    (warned, e.Cancel) = (true, true);
                    vm.Warning = "Es läuft noch ein Export. Fenster nochmals schließen, um ihn abzubrechen.";
                    return;
                }
                vm.SavePreferences();
                (closing, e.Cancel) = (true, true); // erst Strom beenden und beim NVR abmelden
                window.Hide();
                await Task.WhenAny(vm.DisconnectAsync(), Task.Delay(3000));
                window.Close();
            };
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}

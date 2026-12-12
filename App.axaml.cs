using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Gekpull.ViewModels;
using Gekpull.Views;

namespace Gekpull;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
            // The write log is an app setting: it stays on across workspaces and restarts until turned off
            var settings = Gekpull.Services.AppSettings.Load();
            if (settings.WriteLogPath is { } logPath)
                vm.StartWriteLog(logPath);
            vm.WriteLogChanged += (_, path) => (settings = settings with { WriteLogPath = path }).Save();
            _ = vm.StartMcpAsync(); // in-app MCP server on 127.0.0.1 (see Mcp/)
            _ = vm.CheckForUpdatesOnStartAsync(); // installed app only: GitHub Releases via Velopack
            // `Gekpull path/to/plant.gekpull.json` opens that workspace
            if (desktop.Args is [var file, ..] && System.IO.File.Exists(file))
                _ = vm.LoadWorkspaceAsync(file);
            // Stop polling and close the serial port on exit.
            desktop.Exit += (_, _) => vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
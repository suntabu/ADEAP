using System;
using Avalonia;

namespace AdeapEditor.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => args switch
    {
        ["--check-offline"] => OfflineDemo.CheckDistribution(),
        ["--task-replay", .. var command] => Adeap.TaskReplay.ReplayCommand.Run(command),
        ["--check-engine"] => DevelopmentService.CheckDistributionAsync().GetAwaiter().GetResult(),
        _ => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args)
    };

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}

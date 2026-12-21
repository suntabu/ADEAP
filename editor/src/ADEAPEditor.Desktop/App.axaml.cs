using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AdeapEditor.Desktop;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        L10n.Apply(this, L10n.Language);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            string[]? arguments = desktop.Args;
            if (arguments is { Length: 1 })
            {
                window.Opened += async (_, _) => await window.OpenPathAsync(arguments[0]);
            }
            else
            {
                window.Opened += (_, _) => window.ShowHome(false);
            }
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}

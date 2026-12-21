using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace AdeapEditor.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly AdeapEditorViewModel _model = new();
    private bool _promptOpen;
    private bool _closeApproved;

    public MainWindow() : this(usePersistentRecentEntries: true) { }

    internal MainWindow(bool usePersistentRecentEntries)
    {
        InitializeComponent();
        this.FindControl<AdeapEditorView>("EditorView")!.DataContext = _model;
        Demo.Initialize(_model, ShowEditor);
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_model.CanOpen)) NewProject.IsEnabled = _model.CanOpen;
        };
        if (usePersistentRecentEntries) Opened += async (_, _) => await _model.LoadRecentEntriesAsync();
        Closing += ConfirmClose;
        Closed += (_, _) => _model.Dispose();
    }

    internal Task OpenPathAsync(string path) => _model.OpenPathAsync(path);

    internal void ShowHome(bool health)
    {
        EditorView.IsVisible = false;
        Demo.IsVisible = true;
        Demo.ShowSection(health);
        UpdateNavigation();
    }

    private void ShowEditor()
    {
        Demo.IsVisible = false;
        EditorView.IsVisible = true;
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        HomeButton.Classes.Set("accent", Demo.IsVisible && !Demo.EnvironmentSelected);
        EditorButton.Classes.Set("accent", EditorView.IsVisible);
        HealthButton.Classes.Set("accent", Demo.IsVisible && Demo.EnvironmentSelected);
    }

    private void OnNew(object? sender, RoutedEventArgs args) => OpenNewProject();

    internal async void OpenNewProject()
    {
        if (!_model.CanOpen) return;
        if (await new NewProjectWindow().ShowDialog<string?>(this) is not { } path) return;
        ShowEditor();
        await _model.OpenPathAsync(path);
    }

    private void OnHome(object? sender, RoutedEventArgs args) => ShowHome(false);
    private void OnHealth(object? sender, RoutedEventArgs args) => ShowHome(true);
    private void OnEditor(object? sender, RoutedEventArgs args) => ShowEditor();

    private void OnSwitchLanguage(object? sender, RoutedEventArgs args)
    {
        if (Application.Current is { } application)
        {
            string language = L10n.Language == "zh-CN" ? "en-US" : "zh-CN";
            L10n.Apply(application, language);
            _model.RefreshLocalization();
            Demo.RefreshLanguage();
        }
    }

    private async void ConfirmClose(object? sender, WindowClosingEventArgs args)
    {
        if (_closeApproved || (!_model.IsBusy && !_model.IsDirty)) return;
        args.Cancel = true;
        if (_model.IsBusy || _promptOpen) return;

        _promptOpen = true;
        try
        {
            var message = new TextBlock
            {
                Text = L10n.T("Localization.Adeap.CloseDraftMessage"),
                TextWrapping = TextWrapping.Wrap
            };
            var cancel = new Button { Content = L10n.T("Localization.Adeap.KeepEditing"), IsDefault = true, IsCancel = true };
            var discard = new Button { Content = L10n.T("Localization.Adeap.CloseWithoutSaving") };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            actions.Children.Add(cancel);
            actions.Children.Add(discard);
            var content = new StackPanel { Margin = new Thickness(18), Spacing = 16 };
            content.Children.Add(message);
            content.Children.Add(actions);
            var dialog = new Window
            {
                Title = L10n.T("Localization.Adeap.Modified"),
                Content = content,
                SizeToContent = SizeToContent.Height,
                Width = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false,
                ShowInTaskbar = false
            };
            cancel.Click += (_, _) => dialog.Close(false);
            discard.Click += (_, _) => dialog.Close(true);
            dialog.Opened += (_, _) => cancel.Focus();

            if (!await dialog.ShowDialog<bool>(this)) return;
            _closeApproved = true;
            Close();
        }
        finally
        {
            _promptOpen = false;
        }
    }
}

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AdeapEditor.Desktop;

public sealed partial class DemoPanel : UserControl
{
    private AdeapEditorViewModel _model = null!;
    private Action _showEditor = null!;
    private int _version;
    private bool _opening;
    private bool _tampered;
    internal bool EnvironmentSelected => Health.IsVisible;
    internal Task Pending { get; private set; } = Task.CompletedTask;
    private static string T(string key) => L10n.T("Localization.Adeap.Demo" + key);

    public DemoPanel() => InitializeComponent();

    internal void Initialize(AdeapEditorViewModel model, Action showEditor)
    {
        _model = model;
        _showEditor = showEditor;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.CanOpen)) UpdateProjects();
        };
        UpdateProjects();
    }

    private void OnFirstAgent(object? sender, RoutedEventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window) window.OpenNewProject();
    }

    private void UpdateProjects()
    {
        FirstAgent.IsEnabled = Projects.IsEnabled = OpenOrders.IsEnabled = Compare.IsEnabled = !_opening && _model.CanOpen;
        ProjectStatus.IsVisible = !Projects.IsEnabled;
        ProjectStatus.Text = T(_opening ? "Opening" : "Finish");
    }

    internal void ShowSection(bool health)
    {
        Health.IsVisible = health;
        Lab.IsVisible = !health;
        UpdateProjects();
        if (health) Pending = InspectAsync();
        else if (Scenarios.SelectedIndex < 0) Scenarios.SelectedIndex = 0;
        else Pending = RunAsync(false);
    }

    internal void RefreshLanguage()
    {
        if (!IsVisible) return;
        UpdateProjects();
        Pending = Health.IsVisible ? InspectAsync() : RunAsync(_tampered);
    }

    private void SelectScenario(object? sender, SelectionChangedEventArgs args) => Pending = RunAsync(false);
    private void ReplayClick(object? sender, RoutedEventArgs args) => Pending = RunAsync(false);
    private void TamperClick(object? sender, RoutedEventArgs args) => Pending = RunAsync(!_tampered);

    private async Task RunAsync(bool edit)
    {
        int index = Scenarios.SelectedIndex;
        if (index < 0) return;
        int version = ++_version;
        _tampered = edit;
        Agreement.Text = "";
        CrossCheck.IsEnabled = false;
        Verdict.Text = T("Checking");
        Reason.Text = Evidence.Text = "";
        Recheck.IsEnabled = Tamper.IsEnabled = false;
        var outcome = await Task.Run(() => OfflineDemo.Run(index, edit));
        if (version != _version || index != Scenarios.SelectedIndex) return;
        Verdict.Text = T("Result" + outcome.Verdict);
        VerdictCard.Background = Brush.Parse(outcome.Verdict switch
        {
            "pass" => "#2231B477",
            "fail" => "#25D65242",
            _ => "#29CC9710"
        });
        Reason.Text = T(outcome.Detail) + (outcome.Matches ? "" : " " + T("Restore"));
        Evidence.Text = outcome.Json.Length == 0 ? T("NoPreview") : outcome.Json;
        Tamper.Content = T(edit ? "Reset" : "Tamper");
        Tamper.IsVisible = index < 2;
        Tamper.IsEnabled = edit || outcome.Matches;
        Recheck.IsEnabled = true;
        CrossCheck.IsEnabled = !edit && outcome.Matches;
    }

    private async void CompareEvidence(object? sender, RoutedEventArgs args)
    {
        int index = Scenarios.SelectedIndex;
        int version = ++_version;
        CrossCheck.IsEnabled = false;
        Agreement.Text = T("Checking");
        try
        {
            bool ok = await DevelopmentService.CompareDemoAsync(index);
            if (version == _version) Agreement.Text = T(ok ? "Agreed" : "Disagree");
        }
        catch (Exception error)
        {
            Trace.TraceError($"Compare example: {error.GetType().Name}: {error.Message}");
            if (version == _version) Agreement.Text = T("EngineError");
        }
        finally
        {
            if (version == _version) CrossCheck.IsEnabled = true;
        }
    }

    private async void OpenEvidence(object? sender, RoutedEventArgs args)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        try
        {
            var folder = await owner.StorageProvider.TryGetFolderFromPathAsync(new Uri(OfflineDemo.Root));
            if (folder != null && await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder.Path.LocalPath))) return;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or NotSupportedException)
        {
            Trace.TraceWarning($"Open example directory: {error.Message}");
        }
        Reason.Text = T("Restore");
    }

    private async void OpenExample(object? sender, RoutedEventArgs args) =>
        await (Pending = OpenAsync((sender as Button)?.Tag as string ?? (sender == OpenUnity ? "Unity" : "Orders"), sender == Compare));

    private async Task OpenAsync(string example, bool compare)
    {
        if (_opening || !_model.CanOpen || TopLevel.GetTopLevel(this) is not Window owner) return;
        long version = _model.DocumentVersion;
        _opening = true;
        UpdateProjects();
        try
        {
            string path = await Task.Run(() => OfflineDemo.CreateWorkspace(example));
            if (!_model.CanOpen || _model.DocumentVersion != version || !IsVisible || !Lab.IsVisible) return;
            await _model.OpenPathAsync(path);
            if (!IsVisible || !Lab.IsVisible) return;
            _showEditor();
            if (compare && _model.GetSnapshotComparison() is { } comparison)
                await new EditorDiffWindow(comparison).ShowDialog(owner);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Trace.TraceError($"Open demo: {error.GetType().Name}: {error.Message}");
            _opening = false;
            UpdateProjects();
            ProjectStatus.IsVisible = true;
            ProjectStatus.Text = T("WriteError");
        }
        finally
        {
            if (_opening)
            {
                _opening = false;
                UpdateProjects();
            }
        }
    }

    private void CheckEnvironment(object? sender, RoutedEventArgs args) => Pending = InspectAsync();

    private async Task InspectAsync()
    {
        int version = ++_version;
        Readiness.Text = T("Checking");
        Availability.Text = "";
        Checks.Children.Clear();
        Checks.RowDefinitions.Clear();
        var info = await Task.Run(OfflineDemo.Inspect);
        if (version != _version) return;
        Readiness.Text = T(info.Evidence && info.Writable ? "Ready" : "Limited");
        Availability.Text = (!info.Evidence ? T("Restore") + " " : "") + (!info.Writable ? T("WriteError") + " " : "")
            + T(info.Portable ? "Portable" : "Source");
        void Row(string key, bool ok)
        {
            int row = Checks.RowDefinitions.Count;
            Checks.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var title = new TextBlock { Text = T(key), FontWeight = FontWeight.SemiBold };
            var result = new TextBlock { Text = T(ok ? "Found" : key + "Hint"), TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(title, row);
            Grid.SetRow(result, row);
            Grid.SetColumn(result, 1);
            Checks.Children.Add(title);
            Checks.Children.Add(result);
        }
        if (info.Portable)
        {
            Row("BundledPython", info.Python);
            Row("Engine", info.Packages);
        }
        else
        {
            Row("Checkout", info.Source);
            Row("Sdk", info.Sdk);
            Row("Python", info.Python);
            Row("Packages", info.Packages);
        }
        Row("UnityPath", info.Unity);
        Row("PowerShell", info.PowerShell);
    }
}

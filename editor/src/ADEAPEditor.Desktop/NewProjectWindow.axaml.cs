using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AdeapEditor.Desktop;

public sealed partial class NewProjectWindow : Window
{
    private static readonly string[] Types = ["decision", "group", "general", "research-report", "super-agent", "memory-agent"];
    private static string T(string key) => L10n.T("Localization.Adeap.New" + key);
    private bool _saving;

    public NewProjectWindow()
    {
        InitializeComponent();
        ParentFolder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ADEAPEditor", "Projects");
        ProjectType.ItemsSource = Types.Select(k => T(k)).ToArray();
        ProjectType.SelectionChanged += (_, _) =>
        {
            if (ProjectType.SelectedIndex < 0) return;
            Hint.Text = T(ProjectType.SelectedIndex switch { 0 => "DecisionHint", 1 => "GroupHint", _ => "DraftHint" });
            if (string.IsNullOrWhiteSpace(ProjectName.Text) || Types.Any(t => T(t) == ProjectName.Text))
                ProjectName.Text = T(Types[ProjectType.SelectedIndex]);
        };
        ProjectType.SelectedIndex = 0;
        Closing += (_, e) => e.Cancel = _saving;
    }

    private async void Browse(object? sender, RoutedEventArgs args)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions());
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) ParentFolder.Text = path;
    }

    private async void OnCreate(object? sender, RoutedEventArgs args)
    {
        if (_saving || ProjectType.SelectedIndex < 0) return;
        string name = ProjectName.Text?.Trim() ?? "";
        if (name.Length == 0) { Status.Text = T("Empty"); return; }
        string folder = ParentFolder.Text!;
        string kind = Types[ProjectType.SelectedIndex];
        _saving = true;
        Create.IsEnabled = Fields.IsEnabled = false;
        Status.Text = T("Working");
        string? path = null;
        try
        {
            await Task.Run(() => Directory.CreateDirectory(folder));
            var created = await new DevelopmentService(folder).InvokeAsync("create", JsonSerializer.Serialize(new { kind, name }));
            path = created.GetProperty("entry").GetString();
        }
        catch (Exception error)
        {
            Status.Text = T("Failed") + " " + error.Message;
        }
        finally
        {
            _saving = false;
            Create.IsEnabled = Fields.IsEnabled = true;
        }
        if (path != null) Close(path);
    }
}

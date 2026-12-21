using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Xunit;

namespace AdeapEditor.Tests;

[Collection("Editor UI")]
public sealed class AdeapRecentFlyoutTests(EditorUiFixture fixture)
{
    [Fact]
    public async Task Recent_flyout_lists_opened_files_and_clicking_a_row_reopens_it()
    {
        var directory = Directory.CreateTempSubdirectory("adeap-recent-flyout-");
        try
        {
            string first = Path.Combine(directory.FullName, "first.json");
            string second = Path.Combine(directory.FullName, "second.json");
            const string source = """
                {"protocolVersion":"0.7","kind":"AgentDefinition"}
                """;
            await File.WriteAllTextAsync(first, source);
            await File.WriteAllTextAsync(second, source);

            await fixture.Session.Dispatch(async () =>
            {
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 980, Height = 560 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                var model = Assert.IsType<AdeapEditorViewModel>(view.DataContext);
                try
                {
                    window.Show();
                    await model.LoadRecentEntriesAsync(new AdeapRecentStore(Path.Combine(directory.FullName, "recent.json")));
                    await window.OpenPathAsync(first);
                    await window.OpenPathAsync(second);
                    await PumpAsync();
                    Assert.Equal(second, model.DocumentPath);

                    var recent = view.FindControl<Button>("RecentOpenButton")!;
                    var flyout = Assert.IsType<Flyout>(recent.Flyout);
                    Click(recent);
                    await PumpAsync();
                    Assert.True(flyout.IsOpen);

                    var content = Assert.IsType<StackPanel>(flyout.Content);
                    var entries = Assert.Single(content.GetVisualDescendants().OfType<ItemsControl>());
                    Assert.Equal(new[] { second, first }, entries.Items.Cast<EditorRecentEntry>().Select(entry => entry.Path));
                    var row = Assert.Single(entries.GetVisualDescendants().OfType<Button>(),
                        button => button.DataContext is EditorRecentEntry entry && entry.Path == first);
                    Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), title =>
                        title.Text == Path.GetFileName(first) &&
                        title.TextDecorations?.Any(decoration => decoration.Location == TextDecorationLocation.Underline) == true);
                    Click(row);

                    await Assert.IsAssignableFrom<Task>(model.OpenRecentCommand.ExecutionTask);
                    Assert.Equal(first, model.DocumentPath);
                    Assert.False(flyout.IsOpen);
                }
                finally
                {
                    window.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        var target = TopLevel.GetTopLevel(button)!;
        Point center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), target)!.Value;
        target.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        target.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
    }

    private static async Task PumpAsync()
    {
        for (int index = 0; index < 8; index++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
    }
}

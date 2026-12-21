using AdeapEditor.Desktop;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Xunit;

namespace AdeapEditor.Tests;

[Collection("Editor UI")]
public sealed class OfflineDemoTests(EditorUiFixture fixture)
{
    [Theory]
    [InlineData("decision")]
    [InlineData("group")]
    public async Task Generated_manifest_opens_for_evaluation(string kind)
    {
        using var work = new OfflineDemo.DemoScratch();
        var created = await new DevelopmentService(work.Path).InvokeAsync("create",
            System.Text.Json.JsonSerializer.Serialize(new { kind, name = "First agent" }));
        string path = created.GetProperty("entry").GetString()!;
        await fixture.Session.Dispatch(async () =>
        {
            using var model = new AdeapEditorViewModel();
            await model.OpenPathAsync(path);
            await model.PreviewTask;
            Assert.False(model.HasPackageIssues, string.Join("\n", model.PackageIssues));
            Assert.False(model.IsReadOnly);
            Assert.True(model.CanEvaluate);
            Assert.Equal(path, model.DevelopmentManifest);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task New_project_separates_runnable_templates_from_drafts()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var dialog = new NewProjectWindow();
            dialog.Show();
            try
            {
                var chooser = dialog.FindControl<ComboBox>("ProjectType")!;
                Assert.Equal(6, chooser.ItemCount);
                Assert.Equal(0, chooser.SelectedIndex);
                dialog.FindControl<TextBox>("ParentFolder")!.Text = "%LOCALAPPDATA%\\ADEAPEditor\\Projects";
                await Capture(dialog, "new-project");
                chooser.SelectedIndex = 5;
                Assert.Equal(L10n.T("Localization.Adeap.NewDraftHint"), dialog.FindControl<TextBlock>("Hint")!.Text);
                chooser.SelectedIndex = 1;
                Assert.Equal(L10n.T("Localization.Adeap.NewGroupHint"), dialog.FindControl<TextBlock>("Hint")!.Text);
            }
            finally { dialog.Close(); }
            return true;
        }, CancellationToken.None);
    }

    private sealed class CaseService : IDevelopmentService
    {
        public string? Saved;
        public Task<System.Text.Json.JsonElement> InvokeAsync(string action, string? value = null,
            IReadOnlyDictionary<string, string>? resources = null)
        {
            Assert.Equal("save-cases", action);
            Saved = value;
            return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(new { count = 1 }));
        }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task Edit_cases_without_json_and_handle_invalid_or_stale_rows(string language)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var previous = L10n.Language;
            L10n.Apply(Application.Current!, language);
            var service = new CaseService();
            var data = System.Text.Json.JsonSerializer.SerializeToElement(new {
                source = """[{"id":"Q1","text":"Borrow a book","expected":"obsolete"}]""",
                revision = "test", choiceIds = new[] { "loan", "other" }
            });
            var dialog = new CaseEditorWindow(data, service);
            try
            {
                dialog.Show();
                var rows = dialog.FindControl<StackPanel>("Rows")!;
                var json = dialog.FindControl<TextBox>("Source")!;
                void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                void Act(string name) => Click(dialog.FindControl<Button>(name)!);
                T Cell<T>(int row, int col) where T : Control => (T)((Grid)rows.Children[row]).Children[col];
                Assert.True(dialog.FindControl<Grid>("Table")!.IsVisible);
                Assert.Equal("obsolete", Cell<ComboBox>(0, 2).SelectedItem);
                Act("Save");
                Assert.Null(service.Saved);
                Cell<ComboBox>(0, 2).SelectedItem = "loan";
                Click((Button)Cell<StackPanel>(0, 3).Children[0]);
                Assert.Equal(2, rows.Children.Count);
                Assert.Equal("loan", Cell<ComboBox>(1, 2).SelectedItem);
                Cell<TextBox>(1, 0).Text = "Q1";
                Act("Save");
                Assert.Null(service.Saved);
                Cell<TextBox>(1, 0).Text = "Q2";
                Cell<TextBox>(1, 1).Text = "校内资料";
                Act("JsonMode");
                string? saved = json.Text;
                Assert.Contains("校内资料", saved);
                async Task CheckJson(string value, string expectedCount, bool problem)
                {
                    json.Text = value;
                    await Task.Delay(40);
                    await dialog.JsonUpdate;
                    Assert.True(json.IsVisible);
                    var count = dialog.FindControl<TextBlock>("Count")!;
                    Assert.True(count.IsVisible);
                    Assert.Equal(expectedCount, count.Text);
                    Assert.Equal(problem, !string.IsNullOrEmpty(dialog.FindControl<TextBlock>("Problem")!.Text));
                }
                await CheckJson("""[{"id":"A","text":"Test","expected":"other"}]""", "1 / 100", false);
                await CheckJson("""[{"id":"A","text":"Test","expected":"obsolete"}]""", "1 / 100", true);
                await CheckJson("[{}]", "— / 100", true);
                Act("TableMode");
                Assert.True(json.IsVisible);
                await CheckJson(saved!, "2 / 100", false);
                Act("TableMode");
                Assert.Equal("校内资料", Cell<TextBox>(1, 1).Text);
                Click((Button)Cell<StackPanel>(1, 3).Children[1]);
                Assert.Single(rows.Children);
                Act("Add");
                Assert.Equal(2, rows.Children.Count);
                Act("Reset");
                Act("Reset");
                Assert.Single(rows.Children);
                Cell<TextBox>(0, 1).Text = "请问怎么续借？";
                Cell<ComboBox>(0, 2).SelectedItem = "loan";
                await Capture(dialog, language + "-cases");
                Act("Save");
                Assert.NotNull(service.Saved);
                using var packet = System.Text.Json.JsonDocument.Parse(service.Saved);
                Assert.Equal("test",packet.RootElement.GetProperty("revision").GetString());
                using var source = System.Text.Json.JsonDocument.Parse(packet.RootElement.GetProperty("source").GetString()!);
                Assert.Equal("loan", source.RootElement[0].GetProperty("expected").GetString());
                Assert.Equal("请问怎么续借？", source.RootElement[0].GetProperty("text").GetString());
            }
            finally
            {
                if (dialog.IsVisible) dialog.Close();
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void Four_records_and_disposable_edit_use_the_real_verifier()
    {
        var rows = Enumerable.Range(0,4).Select(i => OfflineDemo.Run(i)).ToArray();
        Assert.All(rows, row => Assert.True(row.Matches, row.Detail));
        Assert.Equal(new[] { "Correct", "Wrong", "Missing", "Conflict" }, rows.Select(r => r.Detail));
        Assert.Equal("pass", rows[0].Verdict);
        Assert.Equal("fail", rows[1].Verdict);
        Assert.Equal("insufficient_evidence", rows[2].Verdict);
        Assert.Equal("insufficient_evidence", rows[3].Verdict);
        Assert.Contains("R999", rows[3].Json);
        var changed = OfflineDemo.Run(0, true);
        Assert.True(changed.Matches);
        Assert.Equal("Changed", changed.Detail);
        Assert.Equal("insufficient_evidence", changed.Verdict);
        Assert.Equal(rows[0], OfflineDemo.Run(0));
        Assert.False(OfflineDemo.Run(2, root: Path.Combine(OfflineDemo.Root,"absent")).Matches);
    }

    [Fact]
    public void Runtime_validation_rejects_altered_extra_or_missing_files()
    {
        var work = Directory.CreateTempSubdirectory("adeap-engine-");
        try
        {
            string file = Path.Combine(work.FullName, "runner.py");
            File.WriteAllText(file, "original");
            var pins = new Dictionary<string,string> {
                ["runner.py"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))
            };
            void Check() => DevelopmentService.VerifyFiles(work.FullName, pins);
            Check();
            string extra = Path.Combine(work.FullName, "unknown.py");
            File.WriteAllText(extra, "unknown");
            Assert.Throws<InvalidOperationException>(Check);
            File.Delete(extra);
            File.WriteAllText(file, "changed");
            Assert.Throws<InvalidOperationException>(Check);
            File.Delete(file);
            Assert.Throws<InvalidOperationException>(Check);
        }
        finally { work.Delete(true); }
    }

    [Theory]
    [InlineData("FullStack")]
    [InlineData("GameStudio")]
    [InlineData("Unity")]
    [InlineData("Fulfillment")]
    public async Task Registered_project_opens_a_writable_evaluation_entry(string example)
    {
        using var work = new OfflineDemo.DemoScratch();
        var path = OfflineDemo.CreateWorkspace(example, work.Path);
        await fixture.Session.Dispatch(async () =>
        {
            using var model = new AdeapEditorViewModel();
            await model.OpenPathAsync(path);
            await model.PreviewTask;
            Assert.False(model.HasPackageIssues, string.Join("\n", model.PackageIssues));
            Assert.False(model.IsReadOnly);
            Assert.True(model.CanEvaluate);
            Assert.Equal(path, model.DevelopmentManifest);
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editable_examples_open_with_verified_snapshot_links(bool unity)
    {
        var work = Directory.CreateTempSubdirectory("adeap-examples-");
        try
        {
            var manifest = OfflineDemo.CreateProject(unity, work.FullName);
            await fixture.Session.Dispatch(async () =>
            {
                using var model = new AdeapEditorViewModel();
                await model.OpenPathAsync(manifest);
                await model.PreviewTask;
                Assert.True(model.HasPackage, model.DocumentPath);
                Assert.False(model.HasPackageIssues, string.Join("\n",model.PackageIssues));
                Assert.True(model.CanCompareSnapshots);
                Assert.NotNull(model.GetSnapshotComparison());
                Assert.False(model.IsReadOnly);
                model.Source += "\n";
                await model.ValidationTask;
                await model.SaveCommand.ExecuteAsync(null);
                Assert.False(model.IsDirty);
                return true;
            }, CancellationToken.None);
            Assert.NotEqual(manifest, OfflineDemo.CreateProject(unity, work.FullName));
        }
        finally { work.Delete(true); }
    }

    [Theory]
    [InlineData("zh-CN", 1000, 720)]
    [InlineData("en-US", 720, 580)]
    [InlineData("en-US", 1000, 720)]
    public async Task Demo_navigation_and_health_check(string language, int width, int height)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var previous = L10n.Language;
            L10n.Apply(Application.Current!, language);
            var window = new MainWindow(false) { Width=width, Height=height };
            try
            {
                window.Show();
                var lab = window.FindControl<DemoPanel>("Demo")!;
                void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.ShowHome(false);
                await lab.Pending;
                var verdict = lab.FindControl<TextBlock>("Verdict")!;
                Assert.Equal(L10n.T("Localization.Adeap.DemoResultpass"), verdict.Text);
                if (width == 1000) await Capture(window, language + "-demo");
                Click(lab.FindControl<Button>("Tamper")!);
                await lab.Pending;
                Assert.Contains("R999", lab.FindControl<SelectableTextBlock>("Evidence")!.Text);
                var list = lab.FindControl<ListBox>("Scenarios")!;
                list.SelectedIndex = 2;
                list.SelectedIndex = 1;
                await lab.Pending;
                Assert.Equal(L10n.T("Localization.Adeap.DemoResultfail"), verdict.Text);
                Click(window.FindControl<Button>("HealthButton")!);
                await lab.Pending;
                Assert.Equal(L10n.T("Localization.Adeap.DemoReady"), lab.FindControl<TextBlock>("Readiness")!.Text);
                if (width == 1000) await Capture(window, language + "-health");
                Click(window.FindControl<Button>("EditorButton")!);
                Assert.False(lab.IsVisible);
            }
            finally
            {
                window.Close();
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    private static async Task Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("ADEAP_DEMO_SCREENSHOTS") is not { Length: > 0 } output) return;
        for (int i = 0; i < 4; i++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(30); }
        using var frame = window.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(output, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}

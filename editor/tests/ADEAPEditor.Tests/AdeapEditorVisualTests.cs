using System.Text.Json;
using System.Text.Json.Nodes;
using AdeapEditor.Core;
using AdeapEditor.Desktop;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Xunit;

namespace AdeapEditor.Tests;

[Collection("Editor UI")]
public sealed class AdeapEditorVisualTests(EditorUiFixture fixture)
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task Selected_parameters_remain_visible_and_choice_inputs_reachable_after_resize(string culture)
    {
        string directory = await CreateAgentDirectoryAsync();
        try
        {
            string path = Path.Combine(directory, "agent.definition.json");
            var source = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            source["agentType"] = "decision";
            source["parameters"] = JsonNode.Parse("""
                {"question":"Which?","choices":[{"id":"A","criteria":"one"},
                {"id":"B","criteria":"two"},{"id":"C","criteria":"other"}],"onInsufficientInput":"ask"}
                """);
            await File.WriteAllTextAsync(path, source.ToJsonString());
            await fixture.Session.Dispatch(async () =>
            {
                string previous = L10n.Language;
                L10n.Apply(Application.Current!, culture);
                var window = new MainWindow(false) { Width = 1002, Height = 752 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(path);
                    await model.OutlineTask;
                    var list = view.FindControl<ListBox>("ModuleList")!;
                    view.FindControl<TabControl>("EditorTabs")!.SelectedIndex = 3;
                    await Pump();
                    list.SelectedItem = Assert.Single(model.ModuleSections, item => item.Pointer == "/parameters");
                    await model.StructuredTask;
                    await Pump();
                    void CheckSelection()
                    {
                        var row = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(list.SelectedIndex));
                        var label = Assert.Single(row.GetVisualDescendants().OfType<TextBlock>());
                        Assert.Equal(label.Text, AutomationProperties.GetName(row));
                        var y = row.TranslatePoint(default, list)!.Value.Y;
                        Assert.InRange(y, -1, list.Bounds.Height - row.Bounds.Height + 1);
                    }
                    CheckSelection();
                    var fields = view.FindControl<ItemsControl>("StructuredFieldsList")!;
                    var inputs = fields.GetVisualDescendants().OfType<TextBox>()
                        .Where(box => box.IsEffectivelyVisible).ToArray();
                    Assert.Equal(6, inputs.Count(box => box.DataContext is DecisionChoiceRow));
                    foreach (var input in inputs)
                    {
                        Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(input)));
                        // Keep passive wrappers out of the input's accessibility ancestry.
                        Assert.DoesNotContain(input.GetVisualAncestors(), parent => parent is UserControl);
                    }
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    await Pump();
                    CheckSelection();
                    Capture(window, "navigation-" + culture);
                }
                finally
                {
                    window.Close();
                    window.Content = null;
                    L10n.Apply(Application.Current!, previous);
                }
                return true;
            }, CancellationToken.None);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task Normal_window_keeps_the_editor_and_diagnostics_inside_the_small_window(string culture)
    {
        string directory = await CreateAgentDirectoryAsync();
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                string previous = L10n.Language;
                L10n.Apply(Application.Current!, culture);
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 980, Height = 560 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await Pump();
                    await Pump();
                    Assert.True(view.IsEffectivelyVisible);
                    await window.OpenPathAsync(Path.Combine(directory, "agent.definition.json"));
                    await model.ValidateCommand.ExecuteAsync(null);
                    await Pump();
                    Assert.Empty(model.Diagnostics);
                    var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                    var diagnostics = view.FindControl<ListBox>("DiagnosticsList")!;
                    Assert.InRange(diagnostics.Bounds.Height, 0, 1);

                    Assert.DoesNotContain(view.GetVisualDescendants().OfType<Expander>(), expander =>
                        expander.IsEffectivelyVisible && Equals(expander.Header, culture == "zh-CN" ? "技术详情" : "Technical details"));
                    var validationInfo = view.FindControl<Button>("ValidationInfoButton")!;
                    var flyout = Assert.IsType<Flyout>(validationInfo.Flyout);
                    Assert.False(flyout.IsOpen);
                    Click(validationInfo, window);
                    await Pump();
                    Assert.True(flyout.IsOpen);
                    var details = Assert.IsAssignableFrom<Control>(flyout.Content);
                    var scopeLabels = details.GetVisualDescendants().OfType<TextBlock>().ToArray();
                    Assert.Contains(scopeLabels, block => block.IsEffectivelyVisible &&
                        block.Text == L10n.T("Localization.Adeap.ValidationScope"));
                    Assert.Contains(scopeLabels, block => block.IsEffectivelyVisible &&
                        block.Text == L10n.T("Localization.Adeap.SchemaOnly"));
                    Assert.Matches("^sha256:[a-f0-9]{64}$", model.SchemaDigest);
                    Assert.Contains(scopeLabels, block => block.IsEffectivelyVisible && block.Text == model.SchemaDigest);
                    flyout.Hide();
                    await Pump();

                    var source = JsonNode.Parse(editor.Text!)!.AsObject();
                    source["agentType"] = "decision";
                    source["maxModelRounds"] = 2;
                    source["parameters"] = JsonNode.Parse("""
                        {"question":"Is review required?","choices":[
                          {"id":"yes","criteria":"Executable changes"},
                          {"id":"no","criteria":"Documentation only"}],"onInsufficientInput":"ask"}
                        """);
                    editor.Text = source.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    await Pump();
                    await model.ValidateCommand.ExecuteAsync(null);
                    await Pump();

                    Assert.Contains(model.Diagnostics,
                        item => item.Location.Contains("/maxModelRounds", StringComparison.Ordinal));
                    Assert.True(diagnostics.IsEffectivelyVisible);
                    Assert.InRange(diagnostics.Bounds.Height, 56, window.ClientSize.Height);
                    var location = Assert.Single(diagnostics.GetVisualDescendants().OfType<TextBlock>(),
                        block => block.Text == model.Diagnostics[0].Location);
                    var errorDetails = Assert.Single(diagnostics.GetVisualDescendants().OfType<Button>(), button =>
                        button.IsEffectivelyVisible && ReferenceEquals(button.DataContext, model.Diagnostics[0]) &&
                        AutomationProperties.GetName(button) == L10n.T("Localization.Adeap.DiagnosticDetails"));
                    var errorFlyout = Assert.IsType<Flyout>(errorDetails.Flyout);
                    Click(errorDetails, window);
                    await Pump();
                    Assert.True(errorFlyout.IsOpen);
                    var errorPane = Assert.IsAssignableFrom<Control>(errorFlyout.Content);
                    Assert.Contains(errorPane.GetVisualDescendants().OfType<TextBlock>(), block =>
                        block.IsEffectivelyVisible && block.Text == model.Diagnostics[0].SchemaPath);
                    errorFlyout.Hide();
                    await Pump();
                    Point locationBottom = location.TranslatePoint(new Point(location.Bounds.Width, location.Bounds.Height), diagnostics)!.Value;
                    Assert.InRange(locationBottom.Y, 0, diagnostics.Bounds.Height + 1);
                    Assert.InRange(editor.Bounds.Height, 80, window.ClientSize.Height);
                    AssertInsideWindow(editor, window);
                    AssertInsideWindow(diagnostics, window);
                    foreach (string key in new[] { "OpenAgent", "Open", "Save", "Compare" })
                        AssertInsideWindow(ButtonWithContent(view, key), window);
                    Capture(window, $"small-settings-{culture}");
                }
                finally
                {
                    if (model.IsDirty) await model.DiscardReloadCommand.ExecuteAsync(null);
                    window.Close();
                    window.DataContext = null;
                    L10n.Apply(Application.Current!, previous);
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Theory]
    [InlineData(700, 560)]
    [InlineData(980, 560)]
    [InlineData(1200, 800)]
    public async Task Source_editor_keeps_a_finite_viewport_and_reads_frozen_views_without_a_host(
        int width, int height)
    {
        string directory = await CreateAgentDirectoryAsync();
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                string previous = L10n.Language;
                L10n.Apply(Application.Current!, "en-US");
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = width, Height = height };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(Path.Combine(directory, "agent.definition.json"));
                    await model.ValidateCommand.ExecuteAsync(null);
                    await model.PreviewTask;
                    await Pump();

                    var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                    Assert.True(editor.IsEffectivelyVisible);
                    Assert.False(editor.IsReadOnly);
                    Assert.Contains("urn:example:agent:strong-single", editor.Text);
                    Assert.True(model.IsValidationCurrent);
                    Assert.Empty(model.Diagnostics);
                    Assert.True(double.IsFinite(editor.Bounds.Height));
                    Assert.True(double.IsFinite(editor.Bounds.Width));
                    Capture(window, $"source-{width}x{height}");
                    Assert.InRange(editor.Bounds.Height, 120, window.ClientSize.Height);
                    Assert.InRange(editor.Bounds.Width, 200, window.ClientSize.Width);
                    Point bottom = editor.TranslatePoint(new Point(editor.Bounds.Width, editor.Bounds.Height), window)!.Value;
                    Assert.InRange(bottom.X, 0, window.ClientSize.Width + 1);
                    Assert.InRange(bottom.Y, 0, window.ClientSize.Height + 1);

                    var tabs = Assert.Single(view.GetVisualDescendants().OfType<TabControl>());
                    Assert.Equal(6, tabs.Items.Count);
                    tabs.SelectedIndex = 1;
                    await Pump();
                    Assert.DoesNotContain(editor, view.GetVisualDescendants());
                    var effective = view.FindControl<ProtocolJsonEditor>("EffectiveConfigurationViewer")!;
                    Assert.True(effective.IsReadOnly);
                    Assert.Equal(model.EffectiveConfigurationText, effective.Text);
                    using (JsonDocument value = JsonDocument.Parse(effective.Text!))
                        Assert.Equal(6, value.RootElement.GetProperty("settings").GetProperty("maxModelRounds").GetInt32());
                    AssertInsideWindow(effective, window);
                    tabs.SelectedIndex = 2;
                    await Pump();
                    var materials = view.FindControl<TextBox>("PromptMaterialsViewer")!;
                    Assert.True(materials.IsReadOnly);
                    Assert.Contains("urn:example:renderer:local-core", materials.Text);
                    Assert.Contains("development", materials.Text);
                    AssertInsideWindow(materials, window);
                    tabs.SelectedIndex = 0;
                    await Pump();
                    Assert.True(editor.IsEffectivelyVisible);
                    Assert.Equal(model.Source, editor.Text);
                }
                finally
                {
                    if (model.IsDirty) await model.DiscardReloadCommand.ExecuteAsync(null);
                    window.Close();
                    window.Content = null;
                    view.DataContext = null;
                    L10n.Apply(Application.Current!, previous);
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Fact]
    public async Task Manifest_opens_the_source_and_selecting_a_schema_error_locates_the_actual_edit()
    {
        string directory = await CreateAgentDirectoryAsync();
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1200, Height = 800 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(Path.Combine(directory, "agent.manifest.json"));
                    await model.ValidateCommand.ExecuteAsync(null);
                    await Pump();
                    Assert.Equal(Path.Combine(directory, "agent.definition.json"), model.DocumentPath);
                    Assert.Empty(model.Diagnostics);

                    var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                    var source = JsonNode.Parse(editor.Text!)!.AsObject();
                    source["agentType"] = "decision";
                    source["maxModelRounds"] = 2;
                    source["parameters"] = JsonNode.Parse("""
                        {"question":"Is review required?","choices":[
                          {"id":"yes","criteria":"Executable changes"},
                          {"id":"no","criteria":"Documentation only"}],"onInsufficientInput":"ask"}
                        """);
                    editor.Text = source.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                    await Pump();
                    await model.ValidateCommand.ExecuteAsync(null);
                    await Pump();

                    Assert.True(model.IsDirty);
                    Assert.True(model.IsValidationCurrent);
                    AdeapDiagnosticViewModel issue = Assert.Single(model.Diagnostics,
                        item => item.Location.Contains("/maxModelRounds", StringComparison.Ordinal));
                    var diagnostics = view.FindControl<ListBox>("DiagnosticsList")!;
                    Assert.True(diagnostics.IsEffectivelyVisible);
                    Assert.True(diagnostics.IsEffectivelyEnabled);
                    diagnostics.SelectedItem = issue;
                    await Pump();
                    Assert.True(editor.IsKeyboardFocusWithin);
                    Assert.Equal("2", editor.SelectedText);
                    Assert.False(model.CanOpen);

                    await model.DiscardReloadCommand.ExecuteAsync(null);
                    await model.ValidateCommand.ExecuteAsync(null);
                    await window.OpenPathAsync(Path.Combine(directory, "snapshot.v1.json"));
                    await model.ValidateCommand.ExecuteAsync(null);
                    await Pump();
                    Assert.True(editor.IsReadOnly);
                    Assert.Contains("AgentSnapshot", editor.Text);
                    Assert.False(model.SaveCommand.CanExecute(null));
                    Assert.False(ButtonWithContent(view, "Save").IsEffectivelyEnabled);
                    Capture(window, "snapshot-readonly");
                }
                finally
                {
                    if (model.IsDirty) await model.DiscardReloadCommand.ExecuteAsync(null);
                    window.Close();
                    window.Content = null;
                    view.DataContext = null;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Fact]
    public async Task Shipped_manifest_browser_updates_modules_and_overview_for_the_selected_file()
    {
        string directory = await CreateAgentDirectoryAsync();
        using var v1 = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "snapshot.v1.json")));
        using var v2 = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "snapshot.v2.json")));
        string templates = await File.ReadAllTextAsync(Path.Combine(directory, "..", "shared", "templates.json"));
        using JsonDocument templateDocument = JsonDocument.Parse(templates);
        string templateContent = templateDocument.RootElement.GetProperty("templates")[0].GetProperty("content").GetString()!;
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 700, Height = 560 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(Path.Combine(directory, "agent.manifest.json"));
                    await model.PreviewTask;
                    await model.ValidateCommand.ExecuteAsync(null);
                    await model.OutlineTask;
                    await Pump();

                    Assert.True(model.HasPackage);
                    Assert.False(model.HasPackageIssues);
                    var files = view.FindControl<TreeView>("PackageFileTree")!;
                    var modules = view.FindControl<ListBox>("ModuleList")!;
                    var sourceEditor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                    var sourceOverview = AssertFileOverview(view, model, modules, sourceEditor, window, "AgentDefinition");
                    Assert.Contains(modules.Items.OfType<EditorOutlineItem>(), item => item.Pointer == "/model");
                    AssertBeside(files, modules, window);
                    AssertBeside(modules, sourceEditor, window);
                    Assert.Equal(model.PackageFiles.Count, PackageTreeNodes(model.PackageTree).Count(node => node.IsFile));
                    Assert.Equal(8, model.PackageFiles.Count);
                    Assert.Single(model.PackageFiles, file => file.Kind == "SpecRevision");
                    foreach (string name in new[] { "agent.manifest.json", "agent.definition.json",
                                 "snapshot.v1.json", "snapshot.v2.json", "source-archive.v2.json", "templates.json", "renderer.json" })
                        Assert.Contains(model.PackageFiles, file => Path.GetFileName(file.Document.Snapshot.FilePath) == name);

                    var templateFile = Assert.Single(model.PackageFiles,
                        file => Path.GetFileName(file.Document.Snapshot.FilePath) == "templates.json");
                    SelectPackageTreeFile(files, templateFile);
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal(templateFile.Document.Snapshot.FilePath, model.DocumentPath);
                    Assert.Equal(templates, sourceEditor.Text);
                    Assert.True(sourceEditor.IsReadOnly);
                    Assert.False(model.SaveCommand.CanExecute(null));
                    Assert.Contains(modules.Items.OfType<EditorOutlineItem>(), item => item.Pointer == "/templates");
                    Assert.DoesNotContain(modules.Items.OfType<EditorOutlineItem>(), item => item.Pointer == "/model");
                    var templateOverview = AssertFileOverview(view, model, modules, sourceEditor, window, "PromptTemplates");
                    Assert.NotEqual(sourceOverview.Title, templateOverview.Title);
                    Assert.NotEqual(sourceOverview.Description, templateOverview.Description);
                    AssertInsideWindow(files, window);
                    AssertInsideWindow(sourceEditor, window);

                    var sourceArchive = Assert.Single(model.PackageFiles, file => file.FileName == "source-archive.v2.json");
                    SelectPackageTreeFile(files, sourceArchive);
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal(L10n.T("Localization.Adeap.PackageTreeSourceArchive"), model.FileOverviewTitle);
                    Assert.EndsWith(model.FileOverviewTitle, model.FileOverviewHeading);
                    Assert.True(sourceEditor.IsReadOnly);
                    Capture(window, "adeap-0.7-source-archive");

                    SelectPackageTreeFile(files, Assert.Single(model.PackageFiles,
                        file => Path.GetFileName(file.Document.Snapshot.FilePath) == "snapshot.v1.json"));
                    await model.OutlineTask;
                    await Pump();
                    Assert.EndsWith("snapshot.v1.json", model.DocumentPath);
                    Assert.Contains(modules.Items.OfType<EditorOutlineItem>(), item => item.Pointer == "/effectiveConfiguration");
                    var snapshotOverview = AssertFileOverview(view, model, modules, sourceEditor, window, "AgentSnapshot");
                    Assert.NotEqual(templateOverview.Title, snapshotOverview.Title);
                    Assert.NotEqual(templateOverview.Description, snapshotOverview.Description);

                    var tabs = view.FindControl<TabControl>("EditorTabs")!;
                    tabs.SelectedIndex = 1;
                    await Pump();
                    var picker = view.FindControl<ComboBox>("PackageSnapshotPicker")!;
                    var effective = view.FindControl<ProtocolJsonEditor>("EffectiveConfigurationViewer")!;
                    Assert.Equal(2, picker.Items.Count);
                    Assert.True(model.SelectedPackageSnapshot!.Snapshot.IsCurrent);
                    Assert.EndsWith("snapshot.v1.json", model.SelectedPackageSnapshot.Snapshot.Path);
                    using (JsonDocument actual = JsonDocument.Parse(effective.Text!))
                        Assert.True(JsonElement.DeepEquals(v1.RootElement.GetProperty("effectiveConfiguration"), actual.RootElement));
                    AssertFileOverview(view, model, modules, effective, window, "EffectiveConfiguration");

                    var snapshotV2 = Assert.Single(model.PackageSnapshots,
                        snapshot => Path.GetFileName(snapshot.Snapshot.Path) == "snapshot.v2.json");
                    picker.SelectedItem = snapshotV2;
                    await Pump();
                    await model.PreviewTask;
                    await Pump();

                    Assert.Same(snapshotV2, model.SelectedPackageSnapshot);
                    using (JsonDocument actual = JsonDocument.Parse(effective.Text!))
                    {
                        Assert.True(JsonElement.DeepEquals(v2.RootElement.GetProperty("effectiveConfiguration"), actual.RootElement));
                        Assert.Equal(5, actual.RootElement.GetProperty("settings").GetProperty("maxModelRounds").GetInt32());
                    }
                    Capture(window, "package-v2-effective");
                    AssertInsideWindow(picker, window);
                    AssertInsideWindow(effective, window);

                    tabs.SelectedIndex = 2;
                    await Pump();
                    var prompt = view.FindControl<TextBox>("PromptMaterialsViewer")!;
                    Assert.True(prompt.IsReadOnly);
                    Assert.Contains(templateContent, prompt.Text);
                    Assert.Contains("urn:example:renderer:local-core", prompt.Text);
                    Assert.Contains("authorized_tool_results", prompt.Text);
                    Assert.Contains("templates.json", prompt.Text);
                    Assert.Contains("renderer.json", prompt.Text);
                    Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                        block => block.IsEffectivelyVisible && block.Text == L10n.T("Localization.Adeap.ExecutionUnavailable"));
                    AssertInsideWindow(prompt, window);
                    Capture(window, "package-prompt-materials");

                    SelectPackageTreeFile(files, templateFile);
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal(0, tabs.SelectedIndex);
                    Assert.Equal(templates, sourceEditor.Text);
                    AssertFileOverview(view, model, modules, sourceEditor, window, "PromptTemplates");
                }
                finally
                {
                    if (model.IsDirty) await model.DiscardReloadCommand.ExecuteAsync(null);
                    window.Close();
                    view.DataContext = null;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Theory]
    [InlineData(700, 560)]
    [InlineData(1080, 840)]
    public async Task Unity_group_sidebar_separates_definitions_members_versions_and_resources(int width, int height)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "unity-team", "agent.manifest.json");
        await fixture.Session.Dispatch(async () =>
        {
            string previous = L10n.Language;
            L10n.Apply(Application.Current!, "zh-CN");
            var window = new MainWindow(usePersistentRecentEntries: false) { Width = width, Height = height };
            var view = window.FindControl<AdeapEditorView>("EditorView")!;
            using var model = (AdeapEditorViewModel)view.DataContext!;
            try
            {
                window.Show();
                await window.OpenPathAsync(path);
                await model.PreviewTask;
                await Pump();

                var files = view.FindControl<TreeView>("PackageFileTree")!;
                var modules = view.FindControl<ListBox>("ModuleList")!;
                AssertBeside(files, modules, window);
                Assert.False(model.HasPackageIssues);
                Assert.Equal("Unity通用开发组", view.FindControl<TextBlock>("PackageContextTitle")!.Text);
                var roots = files.Items.OfType<AdeapPackageTreeNode>().ToArray();
                var expectedPaths = model.PackageFiles.Select(file => file.RelativePath).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedPaths, FilePaths(PackageTreeNodes(roots)).Order(StringComparer.Ordinal));

                Assert.Collection(roots,
                    config => Assert.Equal("组配置", config.Title),
                    members => Assert.Equal("组成员", members.Title),
                    resources => Assert.Equal("引用资源", resources.Title));
                var currentSnapshot = Assert.Single(roots[0].Children, node => node.Title == "当前快照 v3");
                var historicalSnapshot = Assert.Single(roots[0].Children, node => node.Title == "历史快照 v1");
                Assert.Equal("agents/unity-team/snapshot.v3.json", currentSnapshot.File?.RelativePath);
                Assert.Contains(roots[0].Children, node => node.Title == "历史快照 v2");
                Assert.Equal("agents/unity-team/snapshot.v1.json", historicalSnapshot.File?.RelativePath);
                Assert.Empty(currentSnapshot.Children);
                Assert.Empty(historicalSnapshot.Children);
                Assert.Equal(new[] { "agents/shared/renderer.json", "agents/shared/templates.json", "agents/unity-coordinator/templates.json",
                        "evaluation/review.rule.json", "spec-revision.2026-12-24.3.json" },
                    FilePaths(roots[2].Children).Order(StringComparer.Ordinal));

                var visiblePaths = FilePaths(PackageTreeNodes(roots, visibleOnly: true)).ToArray();
                foreach (var member in new[] { (Folder: "lead", Name: "开发组长"), (Folder: "developer", Name: "开发人员"), (Folder: "tester", Name: "测试人员") })
                {
                    string memberDefinition = $"agents/{member.Folder}/agent.definition.json";
                    var owner = Assert.Single(roots[1].Children, node => node.Title == member.Name);
                    var definition = Assert.Single(owner.Children, node => node.File?.RelativePath == memberDefinition);
                    Assert.Equal("可编辑定义", definition.Title);
                    Assert.Contains(memberDefinition, visiblePaths);
                    Assert.Contains(memberDefinition, definition.Tooltip);
                    var snapshot = Assert.Single(owner.Children, node => node.Title == "快照 v1");
                    Assert.Equal($"agents/{member.Folder}/snapshot.v1.json", snapshot.File?.RelativePath);
                    Assert.Empty(snapshot.Children);
                }
                var coordinator = Assert.Single(roots[1].Children, node => node.Title == "Unity 项目协调器 · 组内协调");
                Assert.Equal(4, roots[1].Children.Count);
                var coordinatorDefinition = Assert.Single(coordinator.Children, node => node.Title == "可编辑定义");
                Assert.Equal("agents/unity-coordinator/agent.definition.json", coordinatorDefinition.File?.RelativePath);
                Assert.Contains(coordinatorDefinition.File!.RelativePath, visiblePaths);
                Assert.Equal("agents/unity-coordinator/snapshot.v2.json",
                    Assert.Single(coordinator.Children, node => node.Title == "快照 v2").File?.RelativePath);

                if (width >= 1000)
                {
                    SelectPackageTreeFile(files, currentSnapshot.File!);
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal("快照", model.FileOverviewTitle);
                    Assert.Contains("任务和报告可引用这份快照", model.FileOverviewDescription, StringComparison.Ordinal);
                    Assert.Contains("当前快照 v3", view.FindControl<TextBlock>("FileOverviewHeading")!.Text);
                    Capture(window, "unity-snapshot-overview");
                }

                var lead = Assert.Single(model.PackageFiles, file => file.RelativePath == "agents/lead/agent.definition.json");
                SelectPackageTreeFile(files, lead);
                await model.OutlineTask;
                await Pump();
                Assert.Same(lead, model.SelectedPackageFile);
                Assert.Contains("开发组长", view.FindControl<TextBlock>("FileOverviewHeading")!.Text);
                Assert.False(model.IsReadOnly);
                Capture(window, $"adeap-0.7-unity-{width}x{height}");

                if (width >= 1000)
                {
                    await window.OpenPathAsync(lead.Document.Snapshot.FilePath);
                    await model.PreviewTask;
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal("开发组长", view.FindControl<TextBlock>("PackageContextTitle")!.Text);
                    Assert.Equal(6, model.PackageFiles.Count);
                    SelectPackageTreeFile(files, Assert.Single(model.PackageFiles, file =>
                        file.RelativePath == "agents/lead/snapshot.v1.json"));
                    await model.OutlineTask;
                    await Pump();
                    Assert.True(model.IsReadOnly);
                    Assert.Contains("/effectiveConfiguration/settings/model", model.SourceSections.Select(section => section.Pointer));
                    Capture(window, $"adeap-0.7-lead-{width}x{height}");
                }
            }
            finally
            {
                window.Close();
                view.DataContext = null;
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Persistent_module_list_jumps_in_json_and_selects_the_same_module_form()
    {
        string directory = await CreateAgentDirectoryAsync();
        string entry = Path.Combine(directory, "agent.manifest.json");
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1180, Height = 760 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(entry);
                    await model.OutlineTask;
                    await Pump();
                    var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                    var files = view.FindControl<TreeView>("PackageFileTree")!;
                    var modules = view.FindControl<ListBox>("ModuleList")!;
                    Assert.True(editor.ShowLineNumbers);
                    Assert.NotEmpty(editor.TextArea.TextView.LineTransformers);
                    var modelSection = Assert.Single(model.SourceSections, section => section.Pointer == "/model");
                    var roundsSection = Assert.Single(model.SourceSections, section => section.Pointer == "/maxModelRounds");
                    Assert.NotEqual(modelSection.Brush, roundsSection.Brush);
                    Assert.Same(model.SourceSections, editor.Sections);

                    AssertBeside(files, modules, window);
                    AssertBeside(modules, editor, window);
                    modules.SelectedItem = modelSection;
                    await Pump();
                    Assert.Equal(editor.Text.Substring(modelSection.Offset, modelSection.Length), editor.SelectedText);

                    view.FindControl<TextBox>("SearchBox")!.Text = "modelId";
                    await model.SearchTask;
                    await Pump();
                    ButtonWithContent(view, "NextMatch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Pump();
                    Assert.Equal("modelId", editor.SelectedText);

                    modules.SelectedItem = roundsSection;
                    await Pump();
                    Assert.Equal(editor.Text.Substring(roundsSection.Offset, roundsSection.Length), editor.SelectedText);
                    var tabs = view.FindControl<TabControl>("EditorTabs")!;
                    tabs.SelectedIndex = 3;
                    await Pump();
                    await model.StructuredTask;
                    await Pump();
                    Assert.Equal("/maxModelRounds", model.SelectedModule?.Pointer);
                    Assert.Equal("/maxModelRounds", (modules.SelectedItem as EditorOutlineItem)?.Pointer);
                    var structuredFields = view.FindControl<ItemsControl>("StructuredFieldsList")!;
                    AssertBeside(files, modules, window);
                    AssertBeside(modules, structuredFields, window);
                    var textField = Assert.Single(structuredFields
                        .GetVisualDescendants().OfType<TextBox>(), input => input.IsEffectivelyVisible);
                    Assert.Equal("6", textField.Text);
                    textField.Text = "4";
                    await Pump();
                    Assert.True(model.HasStructuredChanges);
                    await model.ApplyStructuredCommand.ExecuteAsync(null);
                    using (JsonDocument edited = JsonDocument.Parse(model.Source))
                        Assert.Equal(4, edited.RootElement.GetProperty("maxModelRounds").GetInt32());

                    tabs.SelectedIndex = 0;
                    await Pump();
                    Assert.Equal(model.Source, editor.Text);
                    await model.SaveCommand.ExecuteAsync(null);
                    using JsonDocument saved = JsonDocument.Parse(await File.ReadAllTextAsync(model.DocumentPath));
                    Assert.Equal(4, saved.RootElement.GetProperty("maxModelRounds").GetInt32());

                    tabs.SelectedIndex = 3;
                    await Pump();
                    SelectPackageTreeFile(files, Assert.Single(model.PackageFiles,
                        file => Path.GetFileName(file.Document.Snapshot.FilePath) == "agent.manifest.json"));
                    await model.OutlineTask;
                    await Pump();
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.Equal(L10n.T("Localization.Adeap.FileAgentManifestTitle"), model.FileOverviewTitle);
                    modules.SelectedItem = Assert.Single(model.ModuleSections, item => item.Pointer == "/currentSnapshot");
                    await model.StructuredTask;
                    await Pump();
                    Assert.Contains(model.StructuredFields, field => field.Pointer == "/currentSnapshot/uri" && field.IsReadOnly);
                    Capture(window, "two-level-manifest-form");
                }
                finally
                {
                    if (model.IsDirty) await model.DiscardReloadCommand.ExecuteAsync(null);
                    window.Close();
                    window.Content = null;
                    view.DataContext = null;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Fact]
    public async Task Source_and_structured_schema_references_reveal_the_definition_field()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "solo");
        await fixture.Session.Dispatch(async () =>
        {
            var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1180, Height = 760 };
            var view = window.FindControl<AdeapEditorView>("EditorView")!;
            using var model = (AdeapEditorViewModel)view.DataContext!;
            string? original = null;
            try
            {
                window.Show();
                await window.OpenPathAsync(Path.Combine(directory, "agent.definition.json"));
                original = model.Source;
                var source = JsonNode.Parse(original)!;
                source["capability"]!["inputSchema"] = JsonNode.Parse("""
                    {
                      "type": "object",
                      "$defs": { "answer": { "type": "boolean" } },
                      "properties": { "allowed": { "$ref": "#/$defs/answer" } }
                    }
                    """);
                model.Source = source.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                await model.OutlineTask;
                await Pump();

                var link = Assert.Single(model.ReferenceLinks);
                var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                Assert.False(editor.IsReadOnly);
                Assert.Same(link, Assert.Single(editor.LinkSpans!));
                editor.Reveal(link.Offset, 0);
                await Pump();
                var textView = editor.TextArea.TextView;
                textView.EnsureVisualLines();
                var location = editor.Document.GetLocation(link.Offset + 2);
                var line = Assert.Single(textView.VisualLines, item => item.FirstDocumentLine.LineNumber == location.Line);
                int relativeOffset = link.Offset + 2 - line.StartOffset;
                var linkToken = Assert.Single(line.Elements, element => relativeOffset >= element.RelativeTextOffset &&
                    relativeOffset < element.RelativeTextOffset + element.DocumentLength);
                Assert.NotNull(linkToken.TextRunProperties.TextDecorations);
                Assert.Contains(linkToken.TextRunProperties.TextDecorations,
                    decoration => decoration.Location == TextDecorationLocation.Underline);
                var tokenPoint = textView.GetVisualPosition(new TextViewPosition(location), VisualYPosition.TextMiddle)
                                 - textView.ScrollOffset;
                Point target = textView.TranslatePoint(tokenPoint + new Vector(2, 0), window)!.Value;
                window.MouseDown(target, MouseButton.Left, RawInputModifiers.Control);
                window.MouseUp(target, MouseButton.Left, RawInputModifiers.Control);
                await Pump();
                Assert.Equal("\"answer\"", editor.SelectedText);
                Assert.True(model.IsDirty);

                var tabs = view.FindControl<TabControl>("EditorTabs")!;
                tabs.SelectedIndex = 3;
                model.SelectedModule = Assert.Single(model.ModuleSections, item => item.Pointer == "/capability/inputSchema");
                await model.StructuredTask;
                await Pump();
                var fields = view.FindControl<ItemsControl>("StructuredFieldsList")!;
                var fieldLink = Assert.Single(fields.GetVisualDescendants().OfType<Button>(),
                    button => ReferenceEquals(button.DataContext, link));
                Click(fieldLink, window);
                await Pump();
                await model.StructuredTask;
                Assert.Equal("/capability/inputSchema/$defs/answer", model.SelectedModule?.Pointer);
                Assert.Contains(model.StructuredFields, field => field.Pointer == "/capability/inputSchema/$defs/answer/type");
                Assert.True(model.IsDirty);
            }
            finally
            {
                if (original is not null) model.Source = original;
                window.Close();
                window.Content = null;
                view.DataContext = null;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Clicking_a_structured_reference_and_using_navigation_buttons_restores_the_file_and_module()
    {
        string directory = await CreateAgentDirectoryAsync();
        string manifestPath = Path.Combine(directory, "agent.manifest.json");
        string snapshotPath = Path.Combine(directory, "snapshot.v1.json");
        try
        {
            await fixture.Session.Dispatch(async () =>
            {
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1180, Height = 760 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                using var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await Pump();
                    var back = view.FindControl<Button>("NavigationBack")!;
                    var forward = view.FindControl<Button>("NavigationForward")!;
                    var search = view.FindControl<TextBox>("SearchBox")!;
                    AssertBeside(back, forward, window);
                    AssertBeside(forward, search, window);
                    Assert.False(back.IsEffectivelyEnabled);
                    Assert.False(forward.IsEffectivelyEnabled);

                    await window.OpenPathAsync(manifestPath);
                    await model.OutlineTask;
                    var tabs = view.FindControl<TabControl>("EditorTabs")!;
                    var files = view.FindControl<TreeView>("PackageFileTree")!;
                    var modules = view.FindControl<ListBox>("ModuleList")!;
                    tabs.SelectedIndex = 3;
                    SelectPackageTreeFile(files, Assert.Single(model.PackageFiles,
                        file => file.Document.Snapshot.FilePath == manifestPath));
                    await model.OutlineTask;
                    await Pump();
                    var snapshotNode = Assert.Single(PackageTreeNodes(model.PackageTree),
                        node => node.File?.Document.Snapshot.FilePath == snapshotPath);
                    Assert.NotNull(snapshotNode.Parent);
                    snapshotNode.Parent.IsExpanded = false;
                    await Pump();
                    Assert.DoesNotContain(snapshotNode, PackageTreeNodes(model.PackageTree, visibleOnly: true));
                    modules.SelectedItem = Assert.Single(model.ModuleSections,
                        item => item.Pointer == "/currentSnapshot");
                    await model.StructuredTask;
                    await Pump();

                    var fields = view.FindControl<ItemsControl>("StructuredFieldsList")!;
                    var link = Assert.Single(fields.GetVisualDescendants().OfType<Button>(),
                        button => button.DataContext is EditorReferenceLink { Pointer: "/currentSnapshot/uri" });
                    var reference = Assert.IsType<EditorReferenceLink>(link.DataContext);
                    var title = Assert.Single(link.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == reference.Title);
                    Assert.NotNull(title.TextDecorations);
                    Assert.Contains(title.TextDecorations, decoration => decoration.Location == TextDecorationLocation.Underline);
                    Click(link, window);
                    await model.OutlineTask;
                    await model.StructuredTask;
                    await Pump();
                    Assert.Equal(snapshotPath, model.DocumentPath);
                    Assert.Same(snapshotNode, files.SelectedItem);
                    Assert.Contains(snapshotNode, PackageTreeNodes(model.PackageTree, visibleOnly: true));
                    Assert.Contains(files.GetVisualDescendants().OfType<TreeViewItem>(),
                        item => ReferenceEquals(item.DataContext, snapshotNode) && item.IsEffectivelyVisible);
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.Equal("/protocolVersion", (modules.SelectedItem as EditorOutlineItem)?.Pointer);
                    Assert.False(forward.IsEffectivelyEnabled);

                    Click(back, window);
                    await Assert.IsAssignableFrom<Task>(model.NavigateBackCommand.ExecutionTask);
                    await model.StructuredTask;
                    await Pump();
                    Assert.Equal(manifestPath, model.DocumentPath);
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.Equal("/currentSnapshot", (modules.SelectedItem as EditorOutlineItem)?.Pointer);

                    Click(forward, window);
                    await Assert.IsAssignableFrom<Task>(model.NavigateForwardCommand.ExecutionTask);
                    await model.StructuredTask;
                    await Pump();
                    Assert.Equal(snapshotPath, model.DocumentPath);
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.Equal("/protocolVersion", (modules.SelectedItem as EditorOutlineItem)?.Pointer);
                    Assert.False(forward.IsEffectivelyEnabled);
                }
                finally
                {
                    window.Close();
                    window.Content = null;
                    view.DataContext = null;
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(directory); }
    }

    [Fact]
    public async Task Diff_window_displays_distinct_read_only_versions_and_their_change_count()
    {
        await fixture.Session.Dispatch(async () =>
        {
            const string earlier = "{\n  \"maxModelRounds\": 6\n}";
            const string draft = "{\n  \"maxModelRounds\": 4\n}";
            var owner = new Window();
            var diff = new EditorDiffWindow(L10n.T("Localization.Adeap.DiffSavedSource"), earlier,
                L10n.T("Localization.Adeap.DiffDraft"), draft);
            owner.Show();
            Task dialog = diff.ShowDialog(owner);
            try
            {
                await Pump();
                var left = diff.FindControl<ProtocolJsonEditor>("LeftDocument")!;
                var right = diff.FindControl<ProtocolJsonEditor>("RightDocument")!;
                Assert.True(left.IsReadOnly);
                Assert.True(right.IsReadOnly);
                Assert.Equal(earlier, left.Text);
                Assert.Equal(draft, right.Text);
                Assert.Equal(string.Format(L10n.T("Localization.Adeap.DiffSummary"), 1),
                    diff.FindControl<TextBlock>("DiffSummaryText")!.Text);
                Capture(diff, "changes-diff");
            }
            finally
            {
                diff.Close();
                await dialog;
                owner.Close();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Compare_menu_preserves_the_draft_and_compares_unity_snapshots_in_both_modes()
    {
        string manifest = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "unity-team", "agent.manifest.json");
        await fixture.Session.Dispatch(async () =>
        {
            string previousLanguage = L10n.Language;
            L10n.Apply(Application.Current!, "zh-CN");
            var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1220, Height = 900 };
            var view = window.FindControl<AdeapEditorView>("EditorView")!;
            var model = (AdeapEditorViewModel)view.DataContext!;
            string? original = null;
            try
            {
                window.Show();
                await window.OpenPathAsync(manifest);
                original = model.Source;
                string documentPath = model.DocumentPath;
                var draft = JsonNode.Parse(original)!.AsObject();
                draft["name"] = "Unity 开发组草稿";
                model.Source = draft.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                string draftText = model.Source;
                Assert.True(model.IsDirty);

                EditorDiffWindow draftDiff = await OpenComparisonAsync("CompareDraftChoice");
                Assert.Equal("对比当前改动", draftDiff.Title);
                Assert.Equal(original, draftDiff.FindControl<ProtocolJsonEditor>("LeftDocument")!.Text);
                Assert.Equal(draftText, draftDiff.FindControl<ProtocolJsonEditor>("RightDocument")!.Text);
                Assert.False(draftDiff.FindControl<Control>("SnapshotDiffOptions")!.IsEffectivelyVisible);
                draftDiff.Close();
                await Pump();

                EditorDiffWindow snapshots = await OpenComparisonAsync("CompareSnapshotChoice");
                Assert.Equal("对比快照", snapshots.Title);
                Assert.True(snapshots.FindControl<Control>("SnapshotDiffOptions")!.IsEffectivelyVisible);
                var left = snapshots.FindControl<ProtocolJsonEditor>("LeftDocument")!;
                var right = snapshots.FindControl<ProtocolJsonEditor>("RightDocument")!;
                var leftSnapshot = snapshots.FindControl<ComboBox>("LeftSnapshot")!;
                var rightSnapshot = snapshots.FindControl<ComboBox>("RightSnapshot")!;
                var content = snapshots.FindControl<ComboBox>("SnapshotDiffContent")!;
                Assert.True(left.IsReadOnly && right.IsReadOnly);
                Assert.Equal(0, content.SelectedIndex);
                Assert.EndsWith("snapshot.v3.json", Assert.IsType<SnapshotComparisonItem>(rightSnapshot.SelectedItem).RelativePath);
                leftSnapshot.SelectedItem = Assert.Single(leftSnapshot.Items.OfType<SnapshotComparisonItem>(),
                    item => item.RelativePath.EndsWith("snapshot.v1.json", StringComparison.Ordinal));
                rightSnapshot.SelectedItem = Assert.Single(rightSnapshot.Items.OfType<SnapshotComparisonItem>(),
                    item => item.RelativePath.EndsWith("snapshot.v2.json", StringComparison.Ordinal));
                await snapshots.ComparisonTask;
                var leftConfiguration = JsonNode.Parse(left.Text!)!;
                var rightConfiguration = JsonNode.Parse(right.Text!)!;
                Assert.Null(leftConfiguration["snapshotId"]);
                Assert.Null(rightConfiguration["snapshotId"]);
                Assert.Null(leftConfiguration["settings"]!["policy"]!["execution"]);
                var execution = rightConfiguration["settings"]!["policy"]!["execution"]!;
                Assert.Equal("on_delegation", execution["review"]!.GetValue<string>());
                Assert.Equal(2, execution["maxReworkRounds"]!.GetValue<int>());
                Assert.Equal(1, execution["finalBudgetReserve"]!["modelRequests"]!.GetValue<int>());
                Assert.Equal("1 处改动", snapshots.FindControl<TextBlock>("DiffSummaryText")!.Text);
                Capture(snapshots, "unity-snapshot-diff-effective");

                content.SelectedIndex = 1;
                await snapshots.ComparisonTask;
                await Pump();
                Assert.Equal(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "snapshot.v1.json")), left.Text);
                Assert.Equal(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "snapshot.v2.json")), right.Text);
                Assert.True(snapshots.FindControl<Button>("NextChange")!.IsEnabled);
                Capture(snapshots, "unity-snapshot-diff-full");

                object? older = leftSnapshot.SelectedItem;
                leftSnapshot.SelectedItem = rightSnapshot.SelectedItem;
                await snapshots.ComparisonTask;
                Assert.Equal("两侧内容一致", snapshots.FindControl<TextBlock>("DiffSummaryText")!.Text);
                Assert.False(snapshots.FindControl<Button>("NextChange")!.IsEnabled);
                rightSnapshot.SelectedItem = older;
                await snapshots.ComparisonTask;
                Assert.Equal("v2", JsonNode.Parse(left.Text!)!["snapshotId"]!.GetValue<string>());
                Assert.Equal("v1", JsonNode.Parse(right.Text!)!["snapshotId"]!.GetValue<string>());
                snapshots.Close();
                Assert.Equal(documentPath, model.DocumentPath);
                Assert.Equal(draftText, model.Source);
                Assert.True(model.IsDirty);

                async Task<EditorDiffWindow> OpenComparisonAsync(string choice)
                {
                    var button = view.FindControl<Button>("CompareButton")!;
                    Click(button, window);
                    await Pump();
                    var flyout = Assert.IsType<Flyout>(button.Flyout);
                    Assert.True(flyout.IsOpen);
                    var menu = Assert.IsAssignableFrom<Control>(flyout.Content);
                    var option = Assert.Single(menu.GetVisualDescendants().OfType<Button>(), item => item.Name == choice);
                    Assert.True(option.IsEffectivelyEnabled);
                    option.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Pump();
                    var dialog = Assert.Single(window.OwnedWindows.OfType<EditorDiffWindow>());
                    await dialog.ComparisonTask;
                    await Pump();
                    return dialog;
                }
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                if (original is not null) model.Source = original;
                window.Close();
                L10n.Apply(Application.Current!, previousLanguage);
            }
            return true;
        }, CancellationToken.None);
    }

    private static Button ButtonWithContent(AdeapEditorView view, string key) =>
        Assert.Single(view.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, L10n.T("Localization.Adeap." + key)));

    private static void SelectPackageTreeFile(TreeView tree, AdeapPackageFileViewModel file)
    {
        var target = Assert.Single(PackageTreeNodes(tree.Items.OfType<AdeapPackageTreeNode>()),
            node => ReferenceEquals(node.File, file));
        for (var branch = target.Parent; branch is not null; branch = branch.Parent)
            branch.IsExpanded = true;
        tree.SelectedItem = target;
    }

    private static IEnumerable<AdeapPackageTreeNode> PackageTreeNodes(
        IEnumerable<AdeapPackageTreeNode> roots, bool visibleOnly = false)
    {
        foreach (var node in roots)
        {
            yield return node;
            if (!visibleOnly || node.IsExpanded)
                foreach (var child in PackageTreeNodes(node.Children, visibleOnly))
                    yield return child;
        }
    }

    [Fact]
    public async Task Dependency_graph_opens_the_file_and_jumps_to_the_originating_reference()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "unity-team", "agent.manifest.json");
        await fixture.Session.Dispatch(async () =>
        {
            string previousLanguage = L10n.Language;
            L10n.Apply(Application.Current!, "zh-CN");
            var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1360, Height = 920 };
            var view = window.FindControl<AdeapEditorView>("EditorView")!;
            var model = (AdeapEditorViewModel)view.DataContext!;
            try
            {
                window.Show();
                await window.OpenPathAsync(path);
                var tabs = view.FindControl<TabControl>("EditorTabs")!;
                tabs.SelectedIndex = AdeapEditorViewModel.DependencyGraphTab;
                await Pump();

                var graph = view.FindControl<DependencyGraphView>("DependencyGraph")!;
                Assert.Equal(model.PackageFiles.Count, graph.Nodes.Count);
                Assert.All(graph.Nodes, node => Assert.True(node.CanOpen));
                Assert.All(graph.Edges, edge => Assert.True(edge.IsVerified));
                Assert.Contains(graph.Edges, edge => edge.Label == "/currentSnapshot");
                Assert.Contains(graph.Edges, edge => edge.Label == "/snapshots/1");
                Assert.Contains(graph.Edges, edge => edge.SourceKey.EndsWith("unity-team\\snapshot.v3.json".Replace('\\', Path.DirectorySeparatorChar), StringComparison.Ordinal)
                    && edge.TargetKey.EndsWith("unity-coordinator\\snapshot.v2.json".Replace('\\', Path.DirectorySeparatorChar), StringComparison.Ordinal));
                Capture(window, "unity-json-graph");

                EditorDependencyNode lead = Assert.Single(graph.Nodes, node => node.Subtitle == "agents/lead/snapshot.v1.json");
                var nodeButton = Assert.Single(graph.GetVisualDescendants().OfType<Button>(),
                    button => button.DataContext is EditorDependencyNode node && node == lead);
                nodeButton.BringIntoView();
                await Pump();
                Click(nodeButton, window);
                await Pump();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal(lead.Key, model.DocumentPath);
                await model.NavigateBackCommand.ExecuteAsync(null);
                await Pump();
                Assert.Equal(AdeapEditorViewModel.DependencyGraphTab, tabs.SelectedIndex);

                EditorDependencyEdge expected = Assert.Single(graph.Edges, edge =>
                    edge.Label == "/effectiveConfiguration/settings/members/1/snapshot" &&
                    edge.SourceKey.EndsWith("snapshot.v2.json", StringComparison.Ordinal));
                var arrow = Assert.Single(graph.GetVisualDescendants().OfType<Button>(),
                    button => button.DataContext is EditorDependencyEdge edge && edge == expected);
                arrow.BringIntoView();
                await Pump();
                Click(arrow, window);
                await Pump();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal(expected.SourceKey, model.DocumentPath);
                var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                var location = AdeapEditorLinks.FindTarget(model.Source, expected.Label + "/uri");
                Assert.NotNull(location);
                Assert.Equal(location.Value.Offset, editor.SelectionStart);
                Assert.Equal(location.Value.Length, editor.SelectionLength);
            }
            finally
            {
                window.Close();
                L10n.Apply(Application.Current!, previousLanguage);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Workflow_shows_both_unity_v3_plans_and_an_explicit_empty_actual_record()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages", "agents", "unity-team", "agent.manifest.json");
        await fixture.Session.Dispatch(async () =>
        {
            string previousLanguage = L10n.Language;
            L10n.Apply(Application.Current!, "zh-CN");
            var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1220, Height = 900 };
            var view = window.FindControl<AdeapEditorView>("EditorView")!;
            var model = (AdeapEditorViewModel)view.DataContext!;
            try
            {
                window.Show();
                await window.OpenPathAsync(path);
                await model.WorkflowLoadTask;
                var tabs = view.FindControl<TabControl>("EditorTabs")!;
                tabs.SelectedIndex = AdeapEditorViewModel.WorkflowGraphTab;
                await Pump();

                Assert.Equal(2, model.WorkflowPlans.Count);
                var workflow = view.FindControl<WorkflowGraphView>("WorkflowGraph")!;
                var picker = workflow.FindControl<ComboBox>("WorkflowPlanPicker")!;
                var bug = Assert.Single(model.WorkflowPlans, plan => plan.PlanPath.Contains("candidate-cooldown-bug", StringComparison.Ordinal));
                picker.SelectedItem = bug;
                await Pump();
                Assert.Same(bug, model.SelectedWorkflowPlan);
                Assert.Contains(bug.PlanGraph.Nodes, node => node.Id == "plan" && node.Detail.Contains("使用快照 v3", StringComparison.Ordinal));
                Assert.DoesNotContain(bug.PlanGraph.Nodes, node => node.Title.Contains("项目协调器", StringComparison.Ordinal));
                Assert.Contains(bug.PlanGraph.Nodes, node => node.Title.Contains("复核", StringComparison.Ordinal));
                Assert.Contains(bug.PlanGraph.Nodes, node =>
                    node.Title == "返工" && node.Detail.Contains("最多 2 轮", StringComparison.Ordinal));
                Capture(window, "unity-workflow-plan");

                picker.SelectedItem = Assert.Single(model.WorkflowPlans, plan =>
                    plan.PlanPath.Contains("candidate-cooldown-feature", StringComparison.Ordinal));
                await Pump();
                Assert.Contains(model.SelectedWorkflowPlan!.PlanGraph.Nodes, node =>
                    node.Title.Contains("测试人员", StringComparison.Ordinal) || node.Title.Contains("tester", StringComparison.Ordinal));
                Capture(window, "unity-workflow-feature");
                var workflowTabs = workflow.FindControl<TabControl>("WorkflowViewTabs")!;
                workflowTabs.SelectedIndex = 1;
                await Pump();
                Assert.Null(model.SelectedWorkflowPlan.ActualGraph);
                Assert.Contains(workflow.GetVisualDescendants().OfType<TextBlock>(), text =>
                    text.IsEffectivelyVisible && text.Text == "暂无运行记录");
                Capture(window, "unity-workflow-no-run");
                var switchLanguage = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => button.Content is "English");
                Click(switchLanguage, window);
                await Pump();
                Assert.Contains(model.PackageTree[0].Children, node => node.Title == "Current snapshot v3");
                Assert.Contains(model.PackageTree[0].Children, node => node.Title == "Historical snapshot v1");
                Assert.Contains(model.SelectedWorkflowPlan.PlanGraph.Nodes, node =>
                    node.Id == "plan" && node.Detail.Contains("Uses snapshot v3", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
                L10n.Apply(Application.Current!, previousLanguage);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Workflow_clicks_reveal_the_exact_delegation_and_frozen_policy_fields()
    {
        string soloDirectory = await CreateAgentDirectoryAsync();
        try
        {
            string groupDirectory = Path.Combine(soloDirectory, "..", "unity-team");
            string manifest = Path.GetFullPath(Path.Combine(groupDirectory, "agent.manifest.json"));
            string snapshot = Path.GetFullPath(Path.Combine(groupDirectory, "snapshot.v2.json"));
            await fixture.Session.Dispatch(async () =>
            {
                string previousLanguage = L10n.Language;
                L10n.Apply(Application.Current!, "zh-CN");
                var window = new MainWindow(usePersistentRecentEntries: false) { Width = 1220, Height = 900 };
                var view = window.FindControl<AdeapEditorView>("EditorView")!;
                var model = (AdeapEditorViewModel)view.DataContext!;
                try
                {
                    window.Show();
                    await window.OpenPathAsync(manifest);
                    model.SelectedPackageSnapshot = Assert.Single(model.PackageSnapshots, item => item.Snapshot.SnapshotId == "v2");
                    await model.WorkflowLoadTask;
                    var tabs = view.FindControl<TabControl>("EditorTabs")!;
                    tabs.SelectedIndex = AdeapEditorViewModel.WorkflowGraphTab;
                    var workflow = view.FindControl<WorkflowGraphView>("WorkflowGraph")!;
                    var diagram = workflow.FindControl<WorkflowDiagram>("PlannedWorkflowDiagram")!;
                    var picker = workflow.FindControl<ComboBox>("WorkflowPlanPicker")!;
                    var feature = Assert.Single(model.WorkflowPlans, plan =>
                        plan.PlanPath.Contains("candidate-cooldown-feature", StringComparison.Ordinal));
                    picker.SelectedItem = feature;
                    await Pump();

                    Capture(window, "unity-workflow-links");
                    await ClickAndCheckAsync("delegation-1", feature.PlanPath, "/delegations/1");
                    await BackToFeatureAsync();
                    await ClickAndCheckAsync("delegation-0", feature.PlanPath, "/delegations/0");
                    await BackToFeatureAsync();
                    await ClickAndCheckAsync("review", snapshot, "/effectiveConfiguration/settings/policy/execution/review");
                    await BackToFeatureAsync();
                    await ClickAndCheckAsync("rework", snapshot, "/effectiveConfiguration/settings/policy/execution/maxReworkRounds");
                    await BackToFeatureAsync();

                    // Reordering the on-disk plan must not let the old button jump to a different assignee.
                    var changed = JsonNode.Parse(await File.ReadAllTextAsync(feature.PlanPath))!;
                    var delegations = changed["delegations"]!.AsArray();
                    JsonNode first = delegations[0]!;
                    delegations.RemoveAt(0);
                    delegations.Add(first);
                    await File.WriteAllTextAsync(feature.PlanPath, changed.ToJsonString());
                    var tester = Assert.Single(model.SelectedWorkflowPlan!.PlanGraph.Nodes, node => node.Id == "delegation-1");
                    Assert.False(await model.OpenWorkflowNodeAsync(tester));
                    Assert.Equal(AdeapEditorViewModel.WorkflowGraphTab, tabs.SelectedIndex);
                    Assert.Contains(L10n.T("Localization.Adeap.WorkflowPlanChanged"), model.OperationText, StringComparison.Ordinal);

                    async Task ClickAndCheckAsync(string id, string path, string pointer)
                    {
                        var button = Assert.Single(diagram.GetVisualDescendants().OfType<Button>(),
                            candidate => candidate.Classes.Contains("workflowSourceNode") &&
                                         candidate.Tag is EditorWorkflowNode node && node.Id == id);
                        button.BringIntoView();
                        await Pump();
                        var jumped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        void OnJump(int offset, int length) => jumped.TrySetResult();
                        model.ReferenceJumpRequested += OnJump;
                        try
                        {
                            Click(button, window);
                            await jumped.Task.WaitAsync(TimeSpan.FromSeconds(8));
                        }
                        finally { model.ReferenceJumpRequested -= OnJump; }
                        Assert.Equal(0, tabs.SelectedIndex);
                        Assert.Equal(path, model.DocumentPath);
                        Assert.True(model.IsReadOnly);
                        var location = AdeapEditorLinks.FindTarget(model.Source, pointer);
                        Assert.NotNull(location);
                        var editor = view.FindControl<ProtocolJsonEditor>("SourceEditor")!;
                        Assert.Equal(location.Value.Offset, editor.SelectionStart);
                        Assert.Equal(location.Value.Length, editor.SelectionLength);
                    }

                    async Task BackToFeatureAsync()
                    {
                        Assert.True(model.NavigateBackCommand.CanExecute(null));
                        await model.NavigateBackCommand.ExecuteAsync(null);
                        await Pump();
                        Assert.Equal(AdeapEditorViewModel.WorkflowGraphTab, tabs.SelectedIndex);
                        Assert.Equal(feature.PlanPath, model.SelectedWorkflowPlan?.PlanPath);
                    }
                }
                finally
                {
                    window.Close();
                    L10n.Apply(Application.Current!, previousLanguage);
                }
                return true;
            }, CancellationToken.None);
        }
        finally { DeleteAgentDirectory(soloDirectory); }
    }

    private static IEnumerable<string> FilePaths(IEnumerable<AdeapPackageTreeNode> nodes) =>
        nodes.Select(node => node.File?.RelativePath).OfType<string>();

    private static void Click(Button button, Window window)
    {
        AssertInsideWindow(button, window);
        Assert.True(button.IsEffectivelyEnabled);
        var localCenter = new Point(button.Bounds.Width / 2, button.Bounds.Height / 2);
        Point center = button.TranslatePoint(localCenter, window)!.Value;
        window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
    }

    private static void AssertInsideWindow(Control control, Window window)
    {
        Assert.True(control.IsEffectivelyVisible);
        Assert.True(double.IsFinite(control.Bounds.Width) && double.IsFinite(control.Bounds.Height));
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
        Point origin = control.TranslatePoint(default, window)!.Value;
        Point end = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), window)!.Value;
        Assert.InRange(origin.X, -1, window.ClientSize.Width);
        Assert.InRange(origin.Y, -1, window.ClientSize.Height);
        Assert.InRange(end.X, 0, window.ClientSize.Width + 1);
        Assert.InRange(end.Y, 0, window.ClientSize.Height + 1);
    }

    private static void AssertBeside(Control left, Control right, Window window)
    {
        AssertInsideWindow(left, window);
        Assert.True(right.IsEffectivelyVisible);
        Point rightEdge = left.TranslatePoint(new Point(left.Bounds.Width, 0), window)!.Value;
        Point leftEdge = right.TranslatePoint(default, window)!.Value;
        Assert.InRange(rightEdge.X, 0, leftEdge.X + 1);
        Assert.InRange(leftEdge.X, 0, window.ClientSize.Width);
    }

    private static (string Title, string Description) AssertFileOverview(AdeapEditorView view,
        AdeapEditorViewModel model, ListBox modules, ProtocolJsonEditor editor, Window window, string kind)
    {
        Assert.True(model.HasFileOverview);
        Assert.DoesNotContain("Localization.", model.FileOverviewTitle, StringComparison.Ordinal);
        Assert.DoesNotContain("Localization.", model.FileOverviewDescription, StringComparison.Ordinal);
        Assert.Equal(L10n.T($"Localization.Adeap.File{kind}Title"), model.FileOverviewTitle);
        Assert.Equal(L10n.T($"Localization.Adeap.File{kind}Description"), model.FileOverviewDescription);
        var overview = view.FindControl<Control>("FileOverview")!;
        AssertInsideWindow(overview, window);
        AssertBeside(modules, overview, window);
        Point overviewBottom = overview.TranslatePoint(new Point(0, overview.Bounds.Height), window)!.Value;
        Point editorTop = editor.TranslatePoint(default, window)!.Value;
        Assert.InRange(overviewBottom.Y, 0, editorTop.Y);
        var lines = overview.GetVisualDescendants().OfType<TextBlock>().ToArray();
        Assert.Contains(lines, line => line.IsEffectivelyVisible && line.Text == model.FileOverviewHeading);
        Assert.Contains(lines, line => line.IsEffectivelyVisible && line.Text == model.FileOverviewDescription);
        return (model.FileOverviewTitle, model.FileOverviewDescription);
    }

    private static void AssertLocalizedMessageVisible(AdeapEditorView view, string key)
    {
        string message = L10n.T("Localization.Adeap." + key);
        Assert.DoesNotContain("Localization.", message, StringComparison.Ordinal);
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
            block => block.IsEffectivelyVisible && block.Text == message);
    }

    private static async Task<string> CreateAgentDirectoryAsync()
    {
        string sourceDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Packages");
        string directory = Directory.CreateTempSubdirectory("adeap-editor-visual-").FullName;
        foreach (string path in Directory.EnumerateFiles(sourceDirectory, "*.json", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(directory, Path.GetRelativePath(sourceDirectory, path));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, await File.ReadAllBytesAsync(path));
        }
        return Path.Combine(directory, "agents", "solo");
    }

    private static void DeleteAgentDirectory(string directory)
    {
        string root = Path.GetFullPath(Path.Combine(directory, "..", ".."));
        Assert.StartsWith("adeap-editor-visual-", Path.GetFileName(root), StringComparison.Ordinal);
        Directory.Delete(root, recursive: true);
    }

    private static async Task Pump()
    {
        for (int index = 0; index < 8; index++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Development_history_shows_only_comparable_runs_and_keeps_unknowns_separate()
    {
        await fixture.Session.Dispatch(async () =>
        {
            string previous = L10n.Language;
            L10n.Apply(Application.Current!, "zh-CN");
            var popup = new DevelopmentWindow(new OfflineHistory());
            try
            {
                popup.Show();
                await Pump();
                var score = popup.FindControl<TextBlock>("Score")!;
                Assert.False(score.IsEffectivelyVisible);
                popup.FindControl<Button>("ResultsTab")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(score.IsEffectivelyVisible);
                Assert.Contains("1/2", score.Text);
                var prior = popup.FindControl<ComboBox>("Prior")!;
                Assert.Equal(1, prior.ItemCount);
                Assert.Equal(-1, prior.SelectedIndex);
                prior.SelectedIndex = 0;
                var cells = popup.FindControl<Grid>("Metrics")!.Children.OfType<TextBlock>()
                    .Select(control => control.Text).ToList();
                Assert.Contains("证据不足", cells);
                Assert.Contains("返工额度用尽", cells);
                Assert.Contains("源码未变化", cells);
                popup.FindControl<Button>("Clear")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(-1, prior.SelectedIndex);
                Assert.False(popup.FindControl<Button>("Run")!.IsEnabled);
            }
            finally
            {
                popup.Close();
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task Publishing_requires_confirmation_and_default_changes_update_the_next_baseline(string language)
    {
        await fixture.Session.Dispatch(async () =>
        {
            string previous = L10n.Language;
            L10n.Apply(Application.Current!, language);
            var service = new PublicationFixture();
            var popup = new DevelopmentWindow(service) { Width = 780, Height = 590 };
            try
            {
                popup.Show();
                await Pump();
                Button Find(string name) => popup.FindControl<Button>(name)!;
                void Click(string name)
                {
                    Assert.True(Find(name).IsEnabled, name);
                    Find(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                string? Selected(string name) => popup.FindControl<ComboBox>(name)!.SelectedItem as string;
                Assert.False(Find("Run").IsEnabled);
                popup.FindControl<Expander>("Saved")!.IsExpanded = true;
                await Pump();
                var useSaved = popup.FindControl<CheckBox>("UseSaved")!;
                Assert.True(useSaved.IsEffectivelyVisible);
                useSaved.IsChecked = true;
                Assert.True(Find("Run").IsEnabled);
                Click("Publish");
                Click("CancelAction");
                Assert.Empty(service.Actions);
                Click("Publish");
                Click("Confirm");
                Assert.False(Find("Publish").IsEnabled);
                Assert.Equal("v3", Selected("Baseline"));
                Assert.Equal("new", Selected("Published"));
                Assert.False(Find("Rollback").IsEnabled);
                Click("SwitchDefault");
                Click("Confirm");
                Assert.Equal("new", Selected("Baseline"));
                Assert.Null(Selected("Candidates"));
                Assert.False(popup.FindControl<Expander>("Saved")!.IsExpanded);
                Assert.Contains("new", popup.FindControl<TextBlock>("Plan")!.Text);
                Assert.False(Find("Run").IsEnabled);
                popup.FindControl<ComboBox>("Baseline")!.SelectedItem = "v3";
                Assert.False(useSaved.IsChecked);
                Assert.False(Find("Run").IsEnabled);
                popup.FindControl<Expander>("Saved")!.IsExpanded = true;
                popup.FindControl<ComboBox>("Candidates")!.SelectedIndex = 0;
                useSaved.IsChecked = true;
                Assert.True(Find("Run").IsEnabled);
                Click("Rollback");
                Click("Confirm");
                Assert.Equal("v3", Selected("Baseline"));
                Assert.False(Find("Rollback").IsEnabled);
                Assert.True(popup.ManifestChanged);
                Assert.Equal(new[] { "publish", "switch", "rollback" }, service.Actions);
                await Pump();
                foreach (string button in new[] { "Rollback","SwitchDefault","Prepare","Evaluate" })
                    AssertInsideWindow(Find(button),popup);
            }
            finally
            {
                popup.Close();
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("zh-CN", "UnityTeam", true)]
    [InlineData("en-US", "Fulfillment", false)]
    public async Task Development_suite_controls_resources_and_case_rows(string language, string title, bool unity)
    {
        await fixture.Session.Dispatch(async () =>
        {
            string previous = L10n.Language;
            L10n.Apply(Application.Current!, language);
            var popup = new DevelopmentWindow(new SuiteFixture(title, unity)) { Width = 850, Height = 820 };
            try
            {
                popup.Show();
                await Pump();
                Assert.Equal(unity, popup.FindControl<Grid>("UnityResource")!.IsVisible);
                Assert.Equal(L10n.T("Localization.Adeap.DevSuite" + title), popup.FindControl<TextBlock>("Heading")!.Text);
                Assert.True(popup.FindControl<ComboBox>("Prior")!.ItemCount == 1, popup.FindControl<SelectableTextBlock>("Status")!.Text);
                popup.FindControl<Button>("ResultsTab")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                popup.FindControl<ComboBox>("Prior")!.SelectedIndex = 0;
                var rows = popup.FindControl<Grid>("Metrics")!.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains(unity ? "cooldown" : "R101", rows);
                Assert.DoesNotContain("杭州行程", rows);
                Assert.DoesNotContain("Unity cooldown", rows);
                if (!unity) Assert.Contains("R102", rows);
                Assert.Contains(L10n.T("Localization.Adeap.Devscored"), rows);
                popup.FindControl<Button>("Rescore")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Pump();
                var updated = popup.FindControl<Grid>("Metrics")!.Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains(L10n.T("Localization.Adeap.DevRawVerified"), updated);
                Assert.Contains(L10n.T("Localization.Adeap.Devscored"), updated); // Previous candidate
                if (!unity) Assert.Contains(L10n.T("Localization.Adeap.Devdisagreement"), updated);
                Assert.Equal(L10n.T("Localization.Adeap." + (unity ? "DevScored" : "DevMismatch")),
                    popup.FindControl<SelectableTextBlock>("Status")!.Text);
            }
            finally
            {
                popup.Close();
                L10n.Apply(Application.Current!, previous);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class SuiteFixture(string title, bool unity) : IDevelopmentService
    {
        public Task<JsonElement> InvokeAsync(string action, string? value = null,
            IReadOnlyDictionary<string,string>? resources = null)
        {
            var digest = "sha256:" + new string('a',64);
            var cases = unity ? new Dictionary<string,string>{{"cooldown","fail"}} :
                new Dictionary<string,string>{{"R101","pass"},{"R102","pass"}};
            var arm = new { state = "scored", rawVerified = false, agreed = true, label = "v1", snapshot = digest, actual = digest, cases };
            var verified = arm with { state = "dual", rawVerified = true };
            var candidate = unity ? verified : arm with
            {
                state = "disagreement", agreed = false, cases = cases.ToDictionary(k => k.Key, _ => "unknown")
            };
            object Batch(int day) => new
            {
                id = day.ToString("D8"), created = $"2026-01-0{day}T00:00:00Z", context = title,
                format = "task-suite/1", title, results = action == "rescore" ?
                    new { baseline = verified, candidate } : new { baseline = arm, candidate = arm }
            };
            if (action == "rescore") return Task.FromResult(JsonSerializer.SerializeToElement(Batch(2)));
            Assert.Equal("list",action);
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                current = "v1", revision = "test", previous = (string?)null, published = new { v1 = digest },
                choices = new[]{"v1"}, root = "runs", candidates = Array.Empty<object>(),
                suite = new { title, model="fixture", endpoint="local", resources=unity ? new[]{"ADEAP_UNITY_EDITOR"} : Array.Empty<string>() },
                history = new[]{Batch(2),Batch(1)}
            }));
        }
    }

    [Fact]
    public async Task Deliveries_count_cases_and_scroll_both_ways_across_insertions()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var one = new { actual = "wrong", review = new { choiceId = "wrong" }, verdict = "fail" };
            var two = new { actual = "right", review = new { choiceId = "right" }, verdict = "pass" };
            var data = JsonSerializer.SerializeToElement(new
            {
                baseline = new { a = one, b = two, c = one },
                candidate = new { a = two, b = one, c = one }
            });
            Assert.Equal(string.Format(L10n.T("Localization.Adeap.DevDeliverySummary"), 2, 3, 1, 1),
                DevelopmentWindow.DeliverySummary(data));
            var missing = JsonSerializer.SerializeToElement(new { baseline = new { state = "unknown" }, candidate = new { } });
            Assert.Equal(L10n.T("Localization.Adeap.DevNoDeliveryComparison"), DevelopmentWindow.DeliverySummary(missing));
            string body = string.Join("\n", Enumerable.Range(1, 250));
            var window = new EditorDiffWindow("A", body, "B", "a\nb\nc\n" + body);
            try
            {
                window.Show();
                await window.ComparisonTask;
                await Pump();
                var left = window.FindControl<ProtocolJsonEditor>("LeftDocument")!;
                var right = window.FindControl<ProtocolJsonEditor>("RightDocument")!;
                double unit = left.TextArea.TextView.DefaultLineHeight;
                var scroll = (Avalonia.Controls.Primitives.IScrollable)left.TextArea.TextView;
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height,
                    $"{scroll.Extent} {scroll.Viewport} {unit} {left.Document.LineCount}");
                scroll.Offset = new Avalonia.Vector(0, 20 * unit);
                await Pump();
                Assert.InRange(left.TextArea.TextView.ScrollOffset.Y / unit, 19.8, 20.2);
                Assert.InRange(right.TextArea.TextView.ScrollOffset.Y / unit, 22.8, 23.2);
                var other = (Avalonia.Controls.Primitives.IScrollable)right.TextArea.TextView;
                other.Offset = new Avalonia.Vector(0, 50 * unit);
                await Pump();
                Assert.InRange(left.TextArea.TextView.ScrollOffset.Y / unit, 46.8, 47.2);
                window.FindControl<CheckBox>("SyncScroll")!.IsChecked = false;
                other.Offset = new Avalonia.Vector(0, 75 * unit);
                await Pump();
                Assert.InRange(left.TextArea.TextView.ScrollOffset.Y / unit, 46.8, 47.2);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deliveries_filter_failures_and_select_cases_from_the_verified_batch(bool paired)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var good = new { input = "alpha", expected = "X", actual = "X", verdict = "pass" };
            var bad = good with { actual = "Y", verdict = "fail" };
            var candidate = new { A = good, B = bad, C = good };
            var data = paired ? JsonSerializer.SerializeToElement(new { baseline = new { A = bad, B = bad, C = good }, candidate })
                : JsonSerializer.SerializeToElement(new { candidate });
            var view = DeliveryComparison.From(data, DevelopmentWindow.DeliverySummary(data));
            var window = new EditorDiffWindow("A", "", "B", "");
            try
            {
                window.SetDeliveries(view);
                window.Show();
                await window.ComparisonTask;
                var picker = window.FindControl<ComboBox>("CasePicker")!;
                var filter = window.FindControl<CheckBox>("FailedOnly")!;
                var right = window.FindControl<ProtocolJsonEditor>("RightDocument")!;
                var left = window.FindControl<ProtocolJsonEditor>("LeftDocument")!;
                Assert.Equal(4, picker.ItemCount);
                // Desktop ComboBox temporarily presents null while replacing the filtered source.
                await Pump();
                Assert.True(string.IsNullOrEmpty(Assert.IsType<TextBlock>(picker.ItemTemplate!.Build(null)).Text));
                Assert.Contains("\"C\"", right.Text);
                filter.IsChecked = true;
                Assert.Equal(paired ? 2 : 1, picker.ItemCount);
                if (paired)
                {
                    Assert.Equal("A", Assert.IsType<DeliveryCase>(picker.SelectedItem).Id);
                    window.FindControl<Button>("NextCase")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                await window.ComparisonTask;
                Assert.Equal("B", Assert.IsType<DeliveryCase>(picker.SelectedItem).Id);
                Assert.Contains("alpha", left.Text);
                Assert.Contains("\"expected\"", left.Text);
                Assert.Equal(paired, left.Text.Contains("\"actual\""));
                Assert.Contains("\"Y\"", right.Text);
                Assert.DoesNotContain("\"C\"", right.Text);
                await Pump();
                filter.IsChecked = false;
                await Pump();
                filter.IsChecked = true;
                await Pump();
                filter.IsChecked = false;
                picker.SelectedIndex = 0;
                await window.ComparisonTask;
                Assert.Contains("\"C\"", right.Text);
            }
            finally { window.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Development_first_score_has_no_template_column()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var popup = new DevelopmentWindow(new SingleRun());
            try
            {
                popup.Show();
                await Pump();
                Assert.False(popup.FindControl<Expander>("Saved")!.IsExpanded);
                Assert.False(popup.FindControl<TextBlock>("Score")!.IsEffectivelyVisible);
                popup.FindControl<Button>("ResultsTab")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(L10n.T("Localization.Adeap.DevRunSingle"), popup.FindControl<Button>("Run")!.Content);
                Assert.Contains("1/2", popup.FindControl<TextBlock>("Score")!.Text);
                var cells = popup.FindControl<Grid>("Metrics")!.Children.OfType<TextBlock>().Select(t => t.Text);
                Assert.DoesNotContain(L10n.T("Localization.Adeap.DevBaselineColumn"), cells);
                Assert.Contains(L10n.T("Localization.Adeap.DevCandidate"), cells);
            }
            finally { popup.Close(); }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Development_one_click_uses_new_candidate_then_promotes_only_the_selected_batch()
    {
        await fixture.Session.Dispatch(async () =>
        {
            var service = new SingleRun();
            var popup = new DevelopmentWindow(service);
            try
            {
                popup.Show();
                await Pump();
                void Click(string name)
                {
                    var button = popup.FindControl<Button>(name)!;
                    Assert.True(button.IsEnabled, name);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                var history = popup.FindControl<StackPanel>("HistoryPage")!;
                var score = popup.FindControl<Border>("ScorePanel")!;
                Click("ResultsTab");
                Assert.True(score.IsVisible);
                Click("SetupTab");
                Click("Evaluate");
                Assert.False(score.IsVisible);
                Assert.False(history.IsVisible);
                Assert.Equal("prepared", service.RunningId);
                service.Finish.SetResult(true);
                await Pump();
                Assert.True(history.IsVisible);
                Assert.True(score.IsVisible);
                Assert.Equal(0, popup.FindControl<ComboBox>("Batches")!.SelectedIndex);
                Assert.Equal(-1, popup.FindControl<ComboBox>("Prior")!.SelectedIndex);
                var help = popup.FindControl<Expander>("EvidenceInfo")!;
                Assert.True(help.IsEffectivelyVisible);
                Assert.Contains("rawVerified", help.Header!.ToString());
                Assert.Contains("false", Assert.IsType<TextBlock>(help.Content).Text);
                Click("UseResult");
                Assert.False(service.Published);
                Click("Confirm");
                await Pump();
                Assert.True(service.Published);
                Assert.False(history.IsVisible);
                Assert.Equal("A", popup.CurrentChoice!.Id);
                Assert.Equal("v1", popup.CurrentChoice.DefaultId);
                Assert.False(score.IsVisible);
                var reopened = new DevelopmentWindow(service) { RestoreChoice = popup.CurrentChoice };
                try
                {
                    reopened.Show();
                    await Pump();
                    Assert.Equal("A", reopened.CurrentChoice!.Id);
                    Assert.Contains("A", reopened.FindControl<TextBlock>("Plan")!.Text);
                }
                finally { reopened.Close(); }
            }
            finally { popup.Close(); }
            return true;
        }, CancellationToken.None);
    }

    private sealed class SingleRun : IDevelopmentService
    {
        public TaskCompletionSource<bool> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? RunningId { get; private set; }
        public bool Published { get; private set; }
        public async Task<JsonElement> InvokeAsync(string action, string? value = null,
            IReadOnlyDictionary<string,string>? resources = null)
        {
            if (action == "prepare")
            {
                Assert.Equal("v1", value);
                return JsonSerializer.SerializeToElement(new { id = "prepared" });
            }
            if (action == "run")
            {
                RunningId = value;
                await Finish.Task;
            }
            else if (action == "publish")
            {
                Assert.Equal("prepared", JsonSerializer.Deserialize<JsonElement>(value!).GetProperty("target").GetString());
                Published = true;
                return JsonSerializer.SerializeToElement(new { });
            }
            else Assert.Equal("list", action);
            var digest = "sha256:" + new string('a', 64);
            var candidate = new { state = "dual", agreed = true, rawVerified = false, label = "A", snapshot = digest,
                cases = new { a = "fail", b = "pass" } };
            var run = new { id = "12345678", candidateId = "prepared", created = "2026-01-01T00:00:00Z", context = "x",
                format = "task-suite/1", title = "Decision", results = new { candidate } };
            if (action == "run") return JsonSerializer.SerializeToElement(run);
            var published = new Dictionary<string,string> { ["v1"] = "sha256:" + new string('b',64) };
            if (Published) published["A"] = digest;
            return JsonSerializer.SerializeToElement(new {
                current = "v1", revision = "test", previous = (string?)null, published, baselineChoices = new { v1 = new[]{"other"}, A = new[]{"one","two"} }, choiceIds = new[]{"one","two"},
                choices = published.Keys.ToArray(), root = "runs", history = new[]{run},
                candidates = new[]{new { id = "prepared", baseline = "v1", candidate = "A", digest,
                    candidateOnly = true, run.created }},
                suite = new { title = "Decision", model = "fixture", endpoint = "local", resources = Array.Empty<string>() }
            });
        }
    }

    private sealed class PublicationFixture : IDevelopmentService
    {
        public List<string> Actions { get; } = [];
        public Task<JsonElement> InvokeAsync(string action, string? value = null,
            IReadOnlyDictionary<string, string>? resources = null)
        {
            if (action != "list")
            {
                using var request = JsonDocument.Parse(value!);
                Assert.Equal(Actions.Count.ToString(),request.RootElement.GetProperty("revision").GetString());
                string target = action switch { "publish" => "candidate", "switch" => "new", _ => "v3" };
                Assert.Equal(target,request.RootElement.GetProperty("target").GetString());
                Actions.Add(action);
            }
            var digest = "sha256:" + new string('b',64);
            var published = new Dictionary<string,string> { ["v3"] = "sha256:" + new string('a',64) };
            if (Actions.Count > 0) published.Add("new",digest);
            bool active = Actions.LastOrDefault() == "switch";
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                current = active ? "new" : "v3", revision = Actions.Count.ToString(), previous = active ? "v3" : null,
                published, choices = published.Keys.ToArray(), root = "runs", history = Array.Empty<object>(),
                candidates = new[] {new {id="candidate", changedSources = new[] { "agent.definition.json" }, baseline="v3", candidate="new", digest, created="2026-01-01T00:00:00Z"}}
            }));
        }
    }

    private sealed class OfflineHistory : IDevelopmentService
    {
        public Task<JsonElement> InvokeAsync(string action, string? value = null,
            IReadOnlyDictionary<string, string>? resources = null)
        {
            Assert.Equal("list", action);
            object Arm(string reason, string state) => new
            {
                label = "v3", snapshot = "sha256:" + new string('a',64), termination = reason,
                state, cases = new { audit = state == "verified" ? "fail" : "unknown", travel = "pass" }
            };
            object Batch(int day, string context) => new
            {
                id = day.ToString("D8"), created = $"2026-01-0{day}T00:00:00Z", context,
                results = new { baseline = Arm("unchanged_artifact", "verified"),
                    candidate = Arm("maxReworkRounds", day == 1 ? "unverified" : "verified") }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                current = "v3", revision = "test", previous = (string?)null, published = new { v3 = "sha256:" + new string('a',64) },
                choices = new[] {"v2","v3"}, root = "runs", candidates = Array.Empty<object>(),
                history = new[] {Batch(3, "same"), Batch(2, "other"), Batch(1, "same")}
            }));
        }
    }

    private static void Capture(Window window, string name)
    {
        string directory = Environment.GetEnvironmentVariable("ADEAPEDITOR_UI_CAPTURE_DIR") ??
            Path.Combine(Path.GetTempPath(), "adeap-editor-visuals");
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(directory, "adeap-" + name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

}

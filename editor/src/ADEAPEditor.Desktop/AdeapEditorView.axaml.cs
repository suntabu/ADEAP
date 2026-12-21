using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AdeapEditor.Desktop;

public partial class AdeapEditorView : Panel
{
    private AdeapEditorViewModel? _observedModel;
    private bool _moduleRevealPending;

    public AdeapEditorView()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        if (this.FindControl<ProtocolJsonEditor>("SourceEditor") is { } source) source.ReferenceClicked += OnInlineReferenceClick;
        if (this.FindControl<ProtocolJsonEditor>("EffectiveConfigurationViewer") is { } effective)
            effective.ReferenceClicked += OnInlineReferenceClick;
        if (this.FindControl<DependencyGraphView>("DependencyGraph") is { } graph)
        {
            graph.NodePressed += OpenDependencyNode;
            graph.EdgePressed += OpenDependencyEdge;
        }
        DataContextChanged += (_, _) => ObserveModel();
        var modules = this.FindControl<ListBox>("ModuleList")!;
        modules.SelectionChanged += (_, _) => RevealSelection();
        modules.SizeChanged += (_, _) => RevealSelection();

        void RevealSelection()
        {
            if (_moduleRevealPending) return;
            _moduleRevealPending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _moduleRevealPending = false;
                if (modules.IsEffectivelyVisible && modules.SelectedIndex >= 0)
                    modules.ScrollIntoView(modules.SelectedIndex);
            }, DispatcherPriority.Loaded);
        }

        if (this.FindControl<TabControl>("EditorTabs") is { } tabs)
            tabs.SelectionChanged += (_, args) =>
            {
                if (ReferenceEquals(args.Source, tabs) && DataContext is AdeapEditorViewModel model)
                    model.SetActiveTab(tabs.SelectedIndex);
            };
    }

    private void ObserveModel()
    {
        if (_observedModel is not null)
        {
            _observedModel.ModuleJumpRequested -= JumpToModule;
            _observedModel.PackageFileSelected -= ShowSelectedJson;
            _observedModel.TabRequested -= ApplyRequestedTab;
            _observedModel.ReferenceJumpRequested -= JumpToReference;
        }
        _observedModel = DataContext as AdeapEditorViewModel;
        if (_observedModel is not { } model) return;
        model.ModuleJumpRequested += JumpToModule;
        model.PackageFileSelected += ShowSelectedJson;
        model.TabRequested += ApplyRequestedTab;
        model.ReferenceJumpRequested += JumpToReference;
        if (this.FindControl<TabControl>("EditorTabs") is { } tabs) model.SetActiveTab(tabs.SelectedIndex);
    }

    private async void OnOpenAgentClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || !model.CanOpen ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        long version = model.DocumentVersion;
        try
        {
            var selected = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L10n.T("Localization.Adeap.OpenAgent"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(L10n.T("Localization.Adeap.ManifestFilter")) { Patterns = ["agent.manifest.json"] }],
            });
            if (!ReferenceEquals(DataContext, model) || model.DocumentVersion != version || !model.CanOpen) return;
            if (selected.FirstOrDefault()?.TryGetLocalPath() is { } path) await model.OpenPackageAsync(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            if (ReferenceEquals(DataContext, model) && model.DocumentVersion == version && model.CanOpen)
                model.ReportOperationError(error);
        }
    }

    private async void OnOpenClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || !model.CanOpen ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        long version = model.DocumentVersion;
        try
        {
            var selected = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L10n.T("Localization.Adeap.Open"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(L10n.T("Localization.Adeap.OpenFilter")) { Patterns = ["*.json"] }],
            });
            if (!ReferenceEquals(DataContext, model) || model.DocumentVersion != version || !model.CanOpen) return;
            if (selected.FirstOrDefault()?.TryGetLocalPath() is { } path) await model.OpenPathAsync(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            if (ReferenceEquals(DataContext, model) && model.DocumentVersion == version && model.CanOpen)
                model.ReportOperationError(error);
        }
    }

    private void OnDiagnosticSelected(object? sender, SelectionChangedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel { IsValidationCurrent: true } ||
            sender is not ListBox { SelectedItem: AdeapDiagnosticViewModel item } ||
            this.FindControl<ProtocolJsonEditor>("SourceEditor") is not { } editor) return;
        editor.Reveal(item.Offset, item.Length);
    }

    private async void OnRecentClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || sender is not Control { DataContext: EditorRecentEntry entry } ||
            !model.OpenRecentCommand.CanExecute(entry)) return;
        this.FindControl<Button>("RecentOpenButton")?.Flyout?.Hide();
        await model.OpenRecentCommand.ExecuteAsync(entry);
    }

    private async void OnReferenceClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || sender is not Control { DataContext: EditorReferenceLink link }) return;
        this.FindControl<Button>("SourceReferenceLinksButton")?.Flyout?.Hide();
        await model.FollowReferenceAsync(link);
    }

    private async void OnInlineReferenceClick(EditorReferenceLink link)
    {
        if (DataContext is AdeapEditorViewModel model) await model.FollowReferenceAsync(link);
    }

    private async void OpenDependencyNode(EditorDependencyNode node)
    {
        if (DataContext is AdeapEditorViewModel model) await model.OpenDependencyNodeAsync(node);
    }

    private async void OpenDependencyEdge(EditorDependencyEdge edge)
    {
        if (DataContext is AdeapEditorViewModel model) await model.OpenDependencyEdgeAsync(edge);
    }

    private void JumpToModule(EditorOutlineItem section)
        => RevealJson(section.Offset, section.Length);

    private void JumpToReference(int offset, int length)
        => RevealJson(offset, length);

    private void RevealJson(int offset, int length)
    {
        string? name = this.FindControl<TabControl>("EditorTabs")?.SelectedIndex switch
        {
            0 => "SourceEditor",
            1 => "EffectiveConfigurationViewer",
            _ => null,
        };
        if (name is not null) this.FindControl<ProtocolJsonEditor>(name)?.Reveal(offset, length, takeFocus: false);
    }

    private void ApplyRequestedTab(int index)
    {
        if (this.FindControl<TabControl>("EditorTabs") is { } tabs) tabs.SelectedIndex = index;
    }

    private void ShowSelectedJson()
    {
        if (this.FindControl<TabControl>("EditorTabs") is
            { SelectedIndex: 1 or 2 or AdeapEditorViewModel.DependencyGraphTab or AdeapEditorViewModel.WorkflowGraphTab } tabs)
            tabs.SelectedIndex = 0;
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyModifiers == KeyModifiers.Alt && args.Key is Key.Left or Key.Right &&
            DataContext is AdeapEditorViewModel model)
        {
            var command = args.Key == Key.Left ? model.NavigateBackCommand : model.NavigateForwardCommand;
            if (command.CanExecute(null))
            {
                command.Execute(null);
                args.Handled = true;
            }
        }
        else if (args.Key == Key.F && (args.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            if (this.FindControl<TextBox>("SearchBox") is { } search)
            {
                search.Focus();
                search.SelectAll();
                args.Handled = true;
            }
        }
        else if (args.Key == Key.F3)
        {
            args.Handled = true;
            NavigateSearch((args.KeyModifiers & KeyModifiers.Shift) != 0);
        }
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter) return;
        args.Handled = true;
        NavigateSearch((args.KeyModifiers & KeyModifiers.Shift) != 0);
    }

    private void OnPreviousSearchClick(object? sender, RoutedEventArgs args) => NavigateSearch(previous: true);
    private void OnNextSearchClick(object? sender, RoutedEventArgs args) => NavigateSearch(previous: false);

    private async void NavigateSearch(bool previous)
    {
        if (DataContext is not AdeapEditorViewModel model) return;
        Task pending = model.SearchTask;
        await pending;
        if (ReferenceEquals(model, DataContext) && ReferenceEquals(pending, model.SearchTask) &&
            model.StepSearch(previous) is { } hit)
            await RevealSearchHitAsync(model, hit);
    }

    private async void OnSearchHitClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is AdeapEditorViewModel model && sender is Control { DataContext: EditorSearchHitViewModel hit })
            await RevealSearchHitAsync(model, hit);
    }

    private async Task RevealSearchHitAsync(AdeapEditorViewModel model, EditorSearchHitViewModel hit)
    {
        if (!model.ActivateSearchHit(hit) || this.FindControl<TabControl>("EditorTabs") is not { } tabs) return;
        int tab = hit.Target switch { EditorSearchTarget.Effective => 1, EditorSearchTarget.Prompt => 2, _ => 0 };
        tabs.SelectedIndex = tab;
        string query = model.SearchQuery;
        string expectedText = tab switch { 1 => model.EffectiveConfigurationText, 2 => model.PromptMaterialsText, _ => model.Source };
        string expectedPath = model.DocumentPath;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!ReferenceEquals(DataContext, model) || tabs.SelectedIndex != tab ||
                model.SearchQuery != query || model.DocumentPath != expectedPath) return;
            if (tab == 2)
            {
                if (this.FindControl<TextBox>("PromptMaterialsViewer") is not { } textBox || textBox.Text != expectedText) return;
                int start = Math.Clamp(hit.Offset, 0, textBox.Text?.Length ?? 0);
                textBox.Focus();
                textBox.CaretIndex = start;
                textBox.SelectionStart = start;
                textBox.SelectionEnd = Math.Clamp(start + hit.Length, start, textBox.Text?.Length ?? 0);
            }
            else if (this.FindControl<ProtocolJsonEditor>(tab == 0 ? "SourceEditor" : "EffectiveConfigurationViewer") is { } editor &&
                     editor.Text == expectedText)
                editor.Reveal(hit.Offset, hit.Length);
        }, DispatcherPriority.Loaded);
    }

    private async void OnCompareDraftClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || model.GetDraftDiff() is not { } diff ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        this.FindControl<Button>("CompareButton")?.Flyout?.Hide();
        await new EditorDiffWindow(diff.LeftLabel, diff.LeftText, diff.RightLabel, diff.RightText).ShowDialog(owner);
    }

    private (string Manifest, DevelopmentWindow.BaselineChoice? Choice)? _lastBaseline;

    private async void OnDevelopmentClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel { CanEvaluate: true, DevelopmentManifest: { } manifest } model ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        var window = new DevelopmentWindow(manifest)
        {
            RestoreChoice = _lastBaseline is { } last && last.Manifest == manifest ? last.Choice : null
        };
        await window.ShowDialog(owner);
        _lastBaseline = (manifest, window.CurrentChoice);
        if (window.ManifestChanged && model.DevelopmentManifest == manifest && model.CanOpen)
            await model.ReloadAfterPublicationAsync();
    }

    private async void OnCompareSnapshotClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not AdeapEditorViewModel model || model.GetSnapshotComparison() is not { } comparison ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        this.FindControl<Button>("CompareButton")?.Flyout?.Hide();
        await new EditorDiffWindow(comparison).ShowDialog(owner);
    }
}

using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace AdeapEditor.Desktop;

public sealed partial class WorkflowGraphView : UserControl
{
    public WorkflowGraphView()
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<WorkflowDiagram>("PlannedWorkflowDiagram")!.SourceRequested += OpenSource;
    }

    private async void OpenSource(EditorWorkflowNode node)
    {
        if (DataContext is AdeapEditorViewModel model) await model.OpenWorkflowNodeAsync(node);
    }
}

using AdeapEditor.Core;
using AdeapEditor.Desktop;
using System.Text.Json;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class DecisionChoicesTests
{
    private const string Rows = """[{"id":"a","criteria":"中文,🌷"},{"id":"b","criteria":"other"}]""";

    [Fact]
    public void Reorder_round_trip_and_change_only_the_decision_choices()
    {
        string source = """{"kind":"AgentDefinition","parameters":{"question":"?","choices":""" + Rows + "}}";
        var section = AdeapProtocolOutline.Build(source).Single(s => s.Pointer == "/parameters");
        var field = AdeapStructuredModule.Read(source, section).Single(f => f.Name == "choices");
        using var owner = new AdeapEditorViewModel();
        var editor = new EditorStructuredField(field, owner, x => x, []);
        var view = Assert.IsType<DecisionChoices>(editor.Choices);
        Assert.True(view.Table);
        Assert.False(editor.HasChanges);
        view.ShowJsonCommand.Execute(null);
        Assert.Equal(Rows, view.Raw);
        view.ShowTableCommand.Execute(null);
        view.Rows[0].DownCommand.Execute(null);
        Assert.True(editor.HasChanges);
        view.Rows[1].UpCommand.Execute(null);
        Assert.False(editor.HasChanges);
        view.AddCommand.Execute(null);
        Assert.False(view.Validate());
        view.Rows[2].Id = "a";
        view.Rows[2].Criteria = "new";
        Assert.False(view.Validate());
        view.Rows[2].Id = "c";
        view.Rows[2].UpCommand.Execute(null);
        Assert.True(view.Validate());
        view.ShowJsonCommand.Execute(null);
        view.Raw = view.Raw.Replace("new", "x\\ny", StringComparison.Ordinal);
        view.ShowTableCommand.Execute(null);
        Assert.Equal("x\ny", view.Rows[1].Criteria);
        view.Rows[1].Id = "C";
        string revised = AdeapStructuredModule.Replace(source, [editor.Edit]);
        using var updated = JsonDocument.Parse(revised);
        var settings = updated.RootElement.GetProperty("parameters");
        Assert.Equal("?", settings.GetProperty("question").GetString());
        var choices = settings.GetProperty("choices");
        Assert.Equal("中文,🌷", choices[0].GetProperty("criteria").GetString());
        Assert.Equal("C", choices[1].GetProperty("id").GetString());
        Assert.Equal("b", choices[2].GetProperty("id").GetString());
        view.Rows[1].DeleteCommand.Execute(null);
        view.Rows[1].DeleteCommand.Execute(null);
        Assert.False(view.Validate());
    }

    [Theory]
    [InlineData("[{")]
    [InlineData("""[{"id":"a","criteria":"x","extra":true}]""")]
    [InlineData("""[{"id":"a","id":"b","criteria":"x"}]""")]
    public void Unsupported_json_is_preserved(string json)
    {
        var view = new DecisionChoices(Rows, () => { }, x => x);
        view.ShowJsonCommand.Execute(null);
        view.Raw = json;
        view.ShowTableCommand.Execute(null);
        Assert.False(view.Table);
        Assert.NotEmpty(view.Error);
        Assert.Equal(json, view.Materialize());
        view.Raw = Rows;
        view.ShowTableCommand.Execute(null);
        Assert.True(view.Table);
        Assert.False(view.Dirty);
    }
}

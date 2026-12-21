using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class EditorLineDiffTests
{
    [Fact]
    public void Unchanged_text_has_no_changed_ranges()
    {
        EditorLineDiffResult result = EditorLineDiff.Compare("a\r\nb\n", "a\r\nb\n", CancellationToken.None);

        Assert.Empty(result.Hunks);
        Assert.False(result.IsCoarse);
    }

    [Fact]
    public void Insertions_and_deletions_advance_only_the_edited_side()
    {
        const string left = "begin\nkeep\nremoved\nend\n";
        const string right = "begin\nadded\nkeep\nend\n";

        EditorLineDiffResult result = EditorLineDiff.Compare(left, right, CancellationToken.None);

        Assert.Collection(result.Hunks,
            addition => Assert.Equal(new(2, 0, 2, 1), addition),
            deletion => Assert.Equal(new(3, 1, 4, 0), deletion));
        Assert.False(result.IsCoarse);
    }

    [Theory]
    [InlineData("line\r\n", "line\n")]
    [InlineData("line", "line\n")]
    public void Line_endings_remain_part_of_the_comparison(string left, string right)
    {
        EditorLineDiffResult result = EditorLineDiff.Compare(left, right, CancellationToken.None);

        Assert.NotEmpty(result.Hunks);
        Assert.False(result.IsCoarse);
    }

    [Fact]
    public void Large_changed_range_is_explicitly_coarse_and_excludes_unchanged_edges()
    {
        string left = "keep first\n" + string.Concat(Enumerable.Repeat("old\n", 1500)) + "keep last\n";
        string right = "keep first\n" + string.Concat(Enumerable.Repeat("new\n", 1500)) + "keep last\n";

        EditorLineDiffResult result = EditorLineDiff.Compare(left, right, CancellationToken.None);

        Assert.True(result.IsCoarse);
        Assert.Equal(new(2, 1500, 2, 1500), Assert.Single(result.Hunks));
    }
}

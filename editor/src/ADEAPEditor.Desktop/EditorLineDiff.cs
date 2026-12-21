using System;
using System.Collections.Generic;
using System.Threading;

namespace AdeapEditor.Desktop;

internal readonly record struct EditorDiffHunk(int LeftStart, int LeftLength, int RightStart, int RightLength);
internal sealed record EditorLineDiffResult(IReadOnlyList<EditorDiffHunk> Hunks, bool IsCoarse);

internal static class EditorLineDiff
{
    // Lines at the beginning and end are stripped first. This cap bounds both time and table memory.
    private const int MaxTableCells = 2_000_000;

    internal static EditorLineDiffResult Compare(string left, string right, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.Equals(left, right, StringComparison.Ordinal)) return new([], false);
        var a = ReadLines(left, token);
        var b = ReadLines(right, token);
        bool Equal(int i, int j) => a[i].Hash == b[j].Hash &&
            left.AsSpan(a[i].Offset, a[i].Length).SequenceEqual(right.AsSpan(b[j].Offset, b[j].Length));

        int first = 0;
        int leftEnd = a.Count;
        int rightEnd = b.Count;
        while (first < leftEnd && first < rightEnd && Equal(first, first)) first++;
        while (leftEnd > first && rightEnd > first && Equal(leftEnd - 1, rightEnd - 1))
        {
            leftEnd--;
            rightEnd--;
        }

        int m = leftEnd - first;
        int n = rightEnd - first;
        if (m == 0 || n == 0) return new([new(first + 1, m, first + 1, n)], false);
        if ((long)(m + 1) * (n + 1) > MaxTableCells)
            return new([new(first + 1, m, first + 1, n)], true);

        int width = n + 1;
        var suffixMatches = new int[(m + 1) * width];
        for (int i = m - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            for (int j = n - 1; j >= 0; j--)
            {
                int cell = i * width + j;
                suffixMatches[cell] = Equal(first + i, first + j)
                    ? 1 + suffixMatches[cell + width + 1]
                    : Math.Max(suffixMatches[cell + width], suffixMatches[cell + 1]);
            }
        }

        var hunks = new List<EditorDiffHunk>();
        int li = 0, ri = 0;
        while (li < m || ri < n)
        {
            token.ThrowIfCancellationRequested();
            if (li < m && ri < n && Equal(first + li, first + ri))
            {
                li++;
                ri++;
                continue;
            }
            int leftStart = li;
            int rightStart = ri;
            do
            {
                int cell = li * width + ri;
                if (ri == n || li < m && suffixMatches[cell + width] >= suffixMatches[cell + 1]) li++;
                else ri++;
            } while ((li < m || ri < n) && !(li < m && ri < n && Equal(first + li, first + ri)));

            hunks.Add(new(first + leftStart + 1, li - leftStart, first + rightStart + 1, ri - rightStart));
        }
        return new(hunks.ToArray(), false);
    }

    private static List<Line> ReadLines(string text, CancellationToken token)
    {
        var lines = new List<Line>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            if (text[i] is not ('\r' or '\n')) continue;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            AddLine(i + 1);
        }
        AddLine(text.Length);
        return lines;

        void AddLine(int end)
        {
            int length = end - start;
            lines.Add(new(start, length, string.GetHashCode(text.AsSpan(start, length), StringComparison.Ordinal)));
            start = end;
        }
    }

    private readonly record struct Line(int Offset, int Length, int Hash);
}

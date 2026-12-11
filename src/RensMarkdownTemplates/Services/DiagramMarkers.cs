using System.Text.RegularExpressions;
using RensMarkdownTemplates.Models;

namespace RensMarkdownTemplates.Services;

public static class DiagramMarkers
{
    // Own-line only, tolerant of horizontal whitespace and CRLF. Keys use kebab-case.
    private static readonly Regex MarkerLine = new(
        @"^[ \t]*<!--\s*diagram:\s*(?<key>[a-z0-9]+(?:-[a-z0-9]+)*)\s*-->[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    public static readonly Regex KeyFormat =
        new(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled);

    // --- Fence-aware scanning ---

    /// <summary>
    /// Returns (contentStart, contentEnd) ranges for fenced code blocks (``` and ~~~).
    /// Uses CommonMark line-based state machine with 4-column tab stops and container
    /// prefix tracking for blockquotes and list markers.
    /// Markers inside these ranges are ignored by FindReferencedKeys and Substitute.
    /// </summary>
    internal static List<(int start, int end)> GetFencedRanges(string text, bool includeDelimiters = false)
    {
        var ranges = new List<(int, int)>();
        int pos = 0;
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLen = 0;
        int fenceBlockquoteDepth = 0;
        int fenceListBaseIndent = 0;
        int rangeStart = 0;

        while (pos < text.Length)
        {
            int lineEnd = text.IndexOf('\n', pos);
            int nextPos = (lineEnd >= 0) ? lineEnd + 1 : text.Length;
            int lineLen = (lineEnd >= 0 ? lineEnd : text.Length) - pos;

            // Exclude \r from line content for CRLF
            int contentLen = lineLen;
            if (contentLen > 0 && text[pos + contentLen - 1] == '\r')
                contentLen--;

            var line = text.AsSpan(pos, contentLen);
            var (bqDepth, afterBqIndex, afterBqColumn) = StripBlockquotePrefixes(line);

            if (inFence && bqDepth < fenceBlockquoteDepth)
            {
                ranges.Add((rangeStart, pos));
                inFence = false;
            }

            if (!inFence)
            {
                var (contentIndex, baseColumn, hasListPrefix) =
                    StripListContainerPrefixes(line, afterBqIndex, afterBqColumn);
                var (wsEnd, wsColumn) = SkipHorizontalWhitespace(line, contentIndex, baseColumn);
                var visualIndent = wsColumn - baseColumn;

                if (visualIndent <= 3 && line.Length - wsEnd >= 3)
                {
                    char c = line[wsEnd];
                    if (c == '`' || c == '~')
                    {
                        int runLen = 0;
                        while (wsEnd + runLen < line.Length && line[wsEnd + runLen] == c)
                            runLen++;

                        if (runLen >= 3 && IsValidFenceOpener(line, wsEnd, runLen, c))
                        {
                            inFence = true;
                            fenceChar = c;
                            fenceLen = runLen;
                            fenceBlockquoteDepth = bqDepth;
                            fenceListBaseIndent = hasListPrefix ? (baseColumn - afterBqColumn) : 0;
                            rangeStart = includeDelimiters ? pos : nextPos;
                        }
                    }
                }
            }
            else if (bqDepth == fenceBlockquoteDepth)
            {
                var (wsEnd, wsColumn) = SkipHorizontalWhitespace(line, afterBqIndex, afterBqColumn);
                var relativeIndent = (wsColumn - afterBqColumn) - fenceListBaseIndent;

                if (relativeIndent <= 3 && line.Length - wsEnd >= fenceLen && line[wsEnd] == fenceChar)
                {
                    if (IsFenceCloser(line, wsEnd, fenceChar, fenceLen))
                    {
                        ranges.Add((rangeStart, includeDelimiters ? nextPos : pos));
                        inFence = false;
                    }
                }
            }

            pos = nextPos;
        }

        if (inFence)
            ranges.Add((rangeStart, text.Length));

        return ranges;
    }

    private static int AdvanceVisualColumn(int column, char ch) =>
        ch == '\t' ? column + (4 - (column % 4)) : column + 1;

    private static (int Index, int Column) SkipHorizontalWhitespace(
        ReadOnlySpan<char> line, int startIndex, int startColumn)
    {
        int i = startIndex;
        int col = startColumn;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            col = AdvanceVisualColumn(col, line[i]);
            i++;
        }
        return (i, col);
    }

    private static (int Depth, int Index, int Column) StripBlockquotePrefixes(ReadOnlySpan<char> line)
    {
        int i = 0;
        int col = 0;
        int depth = 0;

        while (i < line.Length)
        {
            var (wsEnd, wsCol) = SkipHorizontalWhitespace(line, i, col);
            if (wsCol - col <= 3 && wsEnd < line.Length && line[wsEnd] == '>')
            {
                i = wsEnd + 1;
                col = wsCol + 1;
                depth++;

                // CommonMark consumes one optional space after '>'.
                // A tab after '>' advances to the next 4-column stop, where one column
                // serves as the optional space and any remaining columns remain indent.
                if (i < line.Length && line[i] == ' ')
                {
                    i++;
                    col++;
                }
                else if (i < line.Length && line[i] == '\t')
                {
                    col++;
                }

                continue;
            }
            break;
        }

        return (depth, i, col);
    }

    private static (int Index, int BaseColumn, bool HasListPrefix) StripListContainerPrefixes(
        ReadOnlySpan<char> line, int startIndex, int startColumn)
    {
        int i = startIndex;
        int col = startColumn;
        bool hasListPrefix = false;

        while (i < line.Length)
        {
            var (wsEnd, wsCol) = SkipHorizontalWhitespace(line, i, col);
            if (wsCol - col > 3 || wsEnd >= line.Length)
                break;

            if (TryMatchListMarker(line, wsEnd, wsCol, out var afterMarkerIndex, out var afterMarkerCol))
            {
                i = afterMarkerIndex;
                col = afterMarkerCol;
                hasListPrefix = true;
                continue;
            }

            break;
        }

        return (i, col, hasListPrefix);
    }

    private static bool TryMatchListMarker(
        ReadOnlySpan<char> line, int markerIndex, int markerCol,
        out int afterIndex, out int afterCol)
    {
        afterIndex = markerIndex;
        afterCol = markerCol;

        char ch = line[markerIndex];

        // Unordered list marker ('-', '+', '*') or Pandoc definition list marker (':')
        // followed by horizontal whitespace.
        if ((ch == '-' || ch == '+' || ch == '*' || ch == ':') &&
            markerIndex + 1 < line.Length &&
            (line[markerIndex + 1] == ' ' || line[markerIndex + 1] == '\t'))
        {
            afterIndex = markerIndex + 2;
            afterCol = AdvanceVisualColumn(markerCol + 1, line[markerIndex + 1]);
            return true;
        }

        // Pandoc auto-numbered ordered list marker ('#.' or '#)') followed by whitespace.
        if (ch == '#' &&
            markerIndex + 2 < line.Length &&
            (line[markerIndex + 1] == '.' || line[markerIndex + 1] == ')') &&
            (line[markerIndex + 2] == ' ' || line[markerIndex + 2] == '\t'))
        {
            afterIndex = markerIndex + 3;
            afterCol = AdvanceVisualColumn(markerCol + 2, line[markerIndex + 2]);
            return true;
        }

        // Ordered list marker: 1-9 ASCII digits followed by '.' or ')' and whitespace.
        if (char.IsAsciiDigit(ch))
        {
            int k = markerIndex;
            while (k < line.Length && char.IsAsciiDigit(line[k]) && k - markerIndex < 9)
                k++;
            if (k + 1 < line.Length &&
                (line[k] == '.' || line[k] == ')') &&
                (line[k + 1] == ' ' || line[k + 1] == '\t'))
            {
                int markerWidth = (k - markerIndex) + 1;
                afterIndex = k + 2;
                afterCol = AdvanceVisualColumn(markerCol + markerWidth, line[k + 1]);
                return true;
            }
        }

        return false;
    }

    private static bool IsValidFenceOpener(ReadOnlySpan<char> line, int indent, int runLen, char c)
    {
        if (c == '~')
        {
            // Tilde fences: CommonMark allows any info string, including backticks
            return true;
        }
        // Backtick fences: info string allowed, but must not contain backticks
        for (int i = indent + runLen; i < line.Length; i++)
        {
            if (line[i] == '`') return false;
        }
        return true;
    }

    private static bool IsFenceCloser(ReadOnlySpan<char> line, int indent, char fenceChar, int minLen)
    {
        int runLen = 0;
        while (indent + runLen < line.Length && line[indent + runLen] == fenceChar)
            runLen++;
        if (runLen < minLen) return false;
        // Rest of line must be whitespace only
        for (int i = indent + runLen; i < line.Length; i++)
        {
            if (line[i] != ' ' && line[i] != '\t') return false;
        }
        return true;
    }

    private static bool IsInFencedRange(int index, List<(int start, int end)> ranges)
    {
        foreach (var (start, end) in ranges)
        {
            if (index >= start && index < end)
                return true;
        }
        return false;
    }

    // PDF path: distinct keys referenced in a body (outside fenced code blocks).
    public static HashSet<string> FindReferencedKeys(string markdown)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var fencedRanges = GetFencedRanges(markdown);
        foreach (Match m in MarkerLine.Matches(markdown))
        {
            if (IsInFencedRange(m.Index, fencedRanges)) continue;
            keys.Add(m.Groups["key"].Value);
        }
        return keys;
    }

    // PDF path: replace each marker line with resolve(key). A null result drops the marker line.
    // Markers inside fenced code blocks are left untouched.
    public static string Substitute(string markdown, Func<string, string?> resolve)
    {
        var fencedRanges = GetFencedRanges(markdown);
        return MarkerLine.Replace(markdown, m =>
        {
            if (IsInFencedRange(m.Index, fencedRanges)) return m.Value;
            var key = m.Groups["key"].Value;
            var replacement = resolve(key);
            return replacement ?? "";
        });
    }

    // Web path: resolve rendered HTML into alternating html / diagram segments.
    // Unknown keys silently omitted. Same key twice => two instances with distinct
    // sequential DiagramIndex (global counter). Duplicate frontmatter keys: first wins.
    public sealed record BodySegment(string? Html, LearningDiagram? Diagram, int DiagramIndex);

    public static List<BodySegment> ResolveSegments(string html, IReadOnlyList<LearningDiagram> diagrams)
    {
        var segments = new List<BodySegment>();
        var usedKeys = new Dictionary<string, LearningDiagram>(StringComparer.Ordinal);
        var globalIndex = 0;

        // Build first-wins lookup
        foreach (var d in diagrams)
        {
            if (!string.IsNullOrWhiteSpace(d.Key) && !usedKeys.ContainsKey(d.Key))
                usedKeys[d.Key] = d;
        }

        var lastIndex = 0;
        foreach (Match m in MarkerLine.Matches(html))
        {
            var key = m.Groups["key"].Value;

            // Emit html segment for text before this marker
            var before = html[lastIndex..m.Index];
            if (before.Length > 0)
                segments.Add(new BodySegment(before, null, 0));

            // Emit diagram segment if key is known
            if (usedKeys.TryGetValue(key, out var diagram))
            {
                segments.Add(new BodySegment(null, diagram, globalIndex));
                globalIndex++;
            }
            // Unknown keys: silently omitted (no segment emitted)

            lastIndex = m.Index + m.Length;
        }

        // Emit remaining html after last marker
        if (lastIndex < html.Length)
            segments.Add(new BodySegment(html[lastIndex..], null, 0));

        return segments;
    }

    /// <summary>
    /// Returns keys that appear more than once across diagrams with non-blank keys.
    /// Used by callers to emit one warning per duplicate. The CI backstop is the hygiene test.
    /// </summary>
    public static HashSet<string> FindDuplicateKeys(IReadOnlyList<LearningDiagram> diagrams)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in diagrams)
        {
            if (!string.IsNullOrWhiteSpace(d.Key) && !seen.Add(d.Key))
                duplicates.Add(d.Key);
        }
        return duplicates;
    }
}

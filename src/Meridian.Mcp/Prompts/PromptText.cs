using ModelContextProtocol;

namespace Meridian.Mcp.Prompts;

/// <summary>
/// Text helpers shared by the MCP prompt builders: Markdown section extraction from the
/// repository guides the prompts quote, and code fences that caller-supplied text cannot close.
/// </summary>
internal static class PromptText
{
    /// <summary>
    /// A caller-argument failure, reported to the client as JSON-RPC "invalid params" with the
    /// message intact so it can correct the request.
    /// </summary>
    public static McpProtocolException InvalidArgument(string message) =>
        new(message, McpErrorCode.InvalidParams);

    /// <summary>
    /// Appends <paramref name="content"/> inside a fence one backtick longer than the longest
    /// backtick run it contains, so pasted text cannot end the block and continue as prompt prose.
    /// </summary>
    public static void AppendFenced(StringBuilder sb, string content, string language)
    {
        var longestRun = 0;
        var run = 0;
        foreach (var c in content)
        {
            run = c == '`' ? run + 1 : 0;
            longestRun = Math.Max(longestRun, run);
        }

        var fence = new string('`', Math.Max(3, longestRun + 1));
        sb.Append(fence).AppendLine(language);
        sb.AppendLine(content.TrimEnd('\r', '\n'));
        sb.AppendLine(fence);
    }

    /// <summary>
    /// Returns the first Markdown section whose heading text satisfies
    /// <paramref name="headingMatches"/>: the heading line through the line before the next
    /// heading of the same or a higher level. Headings inside fenced code blocks are ignored, and
    /// trailing blank lines and horizontal rules are dropped. Returns <see langword="null"/> when
    /// no heading matches.
    /// </summary>
    public static string? ExtractSection(string markdown, Func<string, bool> headingMatches)
    {
        var section = new List<string>();
        var sectionLevel = 0;
        string? fence = null;

        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.TrimStart();

            if (fence is null && trimmed.StartsWith("```", StringComparison.Ordinal))
                fence = new string('`', trimmed.TakeWhile(c => c == '`').Count());
            else if (fence is not null && trimmed.StartsWith(fence, StringComparison.Ordinal) && trimmed.Trim('`').Length == 0)
                fence = null;
            else if (fence is null && HeadingLevel(line) is > 0 and var level)
            {
                if (sectionLevel > 0 && level <= sectionLevel)
                    break;
                if (sectionLevel == 0 && headingMatches(line[level..].Trim()))
                    sectionLevel = level;
            }

            if (sectionLevel > 0)
                section.Add(line);
        }

        while (section.Count > 0 && (section[^1].Trim().Length == 0 || section[^1].Trim() == "---"))
            section.RemoveAt(section.Count - 1);

        return section.Count == 0 ? null : string.Join('\n', section);
    }

    private static int HeadingLevel(string line)
    {
        var level = line.TakeWhile(c => c == '#').Count();
        return level is > 0 and <= 6 && line.Length > level && line[level] == ' ' ? level : 0;
    }
}

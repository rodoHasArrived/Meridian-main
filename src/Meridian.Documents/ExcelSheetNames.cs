using System.Text;

namespace Meridian.Documents;

/// <summary>
/// Turns report table titles into worksheet names Excel accepts: no reserved characters, at most
/// 31 characters, and unique within one workbook.
/// </summary>
internal static class ExcelSheetNames
{
    /// <summary>Excel's limit on the length of a worksheet name.</summary>
    public const int MaxLength = 31;

    /// <summary>
    /// Returns a valid sheet name for <paramref name="title"/> that is not yet in
    /// <paramref name="used"/>, and records it there. A repeated title gets a numeric suffix
    /// starting at 2.
    /// </summary>
    public static string Unique(string title, HashSet<string> used)
    {
        var baseName = Sanitize(title);
        var candidate = baseName;
        var suffix = 2;
        while (!used.Add(candidate))
        {
            // Trim to 25 so even a long suffix keeps the name within Excel's 31-char limit.
            var trimmed = baseName.Length > 25 ? baseName[..25] : baseName;
            candidate = $"{trimmed} {suffix++}";
        }

        return candidate;
    }

    /// <summary>
    /// Replaces the characters Excel forbids in a sheet name with spaces, trims the result,
    /// substitutes "Sheet" for an empty name and truncates to <see cref="MaxLength"/>.
    /// </summary>
    public static string Sanitize(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var character in title)
            builder.Append(character is '\\' or '/' or '?' or '*' or '[' or ']' or ':' ? ' ' : character);
        var cleaned = builder.ToString().Trim();
        if (cleaned.Length == 0)
            cleaned = "Sheet";
        return cleaned.Length > MaxLength ? cleaned[..MaxLength] : cleaned;
    }
}

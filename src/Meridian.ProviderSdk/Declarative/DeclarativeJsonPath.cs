using System.Text.Json;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// A constrained, inspectable JSON path: <c>$</c> followed by up to 16 <c>.name</c>,
/// <c>["literal.name"]</c> or <c>[index]</c> segments. Every segment names one value.
/// There are no wildcards, filters, recursion or expressions.
/// </summary>
public sealed class DeclarativeJsonPath
{
    private const int MaxSegments = 16;
    private readonly Segment[] _segments;

    private DeclarativeJsonPath(string text, Segment[] segments)
    {
        Text = text;
        _segments = segments;
    }

    /// <summary>The original path text.</summary>
    public string Text { get; }

    /// <summary>Parses a path, returning false with a reason when it is outside the supported subset.</summary>
    public static bool TryParse(string? text, out DeclarativeJsonPath? path, out string? error)
    {
        path = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text) || text[0] != '$')
        {
            error = "A path must start with '$'.";
            return false;
        }

        var segments = new List<Segment>();
        var i = 1;
        while (i < text.Length)
        {
            if (segments.Count == MaxSegments)
            {
                error = $"A path may have at most {MaxSegments} segments.";
                return false;
            }

            if (text[i] == '.')
            {
                var start = ++i;
                while (i < text.Length && IsNameChar(text[i]))
                    i++;
                if (i == start)
                {
                    error = $"Expected a property name at position {start}.";
                    return false;
                }

                segments.Add(new Segment(text[start..i], -1));
            }
            else if (text[i] == '[' && i + 1 < text.Length && text[i + 1] == '"')
            {
                // Valet and similar feeds use periods inside a single JSON property name.
                // Permit the same name components as dot notation, with no escape sequences.
                i += 2;
                var start = i;
                while (true)
                {
                    var component = i;
                    while (i < text.Length && IsNameChar(text[i]))
                        i++;
                    if (i == component)
                    {
                        error = $"Expected a property name at position {component}.";
                        return false;
                    }

                    if (i >= text.Length || text[i] != '.')
                        break;
                    i++;
                }

                if (i + 1 >= text.Length || text[i] != '"' || text[i + 1] != ']')
                {
                    error = $"Invalid quoted property at position {start}.";
                    return false;
                }

                segments.Add(new Segment(text[start..i], -1));
                i += 2;
            }
            else if (text[i] == '[')
            {
                var start = ++i;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
                if (i == start || i >= text.Length || text[i] != ']' || i - start > 6)
                {
                    error = $"Expected a non-negative array index at position {start}.";
                    return false;
                }

                segments.Add(new Segment(null, int.Parse(text.AsSpan(start, i - start), System.Globalization.CultureInfo.InvariantCulture)));
                i++;
            }
            else
            {
                error = $"Unsupported character '{text[i]}' at position {i}. Expected a property or array index.";
                return false;
            }
        }

        path = new DeclarativeJsonPath(text, segments.ToArray());
        return true;
    }

    /// <summary>Parses a path that has already been validated.</summary>
    public static DeclarativeJsonPath Parse(string text)
        => TryParse(text, out var path, out var error) ? path! : throw new FormatException(error);

    /// <summary>
    /// Reads the value the path names. Returns false when any segment is absent or has the wrong
    /// shape; a present JSON <c>null</c> returns true with a <see cref="JsonValueKind.Null"/> value.
    /// </summary>
    public bool TryRead(JsonElement root, out JsonElement value)
    {
        value = root;
        foreach (var segment in _segments)
        {
            if (segment.Name is not null)
            {
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment.Name, out value))
                    return false;
            }
            else if (value.ValueKind != JsonValueKind.Array || segment.Index >= value.GetArrayLength())
            {
                return false;
            }
            else
            {
                value = value[segment.Index];
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    private static bool IsNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private readonly record struct Segment(string? Name, int Index);
}

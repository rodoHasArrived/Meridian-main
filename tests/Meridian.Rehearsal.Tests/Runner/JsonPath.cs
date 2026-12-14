using System.Text.Json;

namespace Meridian.Rehearsal.Tests.Runner;

/// <summary>
/// The small JSON path dialect scenarios use: <c>$</c>, <c>.name</c>, <c>[n]</c> and
/// <c>[?name=='value']</c>, which selects the first array element whose property equals the value.
/// The filter name may be a dotted path into the element, as in <c>[?source.transactionId=='x']</c>.
/// </summary>
public static class JsonPath
{
    public static bool TrySelect(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        if (string.IsNullOrEmpty(path) || path[0] != '$')
            throw new FormatException($"JSON path '{path}' must start with '$'.");

        var position = 1;
        while (position < path.Length)
        {
            if (path[position] == '.')
            {
                var end = position + 1;
                while (end < path.Length && path[end] != '.' && path[end] != '[')
                    end++;
                var name = path[(position + 1)..end];
                if (name.Length == 0)
                    throw new FormatException($"JSON path '{path}' has an empty property name.");
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
                    return false;
                position = end;
            }
            else if (path[position] == '[')
            {
                var close = path.IndexOf(']', position);
                if (close < 0)
                    throw new FormatException($"JSON path '{path}' has an unclosed '['.");
                var inner = path[(position + 1)..close];
                if (value.ValueKind != JsonValueKind.Array)
                    return false;
                if (inner.StartsWith('?'))
                {
                    var separator = inner.IndexOf("==", StringComparison.Ordinal);
                    if (separator < 0 || inner.Length < separator + 4 || inner[separator + 2] != '\'' || inner[^1] != '\'')
                        throw new FormatException($"JSON path '{path}' filter must look like [?name=='value'].");
                    var name = inner[1..separator];
                    var expected = inner[(separator + 3)..^1];
                    var found = false;
                    foreach (var element in value.EnumerateArray())
                    {
                        if (TrySelect(element, "$." + name, out var candidate)
                            && string.Equals(Text(candidate), expected, StringComparison.Ordinal))
                        {
                            value = element;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                        return false;
                }
                else
                {
                    if (!int.TryParse(inner, out var index) || index < 0)
                        throw new FormatException($"JSON path '{path}' has a bad index '{inner}'.");
                    if (index >= value.GetArrayLength())
                        return false;
                    value = value[index];
                }

                position = close + 1;
            }
            else
            {
                throw new FormatException($"JSON path '{path}' has an unexpected '{path[position]}' at {position}.");
            }
        }

        return true;
    }

    /// <summary>The text an assertion compares: a string's value, or the raw token for anything else.</summary>
    public static string Text(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() ?? string.Empty : element.GetRawText();
}

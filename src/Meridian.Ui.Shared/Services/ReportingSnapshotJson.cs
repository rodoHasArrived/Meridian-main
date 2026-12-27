using System.Text.Json;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The JSON shape checks shared by the file-backed reporting run store and reporting schedule
/// store when they read a versioned snapshot or migrate an unversioned (legacy v1) one.
/// Both stores refuse ambiguous input rather than guess: a duplicated property name (compared
/// without case) or an unversioned root that is not exactly <c>{ "&lt;collection&gt;": ... }</c>
/// throws <see cref="InvalidDataException"/>.
/// </summary>
internal static class ReportingSnapshotJson
{
    /// <summary>
    /// Requires an unversioned snapshot root to be an object whose only property is
    /// <paramref name="collectionProperty"/> (compared without case).
    /// </summary>
    public static void EnsureLegacyRootShape(
        JsonElement root,
        string collectionProperty,
        string description)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Legacy {description} root is not an object.");
        }

        var properties = root.EnumerateObject().ToArray();
        if (properties.Length != 1
            || !string.Equals(
                properties[0].Name,
                collectionProperty,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Unversioned {description} does not match the committed v1 root shape.");
        }
    }

    /// <summary>Finds the first property named <paramref name="propertyName"/>, compared without case.</summary>
    public static bool TryGetPropertyIgnoreCase(
        JsonElement element,
        string propertyName,
        out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Throws when any object in <paramref name="element"/>, at any depth, repeats a property
    /// name (compared without case).
    /// </summary>
    public static void EnsureNoDuplicateProperties(JsonElement element, string description)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException(
                        $"{description} contains duplicate JSON property '{property.Name}'.");
                }

                EnsureNoDuplicateProperties(property.Value, description);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                EnsureNoDuplicateProperties(item, description);
            }
        }
    }
}

using System.Text.Json;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Explicit server refusals. None means no classified refusal, never guaranteed access.</summary>
public enum StreamControlRejection
{
    None,
    NotAuthenticated,
    AuthenticationFailed,
    NotAuthorized,
    InsufficientSubscription,
    ConnectionLimit,
    SymbolLimit,
    InvalidChannel,
    Other
}

/// <summary>Reject ambiguous control evidence without treating an unrelated bad tick as a failed handshake.</summary>
internal static class StreamControlFields
{
    // The normal path uses the runtime's duplicate-name check. Only a rejected
    // frame needs a second parse and per-record isolation.
    public static JsonDocument ParseFrame(string json, out bool inspectNames)
    {
        try
        {
            inspectNames = false;
            return JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            inspectNames = true;
            return JsonDocument.Parse(json);
        }
    }

    // System.Text.Json defers decoding some escaped text until GetString or ValueEquals.
    // A malformed event name must not prevent the control scan from finding a later refusal.
    public static bool IsType(JsonElement row, ReadOnlySpan<byte> key, ReadOnlySpan<byte> expected)
    {
        try
        {
            return row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
                field.ValueKind == JsonValueKind.String && field.ValueEquals(expected);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static string? ReadToken(JsonElement row, ReadOnlySpan<byte> key)
    {
        try
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(key, out var field) ||
                field.ValueKind != JsonValueKind.String)
                return null;
            var token = field.GetString();
            if (string.IsNullOrEmpty(token))
                return null;
            foreach (var c in token)
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                    return null;
            return token;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool HasAmbiguousNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().Any(HasAmbiguousNames);
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || HasAmbiguousNames(property.Value))
                    return true;
        }
        catch (InvalidOperationException)
        {
            // The JSON string is syntactically valid but its name cannot be decoded.
            return true;
        }
        return false;
    }

    public static bool Ambiguous(JsonElement frame, ReadOnlySpan<byte> discriminator)
    {
        if (frame.ValueKind != JsonValueKind.Array)
            return AmbiguousMessage(frame, discriminator);
        foreach (var element in frame.EnumerateArray())
            if (AmbiguousMessage(element, discriminator))
                return true;
        return false;
    }

    private static bool AmbiguousMessage(JsonElement element, ReadOnlySpan<byte> discriminator)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        // TryGetProperty takes the last value. Examine every discriminator so a
        // later success or financial record cannot hide an earlier rejection.
        foreach (var field in element.EnumerateObject())
        {
            try
            {
                if (!field.NameEquals(discriminator) || field.Value.ValueKind != JsonValueKind.String)
                    continue;
                var type = field.Value;
                if (type.ValueEquals("status"u8) || type.ValueEquals("subscription"u8) ||
                    type.ValueEquals("error"u8) || type.ValueEquals("success"u8))
                    return HasAmbiguousNames(element);
            }
            catch (InvalidOperationException)
            {
                // Keep looking for recognizable control evidence in the rest of this row.
            }
        }
        return false;
    }
}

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
        catch (JsonException)
        {
            inspectNames = true;
            return JsonDocument.Parse(json);
        }
    }

    public static bool HasDuplicateNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().Any(HasDuplicateNames);
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!names.Add(property.Name) || HasDuplicateNames(property.Value))
                return true;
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
            if (!field.NameEquals(discriminator) || field.Value.ValueKind != JsonValueKind.String)
                continue;
            var type = field.Value;
            if (!type.ValueEquals("status"u8) && !type.ValueEquals("subscription"u8) &&
                !type.ValueEquals("error"u8) && !type.ValueEquals("success"u8))
                continue;
            return HasDuplicateNames(element);
        }
        return false;
    }
}

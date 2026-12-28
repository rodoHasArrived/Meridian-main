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
            // Allocate only on the infrequent control path.
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name))
                    return true;
            return false;
        }
        return false;
    }
}

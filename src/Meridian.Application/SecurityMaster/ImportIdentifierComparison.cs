using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>Compares incoming identifier assertions with the receiving record at review time.</summary>
internal sealed record ImportIdentifierComparison(string[] Missing, bool PrimaryDiffers)
{
    public static ImportIdentifierComparison Compare(
        IReadOnlyList<SecurityIdentifierDto> incoming, IReadOnlyList<SecurityIdentifierDto> held, DateTimeOffset asOf)
    {
        var current = held.Where(id => SecurityMasterExchangeExporter.IsCurrent(id.ValidFrom, id.ValidTo, asOf)).ToArray();
        var heldKeys = current.Select(Key).ToHashSet();
        var missing = incoming.Where(id => !heldKeys.Contains(Key(id)))
            .Select(static id => $"{id.Kind}:{id.Value}")
            .ToArray();
        var primaries = current.Where(static id => id.IsPrimary).Select(Key).ToHashSet();
        var primaryDiffers = incoming.Any(id => id.IsPrimary && !primaries.Contains(Key(id)));
        return new(missing, primaryDiffers);
    }

    private static (SecurityIdentifierKind Kind, string Value, string Scope) Key(SecurityIdentifierDto id)
        => (id.Kind, SecurityIdentifierNormalizer.NormalizeValue(id.Kind, id.Value), SecurityIdentifierNormalizer.GetIdentityScope(id));
}

using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Compares what a row states with what is stored. A create rewrites declared aliases, convention labels and
/// nested rows to their stored spelling, so a row is compared as the create would store it; otherwise loading
/// an unchanged file twice would report differences nobody made.
/// </summary>
internal static class SecurityStatedTerms
{
    /// <summary>The terms <paramref name="incoming"/> states with another value than the stored documents.</summary>
    public static IReadOnlyList<string> Changed(JsonElement storedCommon, JsonElement storedAsset, CreateSecurityRequest incoming)
    {
        var written = AsWritten(incoming);
        return
        [
            .. SecurityMasterImportPlanner.DiffTopLevel("commonTerms", storedCommon, incoming.CommonTerms, written?.Common ?? default),
            .. SecurityMasterImportPlanner.DiffTopLevel("assetSpecificTerms",
                Canonical(incoming.AssetClass, storedAsset), Canonical(incoming.AssetClass, incoming.AssetSpecificTerms), written?.Asset ?? default)
        ];
    }

    /// <summary>The terms <paramref name="incoming"/> states with another value than an earlier proposal.</summary>
    public static IReadOnlyList<string> Changed(CreateSecurityRequest proposed, CreateSecurityRequest incoming)
    {
        var written = AsWritten(proposed);
        return Changed(written?.Common ?? proposed.CommonTerms, written?.Asset ?? proposed.AssetSpecificTerms, incoming);
    }

    /// <summary>
    /// The documents a create of <paramref name="request"/> would store, or null when it would be refused or
    /// would drop a term the row states.
    /// </summary>
    private static (JsonElement Common, JsonElement Asset)? AsWritten(CreateSecurityRequest request)
    {
        try
        {
            var assetClass = SecurityAssetClassCatalog.Canonicalize(request.AssetClass);
            if (SecurityUndeclaredTerms.InAssetTerms(assetClass, request.AssetSpecificTerms).Count > 0)
                return null;
            var result = SecurityMasterCommandFacade.Create(SecurityMasterMapping.ToCreateCommand(request with { AssetClass = assetClass }));
            if (!result.IsSuccess || result.Snapshot is null)
                return null;
            var projection = SecurityMasterMapping.ToProjection(result.Snapshot, null);
            return (projection.CommonTerms, projection.AssetSpecificTerms);
        }
        catch (Exception refusal) when (refusal is InvalidOperationException or ArgumentException or FormatException or JsonException)
        {
            return null;
        }
    }

    private static JsonElement Canonical(string assetClass, JsonElement terms)
    {
        try
        {
            return SecurityMasterMapping.CanonicalizeDeclaredAliases(SecurityAssetClassCatalog.Canonicalize(assetClass), terms);
        }
        catch (InvalidOperationException)
        {
            // Two spellings with different values: compare them as stated.
            return terms;
        }
    }
}

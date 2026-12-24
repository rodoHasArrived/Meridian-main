using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

// What a write may state: every populated term must be one the class stores, and a term the record
// never carried must not turn into a number when the record is written again.
public sealed partial class SecurityMasterService
{
    /// <summary>
    /// Refuses a create that supplies a term the class does not store. The codec ignores such a key, so
    /// the operator would be told the create succeeded and the term would be gone. A profile envelope is
    /// stored verbatim and governed by its approved profile, so it is not walked here.
    /// </summary>
    private static void EnsureCreateTermsAreDeclared(CreateSecurityRequest request)
    {
        var paths = UndeclaredPaths(SecurityUndeclaredTerms.CommonPrefix,
            SecurityUndeclaredTerms.InCommonTerms(request.AssetClass, request.CommonTerms)).ToList();
        if (!IsProfileBackedCustomAsset(assetClass: null, request.AssetSpecificTerms))
        {
            paths.AddRange(UndeclaredPaths(SecurityUndeclaredTerms.AssetPrefix, UndeclaredAssetTerms(request.AssetClass, request.AssetSpecificTerms)));
        }

        if (paths.Count > 0)
            throw UndeclaredTermsRefusal(request.AssetClass, paths, "Nothing was created");
    }

    /// <summary>
    /// The request-side refusals of an amendment that replaces the terms of <paramref name="current"/>, run
    /// without writing. The workbench calls it before it stages an edit, so staging and publishing cannot
    /// disagree about what the record may say.
    /// </summary>
    internal static void EnsureTermsReplacementIsWritable(SecurityProjectionRecord current, JsonElement terms)
    {
        EnsureAssetClassIsRecognizedHere(current);
        EnsureClassificationTextIsUnambiguous(current.AssetClass, terms);
        ScheduleTermsWriteRules.EnsureAmendmentDoesNotPromoteStrayContainers(current.AssetClass, current.AssetSpecificTerms, terms);
        EnsureAssetClassRoundTripsSafely(current, terms);
        _ = MapRequestOrRefuse(() => ToAmendCommand(
            new AmendSecurityTermsRequest(current.SecurityId, current.Version, null, terms, [], [], DateTimeOffset.UtcNow,
                SecurityMasterWriteAuthority.WorkbenchSourceSystem, "preflight", null, null), current));
    }

    /// <summary>
    /// The amendment side of <see cref="EnsureCreateTermsAreDeclared"/>. Residue the stored document
    /// already carries, resubmitted unchanged because the amendment was built from that document, is not
    /// a new assertion: it is dropped as it always was, and named in the log.
    /// </summary>
    private void EnsureAmendTermsAreDeclared(
        AmendSecurityTermsRequest request, SecurityProjectionRecord current, SecurityProjectionRecord kindSource)
    {
        var paths = new List<string>();
        var residue = new List<string>();
        if (request.CommonTerms is JsonElement common)
        {
            Collect(SecurityUndeclaredTerms.CommonPrefix,
                SecurityUndeclaredTerms.InCommonTerms(kindSource.AssetClass, common),
                SecurityUndeclaredTerms.InCommonTerms(kindSource.AssetClass, current.CommonTerms));
        }

        if (request.AssetSpecificTermsPatch is JsonElement patch && !IsProfileBackedCustomAsset(current.AssetClass, patch))
        {
            Collect(SecurityUndeclaredTerms.AssetPrefix,
                UndeclaredAssetTerms(kindSource.AssetClass, patch),
                UndeclaredAssetTerms(kindSource.AssetClass, current.AssetSpecificTerms));
        }

        if (paths.Count > 0)
            throw UndeclaredTermsRefusal(kindSource.AssetClass, paths, "Nothing was amended");
        if (residue.Count > 0)
        {
            _logger.LogWarning(
                "Amending {SecurityId} drops undeclared stored terms that no reader uses: {UndeclaredFields}",
                current.SecurityId, residue);
        }

        void Collect(string prefix, IReadOnlyList<SecurityUndeclaredTerms.Undeclared> submitted, IReadOnlyList<SecurityUndeclaredTerms.Undeclared> retained)
        {
            var asserted = SecurityUndeclaredTerms.ExceptRetained(submitted, retained);
            paths.AddRange(UndeclaredPaths(prefix, asserted));
            residue.AddRange(UndeclaredPaths(prefix, submitted.Except(asserted)));
        }
    }

    private static IEnumerable<string> UndeclaredPaths(string prefix, IEnumerable<SecurityUndeclaredTerms.Undeclared> undeclared)
        => undeclared.Select(item => $"{prefix}.{item.Path}");

    /// <summary>
    /// The undeclared asset terms, with a bond's legacy nested <c>coupon</c> object judged by member: one
    /// that only repeats the flat keys loses nothing, and one the flat keys do not carry is named.
    /// </summary>
    private static IReadOnlyList<SecurityUndeclaredTerms.Undeclared> UndeclaredAssetTerms(string assetClass, JsonElement terms)
    {
        var undeclared = SecurityUndeclaredTerms.InAssetTerms(assetClass, terms);
        if (undeclared.Count == 0
            || !SecurityAssetClassCatalog.GetOrDefault(assetClass).CarriesBondCouponStructure
            || !terms.TryGetProperty("coupon", out var nested)
            || nested.ValueKind != JsonValueKind.Object)
        {
            return undeclared;
        }

        var lost = OrphanedCouponStructure(terms);
        var members = nested.EnumerateObject()
            .Where(member => SecurityAssetTermsSchema.IsPopulatedTermValue(member.Value)
                && (NestedCouponMembers.All(known => known.Nested != member.Name) || lost.Contains($"coupon.{member.Name}")))
            .Select(static member => new SecurityUndeclaredTerms.Undeclared($"coupon.{member.Name}", member.Value));
        return undeclared.Where(static item => item.Path != "coupon").Concat(members).ToArray();
    }

    private static SecurityMasterWriteRefusedException UndeclaredTermsRefusal(string assetClass, IReadOnlyList<string> paths, string outcome)
    {
        // The stem names the bare key, as the refusal always has for asset terms; a common term says where it was.
        var named = paths.Select(static path => path.StartsWith($"{SecurityUndeclaredTerms.AssetPrefix}.", StringComparison.Ordinal)
            ? $"'{path[(SecurityUndeclaredTerms.AssetPrefix.Length + 1)..]}'"
            : $"'{path}'");
        return new SecurityMasterWriteRefusedException(
            $"{assetClass} does not store {string.Join(", ", named)}. {outcome}; correct the field name (names are case-sensitive) or remove it.")
        {
            Code = SecurityUndeclaredTerms.Code,
            AffectedFields = paths
        };
    }

    /// <summary>
    /// Maps the amendment in Write mode. A bond recorded without its coupon rate stays amendable: terms that
    /// keep the coupon type and still state no rate assert nothing new about it. The typed command cannot
    /// hold "no rate", so it carries 0, and <see cref="KeepAbsentCouponAbsent"/> restores the absence.
    /// </summary>
    private static Meridian.FSharp.Domain.AmendTerms ToAmendCommand(AmendSecurityTermsRequest request, SecurityProjectionRecord current)
    {
        if (LeavesCouponAbsent(current, request.AssetSpecificTermsPatch))
        {
            var terms = JsonNode.Parse(request.AssetSpecificTermsPatch!.Value.GetRawText())!.AsObject();
            terms["couponRate"] = 0m;
            request = request with { AssetSpecificTermsPatch = JsonSerializer.SerializeToElement(terms) };
        }

        return SecurityMasterMapping.ToAmendCommand(request, current);
    }

    /// <summary>True when the stored bond has no coupon rate and the replacement terms keep it that way, under the same coupon type.</summary>
    private static bool LeavesCouponAbsent(SecurityProjectionRecord stored, JsonElement? replacement)
        => replacement is { ValueKind: JsonValueKind.Object } terms
            && LacksCouponRate(stored.AssetClass, stored.AssetSpecificTerms)
            && LacksCouponRate(stored.AssetClass, terms)
            && string.Equals(SelectedCouponArm(stored.AssetSpecificTerms), SelectedCouponArm(terms), StringComparison.Ordinal);

    /// <summary>True for a bond whose coupon type has a rate and whose terms state none, flat or nested.</summary>
    private static bool LacksCouponRate(string assetClass, JsonElement terms)
        => SecurityAssetClassCatalog.GetOrDefault(assetClass).CarriesBondCouponStructure
            && terms.ValueKind == JsonValueKind.Object
            && CouponArmReads(SelectedCouponArm(terms), "couponRate")
            && !CarriesValue(terms, "couponRate")
            && !(terms.TryGetProperty("coupon", out var nested) && nested.ValueKind == JsonValueKind.Object && CarriesValue(nested, "rate"));

    /// <summary>
    /// Keeps an absent coupon absent when a stored bond is written again without stating one. The typed
    /// record cannot hold "no rate", so its writer would emit 0; a bond recorded without a coupon would
    /// then read as a real 0% bond after an unrelated change.
    /// </summary>
    private static SecurityProjectionRecord KeepAbsentCouponAbsent(SecurityProjectionRecord stored, SecurityProjectionRecord rewritten)
    {
        if (!LacksCouponRate(stored.AssetClass, stored.AssetSpecificTerms)
            || !IsNumericZero(rewritten.AssetSpecificTerms, "couponRate"))
        {
            return rewritten;
        }

        var kept = JsonNode.Parse(rewritten.AssetSpecificTerms.GetRawText())!.AsObject();
        kept["couponRate"] = null;
        return rewritten with { AssetSpecificTerms = JsonSerializer.SerializeToElement(kept) };
    }
}

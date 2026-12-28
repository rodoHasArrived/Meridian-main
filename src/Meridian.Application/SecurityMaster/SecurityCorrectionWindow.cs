using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// A correction that stops applying on a known date was approved or published without that date being
/// acknowledged. <see cref="Window"/> carries what to show.
/// </summary>
public sealed class SecurityCorrectionWindowException(SecurityCorrectionWindowDto window, string message)
    : InvalidOperationException(message)
{
    public const string Code = "correction-window-unacknowledged";

    public SecurityCorrectionWindowDto Window { get; } = window;
}

/// <summary>Works out how long an approved correction governs on the ADR-034 valid-time axis.</summary>
internal static class SecurityCorrectionWindow
{
    private const string MarkerPrefix = "[security-master-window:";

    /// <summary>Whether the revision writes a value into the canonical terms; nothing else has a window.</summary>
    internal static bool Applies(SecurityMasterRevisionRecord revision)
        => revision is { FieldValueRecorded: true, FieldValue: not null, FieldPath: { } path }
           && SecurityAssetTermsFieldEditValidator.TargetsAssetSpecificTerms(path)
           && !SecurityMasterSecurityCreation.IsCreationRevision(revision);

    internal static SecurityCorrectionWindowDto Unbounded(SecurityMasterRevisionRecord revision, DateTimeOffset now)
        => new(revision.SecurityId, revision.RevisionId, revision.FieldPath, revision.FieldEffectiveFrom ?? now, null, null, null, null, []);

    internal static SecurityCorrectionWindowDto Evaluate(
        SecurityMasterRevisionRecord revision,
        SecurityProjectionRecord projection,
        JsonElement proposedTerms,
        IReadOnlyList<SecurityTermsValidTimeSegment> timeline,
        DateTimeOffset now)
    {
        var window = Unbounded(revision, now);
        var path = revision.FieldPath!;
        var approved = SecurityAssetTermsFieldSnapshot.Capture(projection.AssetClass, proposedTerms, path);
        if (approved is null)
            return window; // The merge leaves this path in the overlay, so it governs no terms period.

        var governing = timeline.LastOrDefault(segment => segment.ValidFrom <= window.GovernsFrom);
        var end = timeline
            .Where(segment => segment.Kind == SecurityTermsEventKind.Terms && segment.ValidFrom > window.GovernsFrom)
            .Select(segment => (Segment: segment, Value: Capture(segment, path)))
            .FirstOrDefault(item => !string.Equals(item.Value, approved, StringComparison.Ordinal));
        return window with
        {
            GovernsUntil = end.Segment?.ValidFrom,
            EndedByVersion = end.Segment?.StreamVersion,
            ApprovedValue = approved,
            ValueAfterEnd = end.Segment is null ? null : end.Value,
            OtherTermsRestated = governing is null ? [] : DifferingTerms(TermsOf(governing), projection.AssetSpecificTerms, projection.AssetClass, path)
        };
    }

    /// <summary>Whether the terms already in force on <paramref name="segment"/>'s dates hold the field's proposed value.</summary>
    internal static bool Holds(SecurityTermsValidTimeSegment? segment, string assetClass, JsonElement proposedTerms, string path)
        => segment is not null
           && string.Equals(Capture(segment, path), SecurityAssetTermsFieldSnapshot.Capture(assetClass, proposedTerms, path), StringComparison.Ordinal);

    internal static string Marker(DateTimeOffset until)
        => $"{MarkerPrefix}{until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}]";

    internal static bool IsAcknowledgedIn(string? rationale, DateTimeOffset until)
        => rationale?.Contains(Marker(until), StringComparison.Ordinal) == true;

    internal static SecurityCorrectionWindowException Refusal(SecurityCorrectionWindowDto window)
    {
        var until = window.GovernsUntil!.Value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return new(window,
            $"This correction applies only until {until}, when version {window.EndedByVersion} of the security changes the same field. "
            + "Acknowledge that end date to continue. To keep the value after it, stage the same value from that date.");
    }

    private static string? Capture(SecurityTermsValidTimeSegment segment, string path)
        => SecurityAssetTermsFieldSnapshot.Capture(segment.Definition.AssetClass, TermsOf(segment), path);

    private static JsonElement TermsOf(SecurityTermsValidTimeSegment segment)
        => SecurityMasterValidTimeQuery.ToDetail(segment.Definition).AssetSpecificTerms;

    private static IReadOnlyList<string> DifferingTerms(JsonElement before, JsonElement latest, string assetClass, string editedPath)
    {
        if (before.ValueKind != JsonValueKind.Object || latest.ValueKind != JsonValueKind.Object)
            return [];
        var edited = editedPath.Trim()[SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix.Length..].Split('.')[0];
        edited = SecurityAssetTermsSchema.Field(assetClass, edited)?.Key ?? edited;
        var old = before.EnumerateObject().GroupBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static item => item.Key, static item => item.Last().Value, StringComparer.OrdinalIgnoreCase);
        var current = latest.EnumerateObject().GroupBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static item => item.Key, static item => item.Last().Value, StringComparer.OrdinalIgnoreCase);
        return old.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(key => !key.Equals(edited, StringComparison.OrdinalIgnoreCase)
                && !(SecurityCouponStructureEdit.IsPath(editedPath)
                    && SecurityCouponStructureEdit.IsMemberPath(SecurityAssetTermsFieldEditValidator.AssetSpecificTermsPrefix + key))
                && key is not (SecurityTermsEnvelope.SchemaVersionKey or SecurityTermsEnvelope.FormatKey
                    or SecurityTermsEnvelope.AssetClassTermsVersionKey or SecurityTermsEnvelope.RetainedEconomicTermsKey))
            .Where(key => !Same(old.GetValueOrDefault(key), current.GetValueOrDefault(key)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        static bool Same(JsonElement left, JsonElement right)
        {
            var hasLeft = SecurityAssetTermsSchema.IsPopulatedTermValue(left);
            var hasRight = SecurityAssetTermsSchema.IsPopulatedTermValue(right);
            return hasLeft == hasRight && (!hasLeft || JsonElement.DeepEquals(left, right));
        }
    }
}

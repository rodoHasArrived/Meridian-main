using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

// Staging a term edit runs what publishing it will run, so an edit that cannot publish never reaches a reviewer.
public sealed partial class SecurityMasterWorkbenchCommandService
{
    /// <summary>
    /// Refuses an edit whose own publish would refuse it. Publish merges this one value into the canonical
    /// terms and maps the result in Write mode, so that document is checked here, without the other staged
    /// edits: they publish separately. A clear publishes nothing.
    /// </summary>
    private void EnsurePublishWouldAcceptEdit(
        UpdateSecurityFieldRequest request, SecurityProjectionRecord projection, string canonicalFieldPath)
    {
        if (string.IsNullOrWhiteSpace(request.NewValue))
            return;

        try
        {
            var merged = new SecurityMasterProposedTermsBuilder(_assetProfileCatalog)
                .Build(projection, canonicalFieldPath, request.NewValue);
            SecurityMasterService.EnsureTermsReplacementIsWritable(projection, merged);
        }
        catch (InvalidOperationException refusal)
        {
            var code = (refusal as SecurityMasterWriteRefusedException)?.Code is { } known ? $"[{known}] " : string.Empty;
            var remedy = SecurityCouponStructureEdit.AppliesTo(projection.AssetClass) && SecurityCouponStructureEdit.IsMemberPath(canonicalFieldPath)
                ? $" To change the coupon type and its terms together, stage '{SecurityCouponStructureEdit.FieldPath}', for example {{\"couponType\":\"Fixed\",\"couponRate\":4.25}}."
                : string.Empty;
            throw new ArgumentException($"This edit could not be published after approval. {code}{refusal.Message}{remedy}", nameof(request), refusal);
        }
    }

    /// <summary>
    /// The staged overlay values in the order they were staged. A published coupon structure edit replaces
    /// earlier edits of single coupon terms, whose overlay values stay behind, so the later one must win.
    /// </summary>
    private async Task<IEnumerable<KeyValuePair<string, string>>> InStagingOrderAsync(
        Guid securityId, IReadOnlyDictionary<string, string> staged, CancellationToken ct)
    {
        if (!staged.Keys.Any(SecurityCouponStructureEdit.IsPath))
            return staged;

        var revisions = await _revisions.ListBySecurityAsync(securityId, ct).ConfigureAwait(false);
        return staged.OrderBy(entry => revisions
            .Where(revision => revision.State is not SecurityMasterRevisionStateDto.Rejected
                && string.Equals(revision.FieldPath, entry.Key, StringComparison.OrdinalIgnoreCase))
            .Select(static revision => revision.CreatedAt)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max());
    }
}

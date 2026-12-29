using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

internal static class SecurityImportValidation
{
    // These two downstream readiness checks do not block creation. CSV cannot express
    // these fields. Keep them visible to the reviewer and bind the exact set to the draft.
    internal static bool BatchEligible(IReadOnlyList<SecurityValidationIssueDto> issues)
        => issues.All(issue => issue.Severity == SecurityValidationSeverityDto.Info
            || issue.Severity == SecurityValidationSeverityDto.Warning
            && issue.Code is "SM_PRICING_SOURCE_MISSING" or "SM_ACCOUNTING_CLASSIFICATION_MISSING");

    internal static string[] Advisories(IReadOnlyList<SecurityValidationIssueDto> issues)
        => issues.Where(issue => issue.Severity == SecurityValidationSeverityDto.Warning)
            .Select(issue => $"{issue.Code} · {issue.Title}").Order(StringComparer.Ordinal).ToArray();

    internal static async Task EnsureEligibleAsync(ISecurityMasterStore store, ISecurityMasterCreateValidator? validator,
        CreateSecurityRequest security, SecurityImportMember member, CancellationToken ct)
    {
        if (validator is null)
            throw new InvalidOperationException("The creation validator is required before reviewing imported securities.");
        if (await store.GetProjectionAsync(security.SecurityId, ct).ConfigureAwait(false) is not null)
            throw new ArgumentException("The proposed security now exists. Review this row individually.");
        var issues = await validator.ValidateAsync(security, ct).ConfigureAwait(false);
        if (!BatchEligible(issues) || !member.Advisories.SequenceEqual(Advisories(issues)))
            throw new ArgumentException("The security now has validation issues. Review this row individually.");
        await EnsureUnclaimedAsync(store, security.Identifiers, ct).ConfigureAwait(false);
    }

    internal static async Task EnsureUnclaimedAsync(ISecurityMasterStore store, IReadOnlyList<SecurityIdentifierDto> identifiers,
        CancellationToken ct)
    {
        // Match the planner for every primary, secondary and provider-scoped claim, including
        // dates outside today's window. A change in owners requires a fresh individual decision.
        foreach (var identifier in identifiers.Where(id => !string.IsNullOrWhiteSpace(id.Value)
                     && !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(id.Kind)))
        {
            var owners = await store.FindIdentityClaimsAsync(identifier.Kind, identifier.Value, identifier.Provider,
                DateTimeOffset.UtcNow, ignoreValidityWindow: true, ct).ConfigureAwait(false);
            if (owners.Count > 0)
                throw new ArgumentException("Another security now claims this identifier. Resolve it individually.");
        }
    }
}

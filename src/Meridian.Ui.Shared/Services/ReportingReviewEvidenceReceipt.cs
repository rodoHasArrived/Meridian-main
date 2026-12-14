using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The receipt line the server appends to an approval note after verifying and retaining the review
/// evidence the approver saw. Writing and reading share this one format so the approval projection can
/// expose the bound evidence as structured data instead of leaving clients to parse free text.
/// </summary>
public static class ReportingReviewEvidenceReceipt
{
    private const string Prefix = "review-evidence:";

    public static string Format(string reviewId, string runId, long reviewedVersion, string materialityOutcome, string materialityPolicy)
        => $"{Prefix}{reviewId};run:{runId};version:{reviewedVersion};materiality:{materialityOutcome};policy:{materialityPolicy}";

    /// <summary>
    /// Reads the receipt from the last line of a retained approval note. Only a receipt naming
    /// <paramref name="runId"/> with a canonical review identity is accepted; anything else — including
    /// an operator note that merely looks like a receipt on an earlier line — leaves the note unbound.
    /// </summary>
    public static bool TryParse(string? decisionNote, string runId,
        out ReportingGovernanceReviewEvidenceDto? evidence, out string operatorNote)
    {
        evidence = null;
        operatorNote = decisionNote ?? string.Empty;
        if (string.IsNullOrEmpty(decisionNote))
            return false;
        var split = decisionNote.LastIndexOf('\n');
        if (split < 0)
            return false;
        var line = decisionNote[(split + 1)..];
        if (!line.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var parts = line[Prefix.Length..].Split(';');
        if (parts.Length != 5)
            return false;
        var reviewId = parts[0];
        if (!Sha256Digest.IsCanonical(reviewId)
            || !TryField(parts[1], "run", out var receiptRun) || !string.Equals(receiptRun, runId, StringComparison.Ordinal)
            || !TryField(parts[2], "version", out var versionText) || !long.TryParse(versionText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var version) || version <= 0
            || !TryField(parts[3], "materiality", out var materiality) || materiality.Length == 0
            || !TryField(parts[4], "policy", out var policy) || policy.Length == 0)
            return false;
        evidence = new ReportingGovernanceReviewEvidenceDto(reviewId, version, materiality, policy);
        operatorNote = decisionNote[..split].TrimEnd('\r');
        return true;
    }

    private static bool TryField(string part, string name, out string value)
    {
        value = string.Empty;
        if (!part.StartsWith(name + ":", StringComparison.Ordinal))
            return false;
        value = part[(name.Length + 1)..];
        return true;
    }
}

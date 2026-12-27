using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed record SecurityImpactReportLine(Guid ReportId, int Version, string Period, string LineKey, string EvidenceId);

/// <summary>Current visible dependencies only. This lookup never changes retained approval evidence.</summary>
public sealed record SecurityImpactReportReferences(string ReceiptId, IReadOnlyList<SecurityImpactReportLine> Lines,
    IReadOnlyList<string> UnknownImpact)
{
    public static SecurityImpactReportReferences Read(SecurityMasterImpactPreviewReceipt receipt,
        ReportPackWorkflowService workflow, ReportAccessQueryContext access, SecurityTermsValidTimeSegment? segment)
    {
        var fund = receipt.FundProfileId;
        if (string.IsNullOrWhiteSpace(fund) || !access.RequireBoundScope || string.IsNullOrWhiteSpace(access.CompanyId)
            || string.IsNullOrWhiteSpace(access.TenantId) || receipt.Scope.CompanyId != access.CompanyId
            || receipt.Scope.TenantId != access.TenantId || receipt.SecurityId == Guid.Empty)
            return new(receipt.ContentSha256, [], ["Report references require a verified fund, company and tenant."]);

        // A backdated correction can be superseded by the next valid-time assertion.
        var from = receipt.ProposedTerms.EffectiveFrom;
        if (from == default || receipt.ProposedTerms.SecurityId != receipt.SecurityId || segment is null
            || segment.SecurityId != receipt.SecurityId || !segment.Covers(from) || receipt.ProposedTerms.EffectiveTo <= from)
            return new(receipt.ContentSha256, [], ["The applicable correction period could not be verified."]);

        var effective = DateOnly.FromDateTime(from.UtcDateTime);
        var end = new[] { segment.ValidTo, receipt.ProposedTerms.EffectiveTo }.Min();
        var records = workflow.ListRecordsForSecurityInFund(receipt.SecurityId, fund);
        var lines = new HashSet<SecurityImpactReportLine>();
        var gaps = new HashSet<string> { "Coverage is limited to visible published or restated report lines with retained evidence." };
        foreach (var record in ReportPackRunReadService.FilterWorkflowRecords(records, access))
        {
            if (!string.Equals(record.FundProfileId, fund, StringComparison.OrdinalIgnoreCase)
                || record.State is not (ReportPackWorkflowStateDto.Published or ReportPackWorkflowStateDto.Restated))
                continue;
            if (ReportPeriodRange.TryParse(record.Period) is not { } period)
            {
                gaps.Add("Some reporting periods could not be aligned to the correction date.");
                continue;
            }
            if (period.End < effective || (end is { } until
                && period.Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) >= until.UtcDateTime))
                continue;

            // The index locates candidates. Recheck the actual retained line for stale or conflicting links.
            foreach (var line in record.LineProvenance ?? [])
            {
                var ids = ReportPackSecurityLineMatcher.ReferencedSecurityIds(line).ToArray();
                if (!ids.Contains(receipt.SecurityId))
                    continue;
                if (ids.Length != 1 || string.IsNullOrWhiteSpace(line.LineKey) || string.IsNullOrWhiteSpace(line.EvidenceId)
                    || record.ReportId == Guid.Empty || record.Version < 1)
                {
                    gaps.Add("Some report lines have incomplete or conflicting evidence.");
                    continue;
                }
                lines.Add(new(record.ReportId, record.Version, record.Period, line.LineKey, line.EvidenceId));
            }
        }
        return new(receipt.ContentSha256, lines.ToArray(), gaps.ToArray());
    }
}

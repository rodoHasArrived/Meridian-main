using System.Collections.Immutable;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>The compatibility line index proposes candidates. Recheck current visibility and retained membership.</summary>
public sealed class FinancialSecurityReportLookup(ReportPackWorkflowService? workflow = null) : IFinancialSecurityReportLookup
{
    public ImmutableArray<FinancialReportLineReferenceDto> Read(
        Guid security, string fundId, ReportAccessQueryContext access)
    {
        if (workflow is null)
            return [];
        var candidates = workflow.ListRecordsForSecurityInFund(security, fundId);
        // The legacy index does not publish a high-water mark. An uncapped scan supplements it
        // until completeness can be verified. Never infer that an empty index proves no exposure.
        var records = candidates.Concat(workflow.ListRecordsForFundProfile(fundId))
            .Where(record => string.Equals(record.FundProfileId, fundId, StringComparison.OrdinalIgnoreCase)
                && record.State is ReportPackWorkflowStateDto.Published or ReportPackWorkflowStateDto.Restated)
            .DistinctBy(record => (record.ReportId, record.Version)).ToArray();
        var visible = ReportPackRunReadService.FilterWorkflowRecords(records, access);
        return [.. visible.SelectMany(record => (record.LineProvenance ?? [])
            .Where(line => ReportPackSecurityLineMatcher.LineReferencesSecurity(line, security)
                && !string.IsNullOrWhiteSpace(line.LineKey) && !string.IsNullOrWhiteSpace(line.EvidenceId))
            .Select(line => new FinancialReportLineReferenceDto(record.ReportId, record.Version, record.Period,
                line.LineKey, line.EvidenceId!))).Distinct().OrderBy(item => item.ReportId)
            .ThenBy(item => item.Version).ThenBy(item => item.LineKey, StringComparer.Ordinal)];
    }
}

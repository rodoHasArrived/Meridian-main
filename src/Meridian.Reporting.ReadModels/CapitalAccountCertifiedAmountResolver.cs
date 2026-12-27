using Meridian.Contracts.Workstation;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>The per-investor Partners' Capital amounts of the one certified report run selected for a fund and book.</summary>
public sealed record CertifiedCapitalAmounts(
    string RunId,
    IReadOnlyDictionary<string, IReadOnlyList<ReportLedgerAmountBindingDto>> ByInvestor)
{
    /// <summary>The run's certified cutoff: the date the Partners' Capital amounts describe.</summary>
    public DateTimeOffset? CutoffUtc { get; init; }
}

/// <summary>
/// Selects the newest released certified report run for a fund and book and returns its retained
/// Partners' Capital amounts by investor. Capital-account passports come only from that retained run,
/// never from the workbench's live net-activity projection. No run, or two released runs at the same
/// newest cutoff, yields nothing rather than a guess.
/// </summary>
public sealed class CapitalAccountCertifiedAmountResolver
{
    private readonly IReportingRunStore? runs;
    private readonly Func<string, ReportAccessQueryContext, IReadOnlyList<ReportLedgerAmountBindingDto>> listAmounts;

    /// <param name="runs">The retained report-run store.</param>
    /// <param name="listAmounts">
    /// Lists a run's retained amount bindings for the caller, applying the same access and replay checks as the
    /// report amount API (the workstation host passes <c>ReportLedgerAmountProvenanceService.List</c>).
    /// </param>
    public CapitalAccountCertifiedAmountResolver(IReportingRunStore? runs,
        Func<string, ReportAccessQueryContext, IReadOnlyList<ReportLedgerAmountBindingDto>> listAmounts)
    {
        this.runs = runs;
        this.listAmounts = listAmounts;
    }

    public const int CandidateLimit = 200;
    public const string PartnersCapital = "Partners' Capital";

    public async Task<CertifiedCapitalAmounts?> ResolveAsync(
        string fundProfileId,
        Guid ledgerBookId,
        ReportAccessQueryContext access,
        Func<ReportingOutputManifest, CancellationToken, Task<bool>> isReleased,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(isReleased);
        if (runs is null || string.IsNullOrWhiteSpace(fundProfileId) || ledgerBookId == Guid.Empty
            || string.IsNullOrWhiteSpace(access.TenantId) || string.IsNullOrWhiteSpace(access.CompanyId))
            return null;

        var book = ledgerBookId.ToString("D");
        var candidates = runs.ListRuns(access.TenantId, access.CompanyId, 0, CandidateLimit)
            .Select(static snapshot => snapshot.Manifest)
            .Where(manifest => manifest.Status != ReportingRunStatus.Failed
                && manifest.AuthoritativeSource is { LedgerPopulation: not null } source
                && string.Equals(source.FundId, fundProfileId, StringComparison.Ordinal)
                && string.Equals(source.LedgerBookId, book, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static manifest => manifest.AuthoritativeSource!.CutoffUtc)
            .ToArray();

        var released = new List<ReportingOutputManifest>();
        foreach (var manifest in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (released.Count > 0 && manifest.AuthoritativeSource!.CutoffUtc < released[0].AuthoritativeSource!.CutoffUtc)
                break;
            if (await isReleased(manifest, ct).ConfigureAwait(false))
                released.Add(manifest);
        }
        if (released.Count != 1)
            return null;

        var runId = released[0].RunId;
        var byInvestor = listAmounts(runId, access)
            .Where(static amount => amount.StatementRow is { Statement: PartnersCapital, ComparisonPeriodId: null, CapitalInvestorId: not null })
            .GroupBy(static amount => amount.StatementRow!.CapitalInvestorId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key,
                static group => (IReadOnlyList<ReportLedgerAmountBindingDto>)group.ToArray(), StringComparer.OrdinalIgnoreCase);
        return new CertifiedCapitalAmounts(runId, byInvestor) { CutoffUtc = released[0].AuthoritativeSource!.CutoffUtc };
    }
}

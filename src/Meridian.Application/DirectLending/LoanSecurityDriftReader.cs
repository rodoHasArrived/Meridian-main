using System.Globalization;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.AssetOperations;
using SecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Compares each open loan with the Security Master security it is linked to. Read-only: it changes
/// neither record and does not decide which one is right.
/// </summary>
public static class LoanSecurityDriftReader
{
    /// <summary>Open loans compared in one report.</summary>
    public const int MaxLoans = 1_000;

    public static async Task<LoanSecurityDriftReportDto> ReadAsync(IDirectLendingService loans,
        SecurityMasterQueryService securities, IDirectLoanReferenceService? references,
        DateTimeOffset generatedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loans);
        ArgumentNullException.ThrowIfNull(securities);
        var portfolio = await loans.GetPortfolioSummaryAsync(ct).ConfigureAwait(false);
        var open = portfolio.Loans.DistinctBy(static loan => loan.LoanId).Where(static loan => loan.Status != LoanStatus.Closed)
            .OrderBy(static loan => loan.FacilityName, StringComparer.Ordinal).ThenBy(static loan => loan.LoanId).ToArray();
        var rows = new List<LoanSecurityDriftDto>();
        var compared = 0;
        foreach (var loan in open.Take(MaxLoans))
        {
            ct.ThrowIfCancellationRequested();
            var row = await ReadOneAsync(loan).ConfigureAwait(false);
            if (row.Status is "Agrees" or "Differs")
                compared++;
            if (row.Status != "Agrees")
                rows.Add(row);
        }

        var differing = rows.Count(static row => row.Status == "Differs");
        return new(generatedAt, compared, differing, rows.Count - differing, open.Length > MaxLoans, rows);

        async Task<LoanSecurityDriftDto> ReadOneAsync(LoanSummaryDto loan)
        {
            Guid? securityId = null;
            try
            {
                var contract = await loans.GetLoanAsync(loan.LoanId, ct).ConfigureAwait(false);
                if (contract?.CurrentTerms is not { } terms)
                    return NotCompared("The loan contract could not be read.");
                if (terms.SecurityMasterReference is not { } link || link.SecurityId == Guid.Empty)
                    return NotCompared("The loan is not linked to a Security Master security.");
                securityId = link.SecurityId;
                if (await securities.GetByIdAsync(link.SecurityId, ct).ConfigureAwait(false) is not { } security)
                    return NotCompared("The linked security is not in the Security Master.");
                // The loan projection only holds DirectLoan securities; another class has no loan terms to compare.
                var reference = references is null ? null
                    : await references.GetReferenceAsync(link.SecurityId, ct).ConfigureAwait(false);
                var differences = Compare(terms, security, reference?.Maturity, reference?.SpreadBps);
                var missing = MissingFields(terms, security, reference?.Maturity, reference?.SpreadBps);
                return new(loan.LoanId, loan.FacilityName, loan.Status.ToString(), securityId, security.DisplayName, security.Version,
                    differences.Count > 0 ? "Differs" : missing.Count > 0 ? "PartlyCompared" : "Agrees",
                    missing.Count == 0 ? null
                        : $"The security states no {string.Join(" or ", missing)}, so {(missing.Count == 1 ? "this was" : "these were")} not compared.",
                    differences);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // One unreadable loan must not hide the rest of the book, or read as agreement.
                return NotCompared("The loan or its security could not be read.");
            }

            LoanSecurityDriftDto NotCompared(string reason)
                => new(loan.LoanId, loan.FacilityName, loan.Status.ToString(), securityId, null, null, "NotCompared", reason, []);
        }
    }

    /// <summary>
    /// The security's currency when it contradicts the loan's; otherwise null. A loan in "Other"
    /// states only that its currency is none of the listed ones, so only those contradict it.
    /// </summary>
    public static string? ConflictingCurrency(CurrencyCode loanCurrency, string? securityCurrency)
    {
        var stated = securityCurrency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(stated))
            return null;
        var conflicts = loanCurrency == CurrencyCode.Other
            ? stated != nameof(CurrencyCode.Other).ToUpperInvariant() && Enum.GetNames<CurrencyCode>().Contains(stated, StringComparer.Ordinal)
            : stated != loanCurrency.ToString();
        return conflicts ? stated : null;
    }

    /// <summary>
    /// The compared fields the security does not state. A security of another class has no loan terms
    /// at all, which the asset-class difference already says.
    /// </summary>
    private static List<string> MissingFields(DirectLendingTermsDto terms, SecurityDetailDto security, DateOnly? maturity, decimal? spreadBps)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(security.Currency))
            missing.Add("currency");
        if (!IsDirectLoan(security))
            return missing;
        if (maturity is null)
            missing.Add("maturity");
        if (terms.RateTypeKind == RateTypeKind.Floating && terms.SpreadBps is not null && spreadBps is null)
            missing.Add("spread");
        return missing;
    }

    private static bool IsDirectLoan(SecurityDetailDto security)
        => string.Equals(SecurityAssetClassCatalog.Canonicalize(security.AssetClass), SecurityAssetClassNames.DirectLoan, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<LoanSecurityDifferenceDto> Compare(DirectLendingTermsDto terms, SecurityDetailDto security,
        DateOnly? maturity, decimal? spreadBps)
    {
        var differences = new List<LoanSecurityDifferenceDto>();
        if (ConflictingCurrency(terms.BaseCurrency, security.Currency) is { } currency)
            differences.Add(new("currency", terms.BaseCurrency.ToString(), currency, BlocksPosting: true));
        if (!IsDirectLoan(security))
            differences.Add(new("assetClass", SecurityAssetClassNames.DirectLoan, security.AssetClass, BlocksPosting: false));
        if (maturity is { } stated && stated != terms.MaturityDate)
            differences.Add(new("maturity", terms.MaturityDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                stated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), BlocksPosting: false));
        // Both records state the spread in basis points. Coupon and fixed rates do not share a stated unit.
        if (terms.RateTypeKind == RateTypeKind.Floating && terms.SpreadBps is { } loanSpread && spreadBps is { } securitySpread && loanSpread != securitySpread)
            differences.Add(new("spreadBps", loanSpread.ToString(CultureInfo.InvariantCulture), securitySpread.ToString(CultureInfo.InvariantCulture), BlocksPosting: false));
        return differences;
    }
}

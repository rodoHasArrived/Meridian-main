using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.FundAdministration;

/// <summary>
/// Read-only NAV review over posted ledger books: why net assets moved between two closes, and how
/// the fund's book compares with an independently kept shadow book. It posts nothing and changes
/// no book.
/// </summary>
public sealed class FundNavReviewService(ILedgerJournalStore? journals = null)
{
    /// <summary>Most days one bridge may span.</summary>
    public const int MaximumBridgeDays = 3_660;

    /// <summary>Explains the change in the book's net assets from the close of <paramref name="from"/> to the close of <paramref name="to"/>.</summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<NavMovementBridgeResult> BridgeAsync(PrivateCapitalScopeDto scope, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (from == default || to == default || to < from)
            throw new ArgumentException("A bridge needs a start and an end on or after it.", nameof(to));
        if (to.DayNumber - from.DayNumber > MaximumBridgeDays)
            throw new ArgumentException($"A bridge spans at most {MaximumBridgeDays} days.", nameof(to));
        var ledger = await Store().HydrateLedgerAsOfAsync(scope.LedgerBookId, EndOfDay(to), ct: ct).ConfigureAwait(false);
        return NavMovementBridge.Build(ledger, from, to);
    }

    /// <summary>
    /// Compares the book in <paramref name="actual"/> with the shadow book in <paramref name="shadow"/>
    /// at the close of <paramref name="asOf"/>. Both books must belong to the same tenant and company.
    /// </summary>
    /// <exception cref="NotSupportedException">No ledger journal store is configured.</exception>
    public async Task<ShadowNavValidationReport> CompareShadowAsync(PrivateCapitalScopeDto actual, PrivateCapitalScopeDto shadow, DateOnly asOf,
        decimal navTolerance, decimal accountTolerance, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(shadow);
        if (asOf == default)
            throw new ArgumentException("A comparison date is required.", nameof(asOf));
        if (actual.LedgerBookId == shadow.LedgerBookId)
            throw new ArgumentException("A shadow book must be a different book from the one it checks.", nameof(shadow));
        if (!Same(actual.TenantId, shadow.TenantId) || !Same(actual.CompanyId, shadow.CompanyId))
            throw new UnauthorizedAccessException("The shadow book belongs to another tenant or company.");
        if (!Same(actual.Currency, shadow.Currency))
            throw new ArgumentException($"The shadow book is kept in {shadow.Currency}, not {actual.Currency}; the books cannot be compared.", nameof(shadow));
        var policy = new ShadowNavValidationPolicy(navTolerance, accountTolerance, "shadow-nav-request");
        var close = EndOfDay(asOf);
        var actualLedger = await Store().HydrateLedgerAsOfAsync(actual.LedgerBookId, close, ct: ct).ConfigureAwait(false);
        var shadowLedger = await Store().HydrateLedgerAsOfAsync(shadow.LedgerBookId, close, ct: ct).ConfigureAwait(false);
        return ShadowNavValidator.Validate(actualLedger, shadowLedger,
            new LedgerBookKey(actual.FundProfileId, actual.LedgerBookId.ToString("D")),
            new LedgerBookKey(shadow.FundProfileId, shadow.LedgerBookId.ToString("D"), LedgerViewKind.Other), close, policy);
    }

    private ILedgerJournalStore Store() => journals ?? throw new NotSupportedException("NAV review needs a configured ledger journal store.");

    private static DateTimeOffset EndOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    private static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}

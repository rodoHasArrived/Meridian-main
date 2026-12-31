using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.AssetOperations;

/// <summary>Explicit beneficial ownership slice of a retained lot at the distribution cutoff.</summary>
public sealed record PreferredDistributionLot(AccountCashForecastScopeDto Scope, Guid SecurityId, long TermsVersion,
    Guid LotId, long LotVersion, DateOnly ExDate, decimal BeneficialQuantity, decimal DirectQuantity,
    IReadOnlyList<PreferredLoanClaim> Loaned, RetainedEvidenceIdentityDto OwnershipEvidence);

/// <summary>Unique retained loan allocation against a borrower, distinct from an issuer dividend.</summary>
public sealed record PreferredLoanClaim(string LoanId, long LoanVersion, Guid LotId, long LotVersion,
    AccountCashForecastScopeDto Scope, string CounterpartyId, decimal Quantity,
    RetainedEvidenceIdentityDto LoanEvidence);

public enum PreferredDistributionClaimKind { IssuerDividend, SubstitutePayment }

public sealed record PreferredDistributionClaim(Guid CorporateActionId, Guid LotId, long LotVersion,
    PreferredDistributionClaimKind Kind, decimal Quantity, decimal GrossAmount,
    string? LoanId, string? CounterpartyId, RetainedEvidenceIdentityDto OwnershipEvidence,
    RetainedEvidenceIdentityDto? LoanEvidence = null);

/// <summary>Calculated claim population; does not verify source bytes, population completeness,
/// legal enforceability, tax treatment, observed cash or posted journals. Gross amounts are
/// unrounded economic calculations, not ledger targets.</summary>
public sealed record PreferredDistributionClaimProjection(AccountCashForecastScopeDto Scope, Guid SecurityId,
    long TermsVersion, Guid CorporateActionId, DateOnly ExDate, DateOnly PayDate, string Currency,
    DateTimeOffset KnownAt, IReadOnlyList<PreferredDistributionClaim> Claims,
    decimal DirectGross, decimal SubstituteGross)
{
    public decimal Gross => DirectGross + SubstituteGross;
}

/// <summary>Calculates gross claims solely from a selected confirmed declaration and explicit ownership
/// and loan quantities. The caller must independently verify retained evidence and select the effective
/// declaration revision and complete ownership population before relying on the calculation.</summary>
public static class PreferredDistributionClaimProjector
{
    public static PreferredDistributionClaimProjection Project(AccountCashForecastScopeDto scope,
        EquityContractFeatureSet features, CorporateActionDto declaration, DateTimeOffset knownAt,
        IReadOnlyList<PreferredDistributionLot> lots)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(lots);
        if (features != EquityContractFeatureSet.Compose(features.Preferred, features.Conversion)
            || new[] { scope.TenantId, scope.CompanyId, scope.AccountId, scope.BookId, scope.BaseCurrency }.Any(string.IsNullOrWhiteSpace)
            || declaration.CorpActId == Guid.Empty || declaration.SecurityId != features.SecurityId
            || CorporateActionTerms.From(declaration) is not CashDistributionCorporateActionTerms
            { EventType: CorporateActionEventTypes.Dividend, Component: SecurityIncomeComponent.Income }
            || declaration.LifecycleState != CorporateActionLifecycleStates.Confirmed
            || declaration.RecordedAtUtc is not { } recorded || recorded > knownAt
            || declaration.ExDate == default || declaration.ExDate > DateOnly.FromDateTime(knownAt.UtcDateTime)
            || declaration.PayDate is not { } payDate || payDate < declaration.ExDate
            || declaration.Currency != scope.BaseCurrency || declaration.DividendPerShare is not > 0m
            || lots.Count is < 1 or > 100_000 || lots.Any(l => l is null))
            throw new ArgumentException("An exact, known confirmed declaration and bounded native-currency ownership population are required.");

        var result = new List<PreferredDistributionClaim>();
        var seenLots = new HashSet<Guid>();
        var seenLoans = new HashSet<string>(StringComparer.Ordinal);
        decimal directGross = 0, substituteGross = 0;
        var rate = declaration.DividendPerShare.Value;
        foreach (var lot in lots.OrderBy(l => l.LotId))
        {
            if (lot.Scope != scope || lot.SecurityId != features.SecurityId || lot.TermsVersion != features.Version
                || lot.LotId == Guid.Empty || !seenLots.Add(lot.LotId) || lot.LotVersion <= 0 || lot.ExDate != declaration.ExDate
                || lot.BeneficialQuantity <= 0m || lot.DirectQuantity < 0m || lot.Loaned is null || lot.Loaned.Count > 100 || lot.Loaned.Any(l => l is null)
                || !Admitted(lot.OwnershipEvidence, "PreferredDistributionLot", lot.LotId.ToString("D"), lot.LotVersion))
                throw new ArgumentException("Ownership slices require unique scoped lot identity and review evidence.");
            decimal total = lot.DirectQuantity;
            foreach (var loan in lot.Loaned.OrderBy(l => l.LoanId, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(loan.LoanId) || string.IsNullOrWhiteSpace(loan.CounterpartyId) || loan.Quantity <= 0m
                    || loan.Scope != scope || loan.LotId != lot.LotId || loan.LotVersion != lot.LotVersion || loan.LoanVersion <= 0
                    || !seenLoans.Add(loan.LoanId) || result.Count >= 100_000
                    || !Admitted(loan.LoanEvidence, "PreferredDistributionLoan", loan.LoanId, loan.LoanVersion))
                    throw new ArgumentException("A substitute claim needs its own reviewed loan identity and counterparty.");
                total += loan.Quantity;
                var gross = loan.Quantity * rate;
                substituteGross += gross;
                result.Add(new(declaration.CorpActId, lot.LotId, lot.LotVersion, PreferredDistributionClaimKind.SubstitutePayment,
                    loan.Quantity, gross, loan.LoanId, loan.CounterpartyId, lot.OwnershipEvidence, loan.LoanEvidence));
            }
            if (total != lot.BeneficialQuantity)
                throw new ArgumentException("Direct and lent quantities must conserve the lot's beneficial quantity.");
            if (lot.DirectQuantity > 0m)
            {
                if (result.Count >= 100_000)
                    throw new ArgumentException("Claim population exceeds the supported bound.");
                var gross = lot.DirectQuantity * rate;
                directGross += gross;
                result.Add(new(declaration.CorpActId, lot.LotId, lot.LotVersion, PreferredDistributionClaimKind.IssuerDividend,
                    lot.DirectQuantity, gross, null, null, lot.OwnershipEvidence));
            }
        }
        return new(scope, features.SecurityId, features.Version, declaration.CorpActId, declaration.ExDate, payDate,
            scope.BaseCurrency, knownAt, result.AsReadOnly(), directGross, substituteGross);

        bool Admitted(RetainedEvidenceIdentityDto evidence, string subjectType, string subjectId, long? version)
            => RetainedEvidenceIdentityValidator.IsComplete(evidence)
                && evidence.SubjectType == subjectType && evidence.SubjectId == subjectId
                && (version is null || evidence.EvidenceVersion == version)
                && evidence.EffectiveDate == declaration.ExDate && evidence.RetainedAtUtc <= knownAt;
    }
}

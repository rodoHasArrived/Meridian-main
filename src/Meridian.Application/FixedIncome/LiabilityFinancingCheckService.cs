using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Instruments.FixedIncome;
using Meridian.PortfolioRecords.Accounts;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.FixedIncome;

/// <summary>
/// Gathers the obligations Meridian records for one account and compares them with a liability profile. The caller must
/// already have verified access to the account; agreements are read through their own access authority. Each source
/// fails separately and is then reported as not checked. Read-only.
/// </summary>
public sealed class LiabilityFinancingCheckService(IServiceProvider services, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <param name="asOf">The date agreements are evaluated on; null uses today (UTC).</param>
    public async Task<AlmFinancingCheckDto> CheckAsync(AccountCashForecastScopeDto scope, string actor, AlmLiabilityProfileDto profile,
        DateOnly? asOf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(profile);
        var now = _clock.GetUtcNow();
        var records = new List<RecordedFinancing>();
        AlmFinancingSourceDto[] sources =
        [
            await ReadAsync(AlmFinancingRecordKind.AccountCashForecast, records, () => ForecastPaymentsAsync(scope, ct)).ConfigureAwait(false),
            await ReadAsync(AlmFinancingRecordKind.IntercompanyLoan, records,
                () => BorrowedLoansAsync(scope, actor, asOf ?? DateOnly.FromDateTime(now.UtcDateTime), ct)).ConfigureAwait(false)
        ];
        var (matches, omitted) = LiabilityDuplicateDetector.Find(profile, records);
        return new(LiabilityDuplicateDetector.MethodologyVersion, now, sources, matches, omitted);
    }

    private static async Task<AlmFinancingSourceDto> ReadAsync(AlmFinancingRecordKind kind, List<RecordedFinancing> records,
        Func<Task<(IReadOnlyList<RecordedFinancing>? Records, string Detail)>> read)
    {
        try
        {
            var (found, detail) = await read().ConfigureAwait(false);
            if (found is null)
                return new(kind, false, 0, detail);
            records.AddRange(found);
            return new(kind, true, found.Count, detail);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or TimeoutException
            or UnauthorizedAccessException or NotSupportedException)
        {
            // The advisory check never blocks the import or analysis, and never passes a failed read off as "no duplicates".
            return new(kind, false, 0, "These records could not be read.");
        }
    }

    private async Task<(IReadOnlyList<RecordedFinancing>?, string)> ForecastPaymentsAsync(AccountCashForecastScopeDto scope, CancellationToken ct)
    {
        if (services.GetService<IAccountCashForecastStore>() is not { } store)
            return (null, "Account cash forecasts are not configured.");
        var history = await store.GetHistoryAsync(scope, ct).ConfigureAwait(false);
        var settled = history.SelectMany(s => s.Inputs.Flows).Where(f => f.Status == AccountCashFlowStatus.Actual)
            .Select(f => f.FlowId).ToHashSet(StringComparer.Ordinal);
        var records = new List<RecordedFinancing>();
        // A later forecast can repeat or revise an expectation; only its newest version is compared.
        foreach (var (snapshot, flow) in history.OrderByDescending(s => s.Inputs.RecordedAtUtc)
                     .SelectMany(s => s.Inputs.Flows.Select(f => (Snapshot: s, Flow: f)))
                     .Where(row => row.Flow.Status == AccountCashFlowStatus.Expected).DistinctBy(row => row.Flow.FlowId))
        {
            var residual = snapshot.Residuals?.FirstOrDefault(r => r.ExpectedFlowId == flow.FlowId && r.Status != "Unexplained");
            // Forecasts without retained residuals link an observed payment to its expectation by flow identity.
            if (residual is null && settled.Contains(flow.FlowId))
                continue;
            var amount = residual?.RemainingAmount ?? flow.Amount;
            if (amount >= 0m || (residual?.RevisedReceiptDate ?? flow.CashReceiptDate) is not { } date)
                continue;
            records.Add(new(AlmFinancingRecordKind.AccountCashForecast, flow.FlowId, flow.FlowType, flow.Currency, [date], -amount));
        }
        return (records, "Outstanding expected payments in this account's retained cash forecasts.");
    }

    private async Task<(IReadOnlyList<RecordedFinancing>?, string)> BorrowedLoansAsync(AccountCashForecastScopeDto scope, string actor,
        DateOnly asOf, CancellationToken ct)
    {
        if (services.GetService<IIntercompanyAgreementService>() is not { } agreements || services.GetService<IAccountQueryService>() is not { } accounts)
            return (null, "Intercompany agreements are not configured.");
        var account = await accounts.GetAccountAsync(Guid.Parse(scope.AccountId), ct).ConfigureAwait(false);
        if (account?.EntityId is not { } entity)
            return (null, "This account is not linked to a legal entity, so its intercompany loans cannot be identified.");
        var schedules = services.GetService<IIntercompanyStructuredTermsPreviewService>();
        var records = new List<RecordedFinancing>();
        string? cursor = null;
        do
        {
            var page = await agreements.ListAsync(new(scope.TenantId, actor),
                new(EntityId: entity, AgreementType: IntercompanyAgreementTypeDto.Loan, AsOf: asOf, Cursor: cursor, PageSize: 100), ct).ConfigureAwait(false);
            foreach (var loan in page.Items.Where(l => l.EffectiveStatus is IntercompanyAgreementStatusDto.Active or IntercompanyAgreementStatusDto.Scheduled))
            {
                var revision = loan.ApplicableRevision ?? loan.Revisions.OrderBy(r => r.AgreementVersion).LastOrDefault();
                var borrower = IsBorrower(loan.PartyOneRole) ? loan.PartyOneId : IsBorrower(loan.PartyTwoRole) ? loan.PartyTwoId : Guid.Empty;
                if (revision is null || borrower != entity)
                    continue;
                var preview = schedules?.Preview(revision.Terms, revision.PayloadHash);
                var dates = (preview?.Periods.Select(p => p.PaymentDate) ?? [])
                    .Concat(revision.Terms.EffectiveTo is { } end ? [end] : []).Where(d => d >= asOf).Distinct().Order().ToArray();
                records.Add(new(AlmFinancingRecordKind.IntercompanyLoan, loan.AgreementId.ToString("D"), loan.Code, loan.Currency, dates, null));
            }
            cursor = page.NextCursor;
        } while (cursor is not null);
        return (records, "Approved loans borrowed by this account's legal entity that you can access. Agreements record no payment amounts.");
    }

    private static bool IsBorrower(string role) => string.Equals(role?.Trim(), "Borrower", StringComparison.OrdinalIgnoreCase);
}

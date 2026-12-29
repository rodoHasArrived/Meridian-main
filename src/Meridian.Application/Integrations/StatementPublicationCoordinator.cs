using System.Data.Common;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.FinancialOperations.Reconciliation.Connectors.Ofx;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;

namespace Meridian.Application.Integrations;

/// <summary>One publication path for authorized bank uploads, scheduled files and reconciliation intake.</summary>
public sealed class StatementPublicationCoordinator(
    IStatementPublicationStore store, IFundAccountService accounts, IFundAccountStore bankStore) : IStatementPublicationSink
{
    public static StatementAccountScope Resolve(AccountSummaryDto account, string? tenant, string? company)
    {
        if (account.AccountType != AccountTypeDto.Bank || !account.IsActive ||
            account.OperationalStatus != AccountOperationalStatusDto.Active ||
            string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(company))
            throw new UnauthorizedAccessException("A scoped, active bank account is required.");
        var scope = StatementAccountScope.From(account, tenant, company);
        _ = scope.Key;
        return scope;
    }

    public async Task<StatementPublicationRun?> RetainAsync(StatementImportCommitRequest request,
        StatementParseResult source, IReadOnlyDictionary<int, string> excluded, IReadOnlyCollection<int> quarantined,
        CancellationToken ct)
    {
        if (source.BankStatement is null && source.ConnectorId is not
            (Bai2StatementConnector.ConnectorId or Camt053StatementConnector.ConnectorId or OfxStatementConnector.ConnectorId))
            return null;
        if (!Guid.TryParse(request.FundAccountId, out var id))
            throw new UnauthorizedAccessException("A bank statement requires a verified account.");
        var account = await accounts.GetAccountAsync(id, ct).ConfigureAwait(false)
            ?? throw new UnauthorizedAccessException("The bank account is unavailable.");
        if (source.BankStatement is null && account.AccountType != AccountTypeDto.Bank)
            return null;
        var scope = Resolve(account, request.TenantId, request.CompanyId);
        RequireSource(account, request);
        var plan = StatementPublicationPlanBuilder.Create(scope, request, source, excluded, quarantined);
        var run = await SubmitAsync(plan, request.Document.Content, "Reconciliation", request.ImportedBy, ct).ConfigureAwait(false);
        if (excluded.Count != 0)
            throw new InvalidDataException("The excluded bank rows were retained for review. Correct and review the complete statement before matching.");
        RequirePublished(run, plan.IsComplete);
        return run;
    }

    /// <summary>
    /// Publishes a reviewed bank file. The run is null only for a pence file whose batch was retained before
    /// publication receipts existed: that batch is returned as it is, and no delivery is staged for it.
    /// </summary>
    public async Task<(BankStatementBatchDto Batch, StatementPublicationRun? Run)> ImportFileAsync(
        AccountSummaryDto account, StatementImportCommitRequest request, StatementParseResult source,
        string channel, CancellationToken ct)
    {
        if (source.BankStatement is null || source.HasErrors)
            throw new InvalidDataException("Review and correct the bank file before publication.");
        var scope = Resolve(account, request.TenantId, request.CompanyId);
        RequireSource(account, request);
        var plan = StatementPublicationPlanBuilder.Create(scope, request, source, new Dictionary<int, string>(), []);
        if (StatementSourceCurrency.StatesMinorUnit(request.Document.Content.Span, scope.Currency)
            && await store.FindStatementAsync(scope, plan.CommandKey, ct).ConfigureAwait(false)
                is not { Status: StatementPublicationStatus.Published }
            && await bankStore.GetBankStatementBatchAsync(scope.AccountId, plan.BatchId, ct).ConfigureAwait(false) is { } earlier)
        {
            // Staging would end as a refused delivery that competes with the retained statement for its date.
            return (earlier, null);
        }
        var run = await SubmitAsync(plan, request.Document.Content, channel, request.ImportedBy, ct).ConfigureAwait(false);
        RequirePublished(run, true);
        var batch = await bankStore.GetBankStatementBatchAsync(scope.AccountId, run.BatchId!.Value, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Published bank statement header is missing.");
        return (batch, run);
    }

    public Task<IReadOnlyList<StatementPublicationRun>> ListAsync(StatementAccountScope scope, int offset, int limit, CancellationToken ct) =>
        store.ListStatementImportsAsync(scope, offset, limit, ct);

    public Task<StatementPublicationRun> RetryAsync(StatementAccountScope scope, Guid runId,
        RetryStatementPublicationRequest retry, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(retry.Reason);
        if (retry.ExpectedVersion <= 0 || retry.Reason.Length > 500)
            throw new ArgumentException("Provide a current version and a retry reason up to 500 characters.");
        return ExecuteAsync(scope, runId, retry.ExpectedVersion, actor, retry.Reason.Trim(), ct);
    }

    private async Task<StatementPublicationRun> SubmitAsync(StatementPublicationPlan plan, ReadOnlyMemory<byte> file,
        string channel, string actor, CancellationToken ct)
    {
        var run = await store.StageStatementAsync(plan, file, channel, actor, ct).ConfigureAwait(false);
        if (run.Status != StatementPublicationStatus.Staged)
            return run;
        return await ExecuteAsync(plan.Scope, run.RunId, run.Version, actor, null, ct).ConfigureAwait(false);
    }

    private async Task<StatementPublicationRun> ExecuteAsync(StatementAccountScope scope, Guid runId, long version,
        string actor, string? reason, CancellationToken ct)
    {
        try
        {
            return await store.PublishStatementAsync(scope, runId, version, actor, reason, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or IOException && !ct.IsCancellationRequested)
        {
            // If the connection is still unavailable the staged version remains recoverable. A lost
            // acknowledgement after COMMIT returns the published receipt instead of recording a failure.
            return await store.FailStatementAsync(scope, runId, version, actor, reason, ct).ConfigureAwait(false);
        }
    }

    private static void RequirePublished(StatementPublicationRun run, bool complete)
    {
        if (!complete && run.Status == StatementPublicationStatus.ReviewOnly)
            return;
        if (run.FailureCode == StatementSourceCurrency.MinorUnitFailure)
            throw new InvalidOperationException("This statement states a minor unit such as pence, so its amounts were not published. Request a statement in the account currency.");
        if (run.Status == StatementPublicationStatus.Conflict)
            throw new InvalidOperationException("This statement revision conflicts with retained evidence. Verify the bank revision.");
        if (run.Status != StatementPublicationStatus.Published || !run.ReceiptId.HasValue || !run.BatchId.HasValue)
            throw new InvalidOperationException($"Statement delivery {run.RunId:D} is retained. Retry publication from its account history.");
    }

    private static void RequireSource(AccountSummaryDto account, StatementImportCommitRequest request)
    {
        if (!Guid.TryParse(request.FundAccountId, out var id) || id != account.AccountId ||
            string.IsNullOrWhiteSpace(request.ExternalAccountId) || string.IsNullOrWhiteSpace(request.SourceInstitution) ||
            !new[] { account.AccountCode, account.BankDetails?.AccountNumber, account.BankDetails?.Iban }
                .Any(value => string.Equals(value?.Trim(), request.ExternalAccountId.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            !new[] { account.Institution, account.BankDetails?.BankName }
                .Any(value => string.Equals(value?.Trim(), request.SourceInstitution.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("The statement institution or external identifier does not match the account.");
    }
}

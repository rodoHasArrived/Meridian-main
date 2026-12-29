using Meridian.Contracts.Banking;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Strategies.Services;

public sealed record ReconciliationPortfolioInput(
    DateTimeOffset AsOf,
    decimal Cash,
    decimal TotalEquity,
    IReadOnlyList<ReconciliationPositionInput> Positions)
{
    public decimal UnrealizedPnl { get; init; }
    public bool HasRetainedAccountingPositionPopulation { get; init; }
    public IReadOnlyList<StrategyPositionAccountingEvidence> AccountingPositions { get; init; } = [];
}

public sealed record ReconciliationLedgerInput(
    DateTimeOffset AsOf,
    decimal AssetBalance,
    decimal LiabilityBalance,
    IReadOnlyList<ReconciliationLedgerLineInput> TrialBalance)
{
    public bool HasUnresolvedValuation { get; init; }
    public string? BalanceComparisonUnavailableReason { get; init; }
    public decimal? HistoricalCostNetAssets { get; init; }
    public IReadOnlyList<StrategyPositionAccountingEvidence> AccountingPositions { get; init; } = [];
}

public sealed record ReconciliationPositionInput(string Symbol, bool IsShort);

public sealed record ReconciliationLedgerLineInput(string AccountName, string? Symbol, decimal Balance);

public sealed record ReconciliationCashMovementInput(
    string MovementId,
    decimal Amount,
    DateTimeOffset? AsOf,
    bool IsVoided,
    string Source,
    BankTransactionDto? BankTransaction = null);

public sealed record ReconciliationExternalStatementInput(
    string StatementRowId,
    decimal Amount,
    DateTimeOffset? AsOf,
    string Source,
    string? Reference = null);

public sealed record ReconciliationNormalizedInputs(
    ReconciliationPortfolioInput? Portfolio,
    ReconciliationLedgerInput? Ledger,
    IReadOnlyList<ReconciliationCashMovementInput> InternalCashMovements,
    IReadOnlyList<ReconciliationExternalStatementInput> ExternalStatementRows)
{
    public decimal AmountTolerance { get; init; }
}

/// <summary>Projects a strategy run's ledger snapshot into normalized reconciliation input.</summary>
public interface IStrategyLedgerReconciliationSourceAdapter
{
    ReconciliationLedgerInput? Adapt(StrategyRunDetail detail);
}

/// <summary>Projects a strategy run's portfolio snapshot into normalized reconciliation input.</summary>
public interface IStrategyPortfolioReconciliationSourceAdapter
{
    ReconciliationPortfolioInput? Adapt(StrategyRunDetail detail);
}

/// <summary>Retrieves internal cash movements for a requested reconciliation scope.</summary>
public interface IInternalCashReconciliationSourceAdapter
{
    Task<IReadOnlyList<ReconciliationCashMovementInput>> GetCashMovementsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default);
}

/// <summary>Retrieves external statement rows for a requested reconciliation scope.</summary>
public interface IExternalStatementSource
{
    Task<IReadOnlyList<ReconciliationExternalStatementInput>> GetStatementRowsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default);
}

/// <summary>Provides normalized external statement rows to a reconciliation run.</summary>
public interface IExternalStatementReconciliationSourceAdapter
{
    Task<IReadOnlyList<ReconciliationExternalStatementInput>> GetStatementRowsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default);
}

/// <summary>Maps retained strategy ledger snapshots into reconciliation ledger inputs.</summary>
public sealed class StrategyLedgerReconciliationSourceAdapter : IStrategyLedgerReconciliationSourceAdapter
{
    public ReconciliationLedgerInput? Adapt(StrategyRunDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var ledger = detail.Ledger;
        if (ledger is null)
        {
            return null;
        }

        return new ReconciliationLedgerInput(
            ledger.AsOf,
            ledger.AssetBalance,
            ledger.LiabilityBalance,
            ledger.TrialBalance
                .Select(static line => new ReconciliationLedgerLineInput(line.AccountName, line.Symbol, line.Balance))
                .ToArray())
        {
            HasUnresolvedValuation = ledger.HasUnresolvedValuation,
            BalanceComparisonUnavailableReason = ledger.BalanceComparisonUnavailableReason,
            HistoricalCostNetAssets = ledger.HistoricalCostNetAssets,
            AccountingPositions = ledger.AccountingPositions
        };
    }
}

/// <summary>Maps retained strategy portfolio snapshots into reconciliation portfolio inputs.</summary>
public sealed class StrategyPortfolioReconciliationSourceAdapter : IStrategyPortfolioReconciliationSourceAdapter
{
    public ReconciliationPortfolioInput? Adapt(StrategyRunDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);

        var portfolio = detail.Portfolio;
        if (portfolio is null)
        {
            return null;
        }

        return new ReconciliationPortfolioInput(
            portfolio.AsOf,
            portfolio.Cash,
            portfolio.TotalEquity,
            portfolio.Positions
                .Where(static position => !string.IsNullOrWhiteSpace(position.Symbol))
                .Select(static position => new ReconciliationPositionInput(position.Symbol, position.IsShort))
                .ToArray())
        {
            UnrealizedPnl = portfolio.UnrealizedPnl,
            HasRetainedAccountingPositionPopulation = portfolio.HasRetainedAccountingPositionPopulation,
            AccountingPositions = portfolio.HasRetainedAccountingPositionPopulation || portfolio.AccountingPositions.Count > 0 ? portfolio.AccountingPositions
                : portfolio.Positions.Select(static position => new StrategyPositionAccountingEvidence(position.Symbol,
                    position.AccountScopeId, position.Security?.SecurityId, position.IsShort, position.Quantity,
                    null, null, null, null, "Legacy positions have no retained unitized monetary basis or functional currency.")).ToArray()
        };
    }
}

/// <summary>Maps available bank transactions into internal cash movements for reconciliation.</summary>
public sealed class BankInternalCashReconciliationSourceAdapter : IInternalCashReconciliationSourceAdapter
{
    private readonly IBankTransactionSource? _bankTransactionSource;

    public BankInternalCashReconciliationSourceAdapter(IBankTransactionSource? bankTransactionSource = null)
    {
        _bankTransactionSource = bankTransactionSource;
    }

    public async Task<IReadOnlyList<ReconciliationCashMovementInput>> GetCashMovementsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!request.BankEntityId.HasValue || _bankTransactionSource is null)
        {
            return Array.Empty<ReconciliationCashMovementInput>();
        }

        var transactions = await _bankTransactionSource
            .GetBankTransactionsAsync(request.BankEntityId.Value, ct)
            .ConfigureAwait(false);

        return transactions
            .Select(static txn => new ReconciliationCashMovementInput(
                MovementId: txn.BankTransactionId.ToString("N"),
                Amount: txn.Amount,
                AsOf: new DateTimeOffset(txn.TransactionDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                IsVoided: txn.IsVoided,
                Source: "bank",
                BankTransaction: txn))
            .ToArray();
    }
}

/// <summary>Delegates reconciliation statement retrieval to the configured external statement source.</summary>
public sealed class ExternalStatementReconciliationSourceAdapter : IExternalStatementReconciliationSourceAdapter
{
    private readonly IExternalStatementSource _externalStatementSource;

    public ExternalStatementReconciliationSourceAdapter(IExternalStatementSource externalStatementSource)
    {
        _externalStatementSource = externalStatementSource ?? throw new ArgumentNullException(nameof(externalStatementSource));
    }

    public Task<IReadOnlyList<ReconciliationExternalStatementInput>> GetStatementRowsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default) =>
        _externalStatementSource.GetStatementRowsAsync(request, ct);
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class ProductionSafeImplementationAttribute(string justification) : Attribute
{
    public string Justification { get; } = justification;
}

/// <summary>Supplies an empty external statement population when no statement provider is configured.</summary>
[ProductionSafeImplementation(
    "External statement input is optional; an absent provider contributes no statement rows and does not replace durable run storage.")]
public sealed class NullExternalStatementSource : IExternalStatementSource
{
    public Task<IReadOnlyList<ReconciliationExternalStatementInput>> GetStatementRowsAsync(
        ReconciliationRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult<IReadOnlyList<ReconciliationExternalStatementInput>>(
            Array.Empty<ReconciliationExternalStatementInput>());
    }
}

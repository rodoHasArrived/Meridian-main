using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Strategies.Services;

/// <summary>Projects normalized inputs into independently described checks in stable order.</summary>
public interface IReconciliationCheckContributor
{
    string ContributorId { get; }
    int Order { get; }
    IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs);
}

/// <summary>Checks the mandatory population before any result can be retained.</summary>
public sealed class ReconciliationProjectionService
{
    private readonly IReconciliationCheckContributor[] _contributors;
    private readonly PositionReconciliationCheckContributor _positions;

    public static IReadOnlyList<IReconciliationCheckContributor> BuiltIns { get; } = Array.AsReadOnly<IReconciliationCheckContributor>(
    [
        new AmountReconciliationCheckContributor(),
        new PositionReconciliationCheckContributor(),
        new InternalCashReconciliationCheckContributor(),
        new ExternalStatementReconciliationCheckContributor()
    ]);

    public ReconciliationProjectionService() : this(BuiltIns) { }

    public ReconciliationProjectionService(IReadOnlyList<IReconciliationCheckContributor> contributors)
    {
        ArgumentNullException.ThrowIfNull(contributors);
        _contributors = contributors.OrderBy(static item => item.Order)
            .ThenBy(static item => item.ContributorId, StringComparer.Ordinal).ToArray();
        var byId = new Dictionary<string, IReconciliationCheckContributor>(StringComparer.OrdinalIgnoreCase);
        foreach (var contributor in _contributors)
        {
            var id = contributor.ContributorId;
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            if (!string.Equals(id, id.Trim(), StringComparison.Ordinal))
                throw new InvalidOperationException($"Invalid reconciliation contributor ID '{id}'.");
            if (!byId.TryAdd(id, contributor))
                throw new InvalidOperationException($"Duplicate reconciliation contributor '{id}' from " +
                    $"'{byId[id].GetType().Name}' and '{contributor.GetType().Name}'.");
        }

        foreach (var required in BuiltIns)
        {
            if (!byId.TryGetValue(required.ContributorId, out var registered) || registered.GetType() != required.GetType())
                throw new InvalidOperationException($"Required reconciliation contributor '{required.ContributorId}' is missing.");
        }

        _positions = _contributors.OfType<PositionReconciliationCheckContributor>().Single();
    }

    // Ownership does not depend on the current portfolio. An extension cannot claim a
    // conditional check in a run where the mandatory contributor has no comparable inputs.
    private static string? ReservedOwner(string id) => id.ToLowerInvariant() switch
    {
        "cash-balance" or "net-equity" or "historical-cost-equity-unavailable" => "amounts",
        "bank-net-vs-ledger-cash" or "bank-ledger-coverage-missing" or "bank-coverage-missing" => "internal-cash",
        "external-statement-vs-internal-cash" => "external-statement",
        "ledger-summary-missing" or "portfolio-summary-missing" => "positions",
        var key when key.StartsWith("long-", StringComparison.Ordinal) || key.StartsWith("short-", StringComparison.Ordinal)
            || key.StartsWith("ledger-long-", StringComparison.Ordinal) || key.StartsWith("ledger-short-", StringComparison.Ordinal)
            || key.StartsWith("position-", StringComparison.Ordinal) => "positions",
        _ => null
    };

    public IReadOnlyList<ReconciliationCheck> Project(ReconciliationNormalizedInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ReconciliationCheck>();
        foreach (var contributor in _contributors)
        {
            foreach (var check in contributor.Project(inputs))
            {
                var id = check.Input.CheckId;
                if (string.IsNullOrWhiteSpace(id) || id.Trim() != id || !Enum.IsDefined(check.Metadata.Scope))
                    throw new InvalidOperationException($"Invalid reconciliation check ID or scope from '{contributor.ContributorId}'.");
                if (ReservedOwner(id) is { } owner && !string.Equals(owner, contributor.ContributorId, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Reconciliation check '{id}' is reserved for '{owner}', claimed by '{contributor.ContributorId}'.");
                if (!owners.TryAdd(id, contributor.ContributorId))
                    throw new InvalidOperationException($"Duplicate reconciliation check '{id}' from " +
                        $"'{owners[id]}' and '{contributor.ContributorId}'.");
                result.Add(check);
            }
        }
        return result;
    }

    public IReadOnlyList<PortfolioLedgerCheckDto> BuildChecks(ReconciliationNormalizedInputs inputs)
        => Project(inputs).Select(static check => check.Input).ToArray();

    public IReadOnlyList<StrategyPositionAccountingCheck> BuildPositionChecks(
        ReconciliationNormalizedInputs inputs, ReconciliationRunRequest request)
        => _positions.BuildPositionChecks(inputs, request);
}

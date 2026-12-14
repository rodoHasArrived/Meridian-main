using System.Globalization;
using Meridian.Contracts.RuleEvaluation;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Live.Designer;

/// <summary>
/// Records a <see cref="StrategyDecisionRecord"/> each time a designer run's decision for a
/// symbol changes, with one <see cref="DecisionReason"/> per evaluated cell.
/// </summary>
/// <remarks>
/// <para>
/// Only changes are written. A run evaluating a symbol on every bar produces one record when the
/// symbol becomes a target and one when it stops being one, so storage grows with decisions, not
/// with bars. The baseline is "not a target", because a fresh run owns nothing: a symbol that
/// never passes its gates produces no records at all.
/// </para>
/// <para>
/// An indeterminate pass (a cold field, an evaluation fault, an unattributable holding) is not a
/// decision and is never recorded; the strategy holds whatever it had, and so does the trace.
/// </para>
/// </remarks>
internal sealed class DesignerDecisionRecorder
{
    /// <summary>Records kept per run before the oldest are dropped.</summary>
    internal const int MaxRecords = 10_000;

    internal const string SchemaVersion = "1.0.0";

    internal const string KernelVersion = "strategy-designer-csharp-v1";

    private readonly DesignerStrategyPlan _plan;
    private readonly ILogger? _logger;
    private readonly List<StrategyDecisionRecord> _records = [];
    private readonly HashSet<string> _targeted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _latestIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _reportedTrim;

    public DesignerDecisionRecorder(DesignerStrategyPlan plan, ILogger? logger)
    {
        _plan = plan;
        _logger = logger;
    }

    public IReadOnlyList<StrategyDecisionRecord> Records => _records;

    /// <summary>True when the last recorded decision for <paramref name="symbol"/> was an entry.</summary>
    public bool IsTargeted(string symbol) => _targeted.Contains(symbol);

    /// <summary>
    /// Appends a decision for <paramref name="symbol"/> and makes it the symbol's latest record.
    /// </summary>
    public void Record(
        DateTimeOffset decidedAt,
        string symbol,
        StrategyDecisionOutcome outcome,
        IReadOnlyList<DecisionReason> reasons,
        long? intendedQuantity,
        decimal? referencePrice)
    {
        if (outcome == StrategyDecisionOutcome.Enter)
        {
            _targeted.Add(symbol);
        }
        else
        {
            _targeted.Remove(symbol);
        }

        var signalId = Guid.NewGuid();
        var record = new StrategyDecisionRecord(
            SignalId: signalId,
            Input: new DecisionInput(
                SubjectId: symbol,
                SubjectType: "symbol",
                Context: _plan.DocumentId),
            Decision: new DecisionResult<StrategyDecisionOutcome>(
                outcome,
                reasons,
                new DecisionTrace(
                    SchemaVersion,
                    KernelVersion,
                    decidedAt,
                    CorrelationId: signalId.ToString("N"),
                    Metadata: new Dictionary<string, string?>
                    {
                        ["kernel"] = "strategy-designer",
                        ["documentId"] = _plan.DocumentId,
                        ["tradeCellId"] = _plan.Trade.CellId
                    })),
            IntendedQuantity: intendedQuantity,
            ReferencePrice: referencePrice);

        TrimIfFull();
        _records.Add(record);
        _latestIndex[symbol] = _records.Count - 1;
    }

    /// <summary>
    /// Attaches <paramref name="orderId"/> to the symbol's latest decision when that decision is
    /// the one the order carries out and has no order yet.
    /// </summary>
    public void LinkOrder(string symbol, Guid orderId, bool isEntry)
    {
        if (!_latestIndex.TryGetValue(symbol, out var index))
        {
            return;
        }

        var latest = _records[index];
        var expected = isEntry ? StrategyDecisionOutcome.Enter : StrategyDecisionOutcome.Exit;
        if (latest.OrderId is not null || latest.Decision.Score != expected)
        {
            return;
        }

        _records[index] = latest with { OrderId = orderId };
    }

    /// <summary>
    /// Adds a reason to the symbol's latest decision while it has no order: what stopped the
    /// decision becoming an order is part of why it did not trade.
    /// </summary>
    public void AppendReason(string symbol, DecisionReason reason)
    {
        if (!_latestIndex.TryGetValue(symbol, out var index))
        {
            return;
        }

        var latest = _records[index];
        if (latest.OrderId is not null)
        {
            return;
        }

        _records[index] = latest with
        {
            Decision = latest.Decision with { Reasons = [.. latest.Decision.Reasons, reason] }
        };
    }

    private void TrimIfFull()
    {
        if (_records.Count < MaxRecords)
        {
            return;
        }

        var drop = MaxRecords / 10;
        _records.RemoveRange(0, drop);
        foreach (var symbol in _latestIndex.Keys.ToArray())
        {
            var shifted = _latestIndex[symbol] - drop;
            if (shifted < 0)
            {
                _latestIndex.Remove(symbol);
            }
            else
            {
                _latestIndex[symbol] = shifted;
            }
        }

        if (!_reportedTrim)
        {
            _reportedTrim = true;
            _logger?.LogWarning(
                "Designer document {DocumentId} reached {MaxRecords} decision records; the oldest {Dropped} were "
                + "dropped and later overflows drop the same way",
                _plan.DocumentId,
                MaxRecords,
                drop);
        }
    }

    /// <summary>
    /// One reason per gate in <paramref name="gates"/>, evaluated against <paramref name="fields"/>.
    /// Every gate is evaluated, not only up to the first failure, so the explanation shows each
    /// cell's state rather than stopping where the strategy's short-circuit did.
    /// </summary>
    public static IEnumerable<DecisionReason> ExplainGates(
        IReadOnlyList<DesignerGate> gates,
        IReadOnlyDictionary<string, decimal> fields,
        string kind)
    {
        foreach (var gate in gates)
        {
            var evidence = gate.Expression.ReferencedFields()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(field => fields.TryGetValue(field, out var value)
                    ? $"{field}={value.ToString(CultureInfo.InvariantCulture)}"
                    : $"{field}=unavailable")
                .ToArray();

            string code;
            string verdict;
            try
            {
                var passed = gate.Expression.EvaluateCondition(fields);
                code = passed ? $"{kind}_PASSED" : $"{kind}_FAILED";
                verdict = passed ? "passed" : "failed";
            }
            catch (DesignerExpressionException ex)
            {
                code = $"{kind}_UNEVALUABLE";
                verdict = $"could not be evaluated ({ex.Message})";
            }

            var condition = string.IsNullOrWhiteSpace(gate.Source) ? string.Empty : $" `{gate.Source}`";
            var values = evidence.Length == 0 ? string.Empty : $" ({string.Join(", ", evidence)})";
            yield return new DecisionReason(
                RuleId: gate.CellId,
                Weight: 1.0,
                ReasonCode: code,
                HumanExplanation: $"{gate.Label}{condition} {verdict}{values}",
                Severity: DecisionSeverity.Info,
                EvidenceRefs: evidence);
        }
    }
}

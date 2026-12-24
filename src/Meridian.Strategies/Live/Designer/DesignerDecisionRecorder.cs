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
/// <para>
/// What held an entry back is bounded too. A block that repeats on every pass with changing
/// figures (a risk guard re-evaluated at each new price) collapses into its first occurrence and
/// one running summary of the repeats, and the summary is refreshed only when the repeat count
/// reaches a power of two, so a record changes O(log n) times for n repeats instead of n times.
/// Past <see cref="MaxAppendedReasons"/> distinct blocks a record stops growing and says so.
/// </para>
/// </remarks>
internal sealed class DesignerDecisionRecorder
{
    /// <summary>Records kept per run before the oldest are dropped.</summary>
    internal const int MaxRecords = 10_000;

    /// <summary>
    /// Reasons appended to one record after it was taken (what held it back) before further ones
    /// are dropped behind an explicit <see cref="ReasonsCappedCode"/> reason.
    /// </summary>
    internal const int MaxAppendedReasons = 32;

    /// <summary>Reason code of the summary that collapses repeats of the block before it.</summary>
    internal const string RepeatedCodeSuffix = "_REPEATED";

    /// <summary>Reason code marking a record that stopped retaining appended reasons.</summary>
    internal const string ReasonsCappedCode = "REASONS_CAPPED";

    internal const string SchemaVersion = "1.0.0";

    internal const string KernelVersion = "strategy-designer-csharp-v1";

    private readonly DesignerStrategyPlan _plan;
    private readonly ILogger? _logger;
    private readonly List<StrategyDecisionRecord> _records = [];
    private readonly HashSet<string> _targeted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _latestIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HeldBack> _heldBack = new(StringComparer.OrdinalIgnoreCase);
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
        // The superseded record keeps the exact count of the repeats it saw.
        FoldRepeats(symbol);
        _heldBack.Remove(symbol);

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

        FoldRepeats(symbol);
        _heldBack.Remove(symbol);
        _records[index] = _records[index] with { OrderId = orderId };
    }

    /// <summary>
    /// Adds a reason to the symbol's latest decision while it has no order: what stopped the
    /// decision becoming an order is part of why it did not trade.
    /// </summary>
    /// <remarks>
    /// An identical repeat of the last block changes nothing. A repeat of the same block (same
    /// rule, code and severity) with different figures is counted against the first occurrence
    /// and shown as one summary reason, refreshed at repeat counts 2, 4, 8, ... and exactly when
    /// the record is superseded or linked to its order.
    /// </remarks>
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

        if (!_heldBack.TryGetValue(symbol, out var state))
        {
            state = new HeldBack();
            _heldBack[symbol] = state;
        }

        if (state.Last is { } last && IsSameBlock(last, reason))
        {
            if (IsSameReason(last, reason))
            {
                // Adds nothing to the explanation, and each change is retained as a new version.
                return;
            }

            state.Last = reason;
            state.Repeats++;
            if ((state.Repeats & (state.Repeats - 1)) == 0)
            {
                WriteRepeatSummary(index, state);
            }

            return;
        }

        FoldRepeats(symbol);
        if (state.Capped)
        {
            return;
        }

        latest = _records[index];
        if (state.Appended >= MaxAppendedReasons)
        {
            state.Capped = true;
            state.Last = null;
            _records[index] = WithReasons(latest, [.. latest.Decision.Reasons, new DecisionReason(
                RuleId: reason.RuleId,
                Weight: 0.0,
                ReasonCode: ReasonsCappedCode,
                HumanExplanation: string.Create(CultureInfo.InvariantCulture,
                    $"{MaxAppendedReasons} reason(s) were added to this decision after it was taken; later ones are not retained"),
                Severity: DecisionSeverity.Warning)]);
            return;
        }

        state.Appended++;
        state.Last = reason;
        state.Repeats = 1;
        state.Folded = 1;
        state.HasSummary = false;
        _records[index] = WithReasons(latest, [.. latest.Decision.Reasons, reason]);
    }

    /// <summary>Brings the symbol's repeat summary up to its exact count, if it is behind.</summary>
    private void FoldRepeats(string symbol)
    {
        if (_heldBack.TryGetValue(symbol, out var state)
            && state.Repeats > state.Folded
            && _latestIndex.TryGetValue(symbol, out var index))
        {
            WriteRepeatSummary(index, state);
        }
    }

    private void WriteRepeatSummary(int index, HeldBack state)
    {
        var last = state.Last!;
        var summary = new DecisionReason(
            RuleId: last.RuleId,
            Weight: last.Weight,
            ReasonCode: last.ReasonCode + RepeatedCodeSuffix,
            HumanExplanation: string.Create(CultureInfo.InvariantCulture,
                $"Seen {state.Repeats} time(s) with changing figures; latest: {last.HumanExplanation}"),
            Severity: last.Severity,
            EvidenceRefs: last.EvidenceRefs);

        var record = _records[index];
        var reasons = record.Decision.Reasons;
        IReadOnlyList<DecisionReason> next = state.HasSummary
            ? [.. reasons.Take(reasons.Count - 1), summary]
            : [.. reasons, summary];
        state.HasSummary = true;
        state.Folded = state.Repeats;
        _records[index] = WithReasons(record, next);
    }

    private static StrategyDecisionRecord WithReasons(StrategyDecisionRecord record, IReadOnlyList<DecisionReason> reasons) =>
        record with { Decision = record.Decision with { Reasons = reasons } };

    private static bool IsSameBlock(DecisionReason left, DecisionReason right) =>
        string.Equals(left.RuleId, right.RuleId, StringComparison.Ordinal)
        && string.Equals(left.ReasonCode, right.ReasonCode, StringComparison.Ordinal)
        && left.Severity == right.Severity;

    private static bool IsSameReason(DecisionReason left, DecisionReason right) =>
        IsSameBlock(left, right)
        && string.Equals(left.HumanExplanation, right.HumanExplanation, StringComparison.Ordinal)
        && left.Weight.Equals(right.Weight)
        && (left.EvidenceRefs ?? []).SequenceEqual(right.EvidenceRefs ?? [], StringComparer.Ordinal);

    /// <summary>What held one symbol's latest record back, for collapsing and capping reasons.</summary>
    private sealed class HeldBack
    {
        public DecisionReason? Last { get; set; }

        /// <summary>Occurrences of the current block, the first included.</summary>
        public int Repeats { get; set; }

        /// <summary>The count the record's summary reason currently shows.</summary>
        public int Folded { get; set; }

        public bool HasSummary { get; set; }

        public int Appended { get; set; }

        public bool Capped { get; set; }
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
                _heldBack.Remove(symbol);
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

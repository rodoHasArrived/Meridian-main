using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

/// <summary>
/// Applies a hypothetical proposal (deposits, withdrawals, position reductions and additions) to a
/// copy of one account baseline and evaluates it with <see cref="LinearAccountStressModel"/> under
/// the same scenarios as the current account, so the two can be compared before any separately
/// governed action.
/// </summary>
/// <remarks>
/// <para>
/// Trades happen at the reported market value with no costs, taxes, slippage or market impact, so
/// they leave equity unchanged. Deposits and long-sale proceeds repay the margin loan first.
/// Withdrawals and purchases use positive reported cash first; any remainder is assumed to be
/// borrowed, which a cash-regime account or an account with no reported loan cannot do. Short-sale
/// proceeds are held as cash and do not repay the loan.
/// </para>
/// <para>
/// The adjusted baseline is not account evidence. Provider margin figures are cleared on it
/// because they describe the reported account, and nothing here writes to any account, order,
/// ledger or borrowing record.
/// </para>
/// </remarks>
public static class MarginStressProposalModel
{
    public const int MaxProposals = 4;
    public const int MaxAdjustments = 20;
    private const decimal MaxAmount = 1_000_000_000_000m;

    /// <summary>Returns problems with a proposal's shape; empty when it can be applied to a baseline.</summary>
    public static IReadOnlyList<string> Validate(MarginStressProposalDto proposal)
    {
        var errors = new List<string>();
        if (proposal is null)
        {
            errors.Add("A proposal is required.");
            return errors;
        }

        var label = string.IsNullOrWhiteSpace(proposal.Name) ? "Proposal" : $"Proposal '{proposal.Name.Trim()}'";
        if (string.IsNullOrWhiteSpace(proposal.Name))
            errors.Add("Each proposal needs a name.");
        else if (proposal.Name.Trim().Length > 120)
            errors.Add($"{label}: the name must be 120 characters or fewer.");
        if (string.IsNullOrWhiteSpace(proposal.ProviderId) || string.IsNullOrWhiteSpace(proposal.AccountId))
            errors.Add($"{label}: choose the provider and account it adjusts.");

        var adjustments = proposal.Adjustments ?? [];
        if (adjustments.Count == 0)
            errors.Add($"{label}: add at least one adjustment.");
        else if (adjustments.Count > MaxAdjustments)
            errors.Add($"{label}: at most {MaxAdjustments} adjustments are allowed.");

        for (var i = 0; i < adjustments.Count; i++)
        {
            var adjustment = adjustments[i];
            var where = $"{label}, adjustment {i + 1}";
            if (adjustment is null)
            {
                errors.Add($"{where}: missing.");
                continue;
            }

            switch (adjustment.Kind)
            {
                case MarginStressAdjustmentKinds.CashDeposit:
                case MarginStressAdjustmentKinds.CashWithdrawal:
                    if (adjustment.Amount is not { } cash || cash <= 0m || cash > MaxAmount)
                        errors.Add($"{where}: a cash amount must be above zero and at most {MaxAmount.ToString(CultureInfo.InvariantCulture)}.");
                    if (!string.IsNullOrWhiteSpace(adjustment.Symbol) || adjustment.ReducePercent.HasValue)
                        errors.Add($"{where}: a cash adjustment takes only an amount.");
                    break;
                case MarginStressAdjustmentKinds.ReducePosition:
                    ValidateSymbol(errors, where, adjustment.Symbol);
                    if (adjustment.ReducePercent is not { } percent || percent <= 0m || percent > 100m)
                        errors.Add($"{where}: the reduction must be above 0% and at most 100%.");
                    if (adjustment.Amount.HasValue)
                        errors.Add($"{where}: a reduction takes a percent, not an amount.");
                    break;
                case MarginStressAdjustmentKinds.AddPosition:
                    ValidateSymbol(errors, where, adjustment.Symbol);
                    if (adjustment.Amount is not { } value || value == 0m || Math.Abs(value) > MaxAmount)
                        errors.Add($"{where}: the added market value must be non-zero and at most {MaxAmount.ToString(CultureInfo.InvariantCulture)} in size.");
                    if (adjustment.ReducePercent.HasValue)
                        errors.Add($"{where}: an addition takes an amount, not a percent.");
                    if (LinearAccountStressModel.IsOccOptionSymbol(adjustment.Symbol))
                        errors.Add($"{where}: options are not revalued by this model, so they cannot be added.");
                    break;
                default:
                    errors.Add($"{where}: kind must be one of {string.Join(", ", MarginStressAdjustmentKinds.All)}.");
                    break;
            }
        }

        return errors;
    }

    /// <summary>
    /// Returns the hypothetical baseline after every adjustment, in order, with a description of
    /// each and the assumptions it relied on.
    /// </summary>
    /// <exception cref="ArgumentException">An adjustment cannot be applied to this baseline.</exception>
    public static (MarginStressBaselineDto Adjusted, IReadOnlyList<string> Applied, IReadOnlyList<string> Warnings) Apply(
        MarginStressBaselineDto baseline,
        MarginStressProposalDto proposal)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(proposal);
        var errors = Validate(proposal);
        if (errors.Count > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(proposal));

        var state = new State(baseline);
        var applied = new List<string>();
        foreach (var adjustment in proposal.Adjustments)
            applied.Add(state.Apply(adjustment));

        var positions = state.Positions
            .OrderBy(static p => p.Symbol, StringComparer.Ordinal)
            .ThenBy(static p => p.Currency, StringComparer.Ordinal)
            .ToArray();
        var adjusted = baseline with
        {
            ReportedEquity = state.Equity,
            ReportedCash = state.Cash,
            ProviderMarginLoan = state.SignedLoan(),
            ProviderMaintenanceMargin = null,
            ProviderExcessLiquidity = null,
            Positions = positions,
            Fingerprint = string.Empty
        };
        state.Warnings.Add("Provider-reported maintenance and excess liquidity describe the reported account and are cleared on this hypothetical baseline.");
        return (adjusted with { Fingerprint = LinearAccountStressModel.ComputeFingerprint(adjusted) }, applied, state.Warnings);
    }

    /// <summary>Evaluates a proposal under every scenario and compares it with the current account result.</summary>
    /// <exception cref="ArgumentException">An adjustment cannot be applied to this baseline.</exception>
    public static MarginStressProposalResultDto Evaluate(
        MarginStressBaselineDto baseline,
        MarginStressProposalDto proposal,
        IReadOnlyList<MarginStressScenarioResultDto> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        var (adjusted, applied, warnings) = Apply(baseline, proposal);
        var comparisons = current.Select(scenarioResult =>
        {
            var before = scenarioResult.Accounts.FirstOrDefault(account =>
                string.Equals(account.ProviderId, baseline.ProviderId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(account.AccountId, baseline.AccountId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Scenario '{scenarioResult.Scenario.Name}' has no current result for {baseline.ProviderId}/{baseline.AccountId}.", nameof(current));
            var after = LinearAccountStressModel.Evaluate(adjusted, scenarioResult.Scenario);
            return new MarginStressProposalComparisonDto(
                ScenarioName: scenarioResult.Scenario.Name,
                Proposed: after,
                CurrentModeledBreach: before.ModeledBreach,
                ProposedModeledBreach: after.ModeledBreach,
                StressedEquityChange: after.StressedEquity - before.StressedEquity,
                StressedHeadroomChange: Difference(after.StressedModeledHeadroom, before.StressedModeledHeadroom),
                HeadroomAfterFinancingChange: Difference(after.StressedHeadroomAfterFinancing, before.StressedHeadroomAfterFinancing),
                StressedFinancingCostChange: Difference(after.HorizonFinancingCostAtStressedRate, before.HorizonFinancingCostAtStressedRate),
                UniformMoveToZeroHeadroomChangePoints: Difference(after.UniformPriceChangeToZeroHeadroomPercent, before.UniformPriceChangeToZeroHeadroomPercent));
        }).ToArray();

        return new MarginStressProposalResultDto(
            Proposal: proposal,
            SourceFingerprint: baseline.Fingerprint,
            AdjustedBaseline: adjusted,
            AppliedAdjustments: applied,
            Comparisons: comparisons,
            Warnings: warnings);
    }

    private static decimal? Difference(decimal? after, decimal? before)
        => after.HasValue && before.HasValue ? after.Value - before.Value : null;

    private static void ValidateSymbol(List<string> errors, string where, string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            errors.Add($"{where}: a position adjustment needs a symbol.");
        else if (symbol.Trim().Length > 64)
            errors.Add($"{where}: the symbol must be 64 characters or fewer.");
    }

    private static string Format(decimal value) => value.ToString("#,0.00", CultureInfo.InvariantCulture);

    private sealed class State
    {
        private readonly MarginStressBaselineDto _baseline;
        private readonly bool _loanReportedNegative;
        private decimal? _loan;
        // Cash a proposal can spend: positive reported cash, plus deposits and proceeds that did not
        // repay the loan. Reported cash can stay negative (a debit) while short proceeds are available.
        private decimal _spendable;

        public State(MarginStressBaselineDto baseline)
        {
            _baseline = baseline;
            Equity = baseline.ReportedEquity;
            Cash = baseline.ReportedCash;
            _loanReportedNegative = baseline.ProviderMarginLoan < 0m;
            _loan = baseline.ProviderMarginLoan is { } loan ? Math.Abs(loan) : null;
            Positions = [.. baseline.Positions ?? []];
            _spendable = Math.Max(baseline.ReportedCash, 0m);
        }

        public decimal Equity { get; private set; }
        public decimal Cash { get; private set; }
        public List<MarginStressBaselinePositionDto> Positions { get; }
        public List<string> Warnings { get; } = [];
        private string Currency => _baseline.Currency;

        public decimal? SignedLoan() => _loan is { } loan && _loanReportedNegative ? -loan : _loan;

        public string Apply(MarginStressAdjustmentDto adjustment)
        {
            switch (adjustment.Kind)
            {
                case MarginStressAdjustmentKinds.CashDeposit:
                    {
                        var amount = adjustment.Amount!.Value;
                        Equity += amount;
                        var repaid = Receive(amount);
                        return $"Deposit {Format(amount)} {Currency}{RepaidText(repaid)}.";
                    }
                case MarginStressAdjustmentKinds.CashWithdrawal:
                    {
                        var amount = adjustment.Amount!.Value;
                        Equity -= amount;
                        var borrowed = Pay(amount, "withdrawal");
                        return $"Withdraw {Format(amount)} {Currency}{BorrowedText(borrowed)}.";
                    }
                case MarginStressAdjustmentKinds.ReducePosition:
                    return Reduce(adjustment.Symbol!.Trim(), adjustment.ReducePercent!.Value);
                case MarginStressAdjustmentKinds.AddPosition:
                    return Add(adjustment.Symbol!.Trim(), adjustment.Amount!.Value);
                default:
                    throw new ArgumentException($"Unknown adjustment kind '{adjustment.Kind}'.");
            }
        }

        private string Reduce(string symbol, decimal percent)
        {
            var index = FindLinear(symbol, required: true)!.Value;
            var position = Positions[index];
            var value = position.MarketValue!.Value;
            var fraction = percent / 100m;
            var sold = value * fraction;
            if (percent == 100m)
                Positions.RemoveAt(index);
            else
                Positions[index] = position with { Quantity = position.Quantity * (1m - fraction), MarketValue = value - sold };

            if (sold > 0m)
            {
                var repaid = Receive(sold);
                return $"Sell {percent.ToString(CultureInfo.InvariantCulture)}% of {symbol} ({Format(sold)} {Currency} at reported value){RepaidText(repaid)}.";
            }

            var borrowed = Pay(-sold, $"covering {symbol}");
            return $"Cover {percent.ToString(CultureInfo.InvariantCulture)}% of the {symbol} short ({Format(-sold)} {Currency} at reported value){BorrowedText(borrowed)}.";
        }

        private string Add(string symbol, decimal amount)
        {
            var index = FindLinear(symbol, required: false);
            if (index is { } existingIndex)
            {
                var existing = Positions[existingIndex];
                var value = existing.MarketValue!.Value;
                if (Math.Sign(value) != Math.Sign(amount))
                    throw new ArgumentException($"Adding {Format(amount)} to {symbol} would reduce or flip the reported position; use a reduction instead.");
                Positions[existingIndex] = existing with { Quantity = existing.Quantity * (value + amount) / value, MarketValue = value + amount };
            }
            else
            {
                Positions.Add(new MarginStressBaselinePositionDto(symbol, 0m, amount, Currency, MarginStressPositionTreatments.Linear));
                Warnings.Add($"{symbol} is added by market value only; its quantity is not modeled and it is treated as a linear position in {Currency}.");
            }

            if (amount > 0m)
            {
                var borrowed = Pay(amount, $"buying {symbol}");
                return $"Buy {Format(amount)} {Currency} of {symbol} at stated value{BorrowedText(borrowed)}.";
            }

            Cash += -amount;
            _spendable += -amount;
            return $"Sell short {Format(-amount)} {Currency} of {symbol}; proceeds are held as cash and do not repay the loan.";
        }

        private int? FindLinear(string symbol, bool required)
        {
            var matches = Positions
                .Select((position, index) => (position, index))
                .Where(item => string.Equals(item.position.Symbol?.Trim(), symbol, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length == 0)
            {
                if (required)
                    throw new ArgumentException($"{symbol} is not a position in {_baseline.ProviderId}/{_baseline.AccountId}.");
                return null;
            }

            if (matches.Length > 1)
                throw new ArgumentException($"{symbol} appears on more than one position row in {_baseline.ProviderId}/{_baseline.AccountId}; the adjustment is ambiguous.");
            var (match, matchIndex) = matches[0];
            var foreign = !string.IsNullOrWhiteSpace(match.Currency) &&
                          !string.Equals(match.Currency.Trim(), Currency, StringComparison.OrdinalIgnoreCase);
            if (match.Treatment != MarginStressPositionTreatments.Linear || match.MarketValue is not { } value || value == 0m || foreign)
                throw new ArgumentException($"{symbol} is not revalued by this model ({match.Treatment}), so it cannot be adjusted.");
            return matchIndex;
        }

        /// <summary>Adds cash, repaying the loan first. Returns the amount repaid.</summary>
        private decimal Receive(decimal amount)
        {
            Cash += amount;
            var repaid = _loan is { } loan && loan > 0m ? Math.Min(loan, amount) : 0m;
            if (repaid > 0m)
                _loan -= repaid;
            _spendable += amount - repaid;
            return repaid;
        }

        /// <summary>Spends cash; beyond positive reported cash the remainder is borrowed. Returns the amount borrowed.</summary>
        private decimal Pay(decimal amount, string purpose)
        {
            var fromCash = Math.Min(_spendable, amount);
            _spendable -= fromCash;
            var borrowed = amount - fromCash;
            if (borrowed > 0m)
            {
                if (_baseline.MarginRegime == "Cash")
                    throw new ArgumentException($"The {purpose} needs {Format(borrowed)} {Currency} more than the cash available to it, and a cash account cannot borrow.");
                if (_loan is null)
                    throw new ArgumentException($"The {purpose} needs {Format(borrowed)} {Currency} more than the cash available to it, and the provider reported no margin loan, so borrowing cannot be modeled.");
                _loan += borrowed;
                Warnings.Add($"The {purpose} assumes {Format(borrowed)} {Currency} of additional margin borrowing is available; Meridian does not confirm borrowing capacity.");
            }

            Cash -= amount;
            return borrowed;
        }

        private string RepaidText(decimal repaid)
            => repaid > 0m ? $"; repays {Format(repaid)} {Currency} of the margin loan" : string.Empty;

        private string BorrowedText(decimal borrowed)
            => borrowed > 0m ? $"; borrows {Format(borrowed)} {Currency} (assumed available)" : string.Empty;
    }
}

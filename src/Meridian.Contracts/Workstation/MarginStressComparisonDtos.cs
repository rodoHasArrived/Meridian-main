namespace Meridian.Contracts.Workstation;

/// <summary>
/// Selects one scenario from each of two retained runs. Scenario names identify retained
/// assumptions within a run; they are not matched automatically across runs.
/// </summary>
public sealed record MarginStressRunComparisonRequestDto(
    string ReferenceRunId = default!,
    string ReferenceScenarioName = default!,
    string CandidateRunId = default!,
    string CandidateScenarioName = default!);

/// <summary>
/// A paired account comparison on identical retained baseline inputs. All changes are candidate
/// minus reference in the account currency; a missing operand produces a null change.
/// The two original results retain their coverage, warnings and unavailable values.
/// </summary>
public sealed record MarginStressAccountComparisonDto(
    MarginStressAccountResultDto Reference = default!,
    MarginStressAccountResultDto Candidate = default!,
    decimal StressedEquityChange = default,
    decimal? StressedHeadroomChange = null,
    decimal? HeadroomAfterFinancingChange = null,
    decimal? StressedFinancingCostChange = null);

/// <summary>Paired totals within one native currency; never shared collateral or transferable cash.</summary>
public sealed record MarginStressCurrencyComparisonDto(
    MarginStressCurrencyTotalDto Reference = default!,
    MarginStressCurrencyTotalDto Candidate = default!,
    decimal StressedEquityChange = default);

/// <summary>
/// A comparison of retained hypothetical scenarios. Status is Comparable or NotComparable.
/// An incompatible baseline population, owner scope or model returns reasons and no deltas.
/// Comparison does not grant transaction authority or establish complete instrument coverage.
/// </summary>
public sealed record MarginStressRunComparisonDto(
    string ReferenceRunId = default!,
    string CandidateRunId = default!,
    string Status = default!,
    IReadOnlyList<string> Reasons = default!,
    MarginStressScenarioDto ReferenceScenario = default!,
    MarginStressScenarioDto CandidateScenario = default!,
    IReadOnlyList<MarginStressAccountComparisonDto> Accounts = default!,
    IReadOnlyList<MarginStressCurrencyComparisonDto> CurrencyTotals = default!,
    string AuthorityNote = default!);

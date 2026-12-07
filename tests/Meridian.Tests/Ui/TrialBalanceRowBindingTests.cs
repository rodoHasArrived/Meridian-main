using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// The trial-balance proof binding groups projected checkpoint rows by identity. These tests hold it
/// to the pairwise rule it replaced: a summary row binds only to the single projected row with the
/// same identity, balance, totals and entry count, and only when that row has ledger lines.
/// </summary>
public sealed class TrialBalanceRowBindingTests
{
    private static readonly LedgerAmountScopeDto Scope = new("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid());
    private const string PopulationHash = "0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public void BindRows_MatchesThePairwiseRule_ForUniqueAmbiguousMismatchedAndEmptyRows()
    {
        var random = new Random(11);
        var projected = new List<LedgerPeriodTrialBalanceLineDto>();
        for (var index = 0; index < 300; index++)
            projected.Add(Row(random, index));
        // Two indistinguishable projected rows make that identity ambiguous.
        projected.Add(projected[5] with { });
        // A second row with the same identity but different totals is not ambiguous by itself.
        projected.Add(projected[9] with { Balance = projected[9].Balance + 1m });
        // A projected row with no ledger lines never binds.
        projected[16] = projected[16] with { LedgerEntryIds = [] };

        var summary = projected.Take(300)
            .Select((row, index) => index % 7 == 3 ? row with { DebitTotal = row.DebitTotal + 0.01m } : row with { })
            .Append(Row(random, 999))
            .ToArray();

        var bound = TrialBalanceAmountProvenanceService.BindRows(summary, projected, Scope, "USD", 42, PopulationHash);

        bound.Should().HaveCount(summary.Length);
        for (var index = 0; index < summary.Length; index++)
        {
            var expected = PairwiseReference(summary[index], projected, 42);
            bound[index].Should().BeEquivalentTo(expected, options => options.WithStrictOrdering(), $"row {index}");
        }

        bound[5].BalanceProofSubjectId.Should().BeNull("an ambiguous identity must not bind");
        bound[9].BalanceProofSubjectId.Should().NotBeNull();
        bound[16].BalanceProofSubjectId.Should().BeNull("a row without ledger lines must not bind");
        bound[3].BalanceProofSubjectId.Should().BeNull("a total mismatch must not bind");
        bound[^1].BalanceProofSubjectId.Should().BeNull("a row absent from the population must not bind");
        bound.Count(row => row.BalanceProofSubjectId is not null).Should().BeGreaterThan(200);
    }

    private static LedgerPeriodTrialBalanceLineDto PairwiseReference(
        LedgerPeriodTrialBalanceLineDto row, IReadOnlyList<LedgerPeriodTrialBalanceLineDto> projected, long sequence)
    {
        var candidates = projected.Where(candidate =>
            TrialBalanceAmountProvenanceService.RowIdentity(candidate) == TrialBalanceAmountProvenanceService.RowIdentity(row)
            && candidate.Balance == row.Balance && candidate.DebitTotal == row.DebitTotal
            && candidate.CreditTotal == row.CreditTotal && candidate.EntryCount == row.EntryCount).ToArray();
        return candidates.Length != 1 || candidates[0].LedgerEntryIds.Count == 0 ? row : row with
        {
            BalanceProofSubjectId = $"trial-balance:{sequence.ToString(CultureInfo.InvariantCulture)}:{TrialBalanceAmountProvenanceService.RowIdentity(row)}:{PopulationHash}",
            BalanceProofScope = Scope,
            BalanceProofCurrency = "USD",
            JournalEntryIds = candidates[0].JournalEntryIds,
            LedgerEntryIds = candidates[0].LedgerEntryIds
        };
    }

    private static LedgerPeriodTrialBalanceLineDto Row(Random random, int index)
    {
        var debit = random.Next(1, 100_000) / 100m;
        var credit = random.Next(1, 100_000) / 100m;
        return new LedgerPeriodTrialBalanceLineDto(
            index % 4 == 0 ? "Assets:Cash" : $"Assets:Securities:SYM{index:D3}",
            "Asset",
            index % 4 == 0 ? null : $"SYM{index:D3}",
            index % 3 == 0 ? $"FA{index}" : null,
            debit,
            credit,
            debit - credit,
            random.Next(1, 20),
            Dimensions: index % 5 == 0 ? new LedgerDimensionSetDto(StrategyId: "alpha") : null)
        {
            SecurityId = index % 6 == 1 ? new Guid(index, 0, 0, new byte[8]) : null,
            JournalEntryIds = [Guid.NewGuid()],
            LedgerEntryIds = [Guid.NewGuid(), Guid.NewGuid()]
        };
    }
}

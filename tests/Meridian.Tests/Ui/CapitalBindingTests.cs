using System.Collections;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class CapitalBindingTests
{
    [Fact]
    public void SharedJournalsPreserveCounterpartsAndPopulationOrderWithoutWideningOpeningOrClosing()
    {
        // The first counterpart precedes its investor. Journal 1 has two A lines and
        // also supports B. The lower-case account participates only in the opening.
        var lines = new[]
        {
            Line(9, 10, "A", true), Line(9, 11, "a", true),
            Line(1, 12, null), Line(2, 13, "A"), Line(3, 14, "B"),
            Line(1, 15, "A"), Line(1, 16, "B"), Line(1, 17, "A"), Line(2, 18, null)
        };
        var result = Bind(lines,
        [
            Row("A", "Opening"), Row("A", "Contributions", 12.34567890123456789m),
            Row("A", "Allocated fees"), Row("B", "Contributions"), Row("A", "Closing"),
            Row("a", "Contributions"), Row("A", "Distributions")
        ]);

        result.Should().HaveCount(6);
        result[0].LedgerEntryIds.Should().Equal(Id(10));
        result[1].Amount.Should().Be(12.34567890123456789m);
        result[1].JournalEntryIds.Should().Equal(Id(1), Id(2));
        result[1].LedgerEntryIds.Should().Equal(Id(12), Id(13), Id(15), Id(16), Id(17), Id(18));
        result[2].Amount.Should().Be(0m);
        result[2].LedgerEntryIds.Should().Equal(result[1].LedgerEntryIds);
        result[2].LedgerEntryIds.Should().NotBeSameAs(result[1].LedgerEntryIds);
        result[3].LedgerEntryIds.Should().Equal(Id(12), Id(14), Id(15), Id(16), Id(17));
        result[4].LedgerEntryIds.Should().Equal(Id(10), Id(13), Id(15), Id(17));
        result[5].LedgerEntryIds.Should().Equal(result[1].LedgerEntryIds);
    }

    [Fact]
    public void LargeStatementDoesNotRescanEveryLinePerInvestor()
    {
        var investors = Enumerable.Range(1, 500).ToArray();
        var lines = new CountingLines(investors.SelectMany(i => new[]
        {
            Line(i, 2 * i, null), Line(i, 2 * i + 1, $"account-{i}")
        }).ToArray());
        var result = Bind(lines, investors.Select(i => Row($"account-{i}", "Contributions", i)).ToArray());

        result.Should().HaveCount(investors.Length);
        foreach (var i in investors)
            result[i - 1].LedgerEntryIds.Should().Equal(Id(2 * i), Id(2 * i + 1));
        lines.Reads.Should().BeLessThan(20 * lines.Count, "fixed statement-wide passes and matched lines suffice");
    }

    private static ReportLedgerAmountBindingDto[] Bind(
        IReadOnlyList<LedgerStatementControlLineMapping> lines, IReadOnlyList<LedgerStatementControlRow> rows)
    {
        var start = DateTimeOffset.UnixEpoch;
        var scope = new LedgerAmountScopeDto("tenant", "company", "fund", Id(100), Id(101));
        var request = new LedgerReportPackRequest("test", "fund", scope.PeriodId.ToString("D"),
            start, start.AddDays(1), start.AddDays(1), "USD", "fixture", start.AddDays(1));
        var snapshot = new ReportingLedgerPopulationSnapshot(scope, request, [], []);
        var pack = snapshot.Replay() with
        {
            StatementControl = new(new(LedgerStatementControlDefinition.CurrentVersion, AccountingBasisKindDto.Gaap),
                "USD", rows, lines)
        };
        return ReportAmountBindingBuilder.Build(snapshot, pack)
            .Where(amount => amount.Label.StartsWith("Partners' Capital /", StringComparison.Ordinal)).ToArray();
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);

    private static LedgerStatementControlRow Row(string key, string measure, decimal amount = 0m)
        => new("Partners' Capital", key, key, measure, amount);

    private static LedgerStatementControlLineMapping Line(int journal, int line, string? capital, bool opening = false)
        => new(Id(journal), Id(line), capital ?? "cash", null, opening, false, 0m, 0m, null, null)
        {
            CapitalAccountRowKey = capital
        };

    private sealed class CountingLines(LedgerStatementControlLineMapping[] lines) : IReadOnlyList<LedgerStatementControlLineMapping>
    {
        public int Reads { get; private set; }
        public int Count => lines.Length;
        public LedgerStatementControlLineMapping this[int index]
        {
            get
            {
                Reads++;
                return lines[index];
            }
        }

        public IEnumerator<LedgerStatementControlLineMapping> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
                yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

using FluentAssertions;
using Meridian.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Pins the report pack's per-row line provenance to its definition, computed here independently
/// from the public ledger API: a row's support is every line up to the as-of date on an account at or
/// below the row's chart path that passes the financial-account and line-dimension scope (and, for
/// the income statement, belongs to a period journal), ordered by timestamp then line identifier.
/// The builder shares that work between rows; these tests guard that sharing never changes a row.
/// </summary>
public sealed class LedgerReportPackLineProvenanceTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 14, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, false)]
    [InlineData("FA1", false)]
    [InlineData(" fa2 ", false)]
    [InlineData(null, true)]
    public void EveryRow_MatchesItsIndependentlyComputedSupport(string? financialAccountId, bool scopeToStrategy)
    {
        var (ledger, someEntryId) = BuildBook();
        var periodStart = Start.AddHours(2);
        var asOf = Start.AddHours(6);
        var request = new LedgerReportPackRequest("pack", "fund", "2026-03", periodStart, asOf, asOf, "USD", "tester",
            Start.AddDays(30),
            reconciliationEvidenceLinks: ["recon:run-1", "approval:A", "recon:run-1"],
            approvalEvidenceLinks: ["RECON:RUN-1", $"LEDGER-ENTRY:{someEntryId.ToString("D").ToUpperInvariant()}"],
            lineDimensions: scopeToStrategy ? new LedgerLineDimensionSet(StrategyId: "alpha") : null);

        var pack = LedgerReportPackBuilder.Build(ledger, request, financialAccountId: financialAccountId);

        pack.LineProvenance.Should().NotBeEmpty();
        pack.LineProvenance.Should().Contain(row => row.LedgerEntryIds.Count > 1);
        var requestLinks = request.ReconciliationEvidenceLinks.Concat(request.ApprovalEvidenceLinks)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var (artifact, rows) in new[]
        {
            ("trial-balance.csv", pack.Statements.TrialBalanceRows),
            ("income-statement.csv", pack.Statements.PeriodIncome?.Rows ?? pack.Statements.IncomeStatementRows),
            ("balance-sheet.csv", pack.Statements.BalanceSheetRows),
        })
        {
            foreach (var row in rows)
            {
                var expected = ExpectedSupport(ledger, row, asOf, financialAccountId, request.LineDimensions,
                    incomeAfter: artifact == "income-statement.csv" && pack.Statements.PeriodIncome is not null ? periodStart : null);
                var actual = pack.LineProvenance.Single(item => item.ArtifactName == artifact && item.RowKey == row.Path);
                actual.Value.Should().Be(row.AggregateBalance);
                actual.LedgerEntryIds.Should().Equal(expected.Select(static entry => entry.EntryId), $"{artifact} {row.Path}");
                actual.LedgerJournalEntryIds.Should().Equal(expected.Select(static entry => entry.JournalEntryId).Distinct());
                actual.EvidenceLinks.Should().Equal(requestLinks
                    .Concat(expected.Select(static entry => $"ledger-entry:{entry.EntryId:D}"))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void LineProvenanceCsv_JoinsIdentifiersAndEscapesOnlyCellsThatNeedIt()
    {
        var (ledger, _) = BuildBook();
        var asOf = Start.AddHours(6);
        var plain = Build(ledger, asOf, ["recon:run-1"]);
        var comma = Build(ledger, asOf, ["approval:A,B"]);
        var formula = Build(ledger, asOf, ["=HYPERLINK(1)"]);

        foreach (var pack in new[] { plain, comma, formula })
        {
            var lines = Csv(pack).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            var ordered = pack.LineProvenance.OrderBy(static row => row.ArtifactName, StringComparer.Ordinal)
                .ThenBy(static row => row.RowKey, StringComparer.Ordinal).ToArray();
            lines.Should().HaveCount(ordered.Length + 1);
            for (var index = 0; index < ordered.Length; index++)
            {
                var row = ordered[index];
                var journals = string.Join('|', row.LedgerJournalEntryIds.Select(static id => id.ToString("D")));
                var entries = string.Join('|', row.LedgerEntryIds.Select(static id => id.ToString("D")));
                var links = string.Join('|', row.EvidenceLinks);
                var expectedLinks = pack == comma ? $"\"{links}\"" : pack == formula ? $"'{links}" : links;
                lines[index + 1].Should().EndWith($",{journals},{entries},{expectedLinks}");
            }
        }
    }

    [Fact]
    public void Build_IsDeterministicForTheSameBook()
    {
        var (ledger, _) = BuildBook();
        var asOf = Start.AddHours(6);

        var first = Build(ledger, asOf, ["recon:run-1"]);
        var second = Build(ledger, asOf, ["recon:run-1"]);

        second.Artifacts.Select(static artifact => artifact.ChecksumSha256)
            .Should().Equal(first.Artifacts.Select(static artifact => artifact.ChecksumSha256));
        second.Signature.Should().Be(first.Signature);
    }

    private static LedgerFinancialReportPack Build(Meridian.Ledger.Ledger ledger, DateTimeOffset asOf, string[] links)
        => LedgerReportPackBuilder.Build(ledger, new LedgerReportPackRequest("pack", "fund", "2026-03", Start.AddHours(2),
            asOf, asOf, "USD", "tester", Start.AddDays(30), reconciliationEvidenceLinks: links));

    private static string Csv(LedgerFinancialReportPack pack)
        => pack.Artifacts.Single(static artifact => artifact.Name == "line-provenance.csv").Content;

    private static LedgerEntry[] ExpectedSupport(
        Meridian.Ledger.Ledger ledger,
        LedgerChartBalance row,
        DateTimeOffset asOf,
        string? financialAccountId,
        LedgerLineDimensionSet? dimensions,
        DateTimeOffset? incomeAfter)
    {
        var journalTimes = ledger.Journal.ToDictionary(static entry => entry.JournalEntryId, static entry => entry.Timestamp);
        return ledger.Accounts
            .Where(account => account.AccountType == row.Account.AccountType)
            .Where(account =>
            {
                var path = string.Join(':', account.Name.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                return string.Equals(path, row.Path, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(row.Path + ":", StringComparison.OrdinalIgnoreCase);
            })
            .SelectMany(account => ledger.GetEntries(account, null, asOf))
            .Where(entry => incomeAfter is null || journalTimes[entry.JournalEntryId] > incomeAfter)
            .Where(entry => string.IsNullOrWhiteSpace(financialAccountId)
                || string.Equals(entry.Account.FinancialAccountId, financialAccountId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(entry => dimensions is null || entry.Dimensions?.StrategyId == dimensions.StrategyId)
            .OrderBy(static entry => entry.Timestamp)
            .ThenBy(static entry => entry.EntryId)
            .ToArray();
    }

    /// <summary>
    /// A deterministic book with nested chart paths (several securities and realized-gain accounts
    /// under shared parents), two financial accounts, two strategies and journals that share a
    /// timestamp, so ordering falls through to the line identifier.
    /// </summary>
    private static (Meridian.Ledger.Ledger Ledger, Guid SomeEntryId) BuildBook()
    {
        var random = new Random(7);
        var ledger = new Meridian.Ledger.Ledger();
        var cash = new[] { new LedgerAccount("Assets:Cash", LedgerAccountType.Asset, null, "FA1"),
            new LedgerAccount("Assets:Cash", LedgerAccountType.Asset, null, "FA2") };
        var capital = new LedgerAccount("Equity:Capital:Investor", LedgerAccountType.Equity);
        var commission = new LedgerAccount("Expenses:Commission", LedgerAccountType.Expense);
        var strategies = new LedgerLineDimensionSet?[] { null, new(StrategyId: "alpha"), new(StrategyId: "beta") };
        Post(Start.AddDays(-5), "subscription", (cash[0], 500_000m, 0m, null), (capital, 0m, 500_000m, null));
        Post(Start.AddDays(-5), "subscription", (cash[1], 500_000m, 0m, null), (capital, 0m, 500_000m, null));
        for (var index = 0; index < 240; index++)
        {
            var symbol = random.Next(12);
            var account = symbol % 2;
            var security = new LedgerAccount($"Assets:Securities:SYM{symbol:D2}", LedgerAccountType.Asset, $"SYM{symbol:D2}", $"FA{account + 1}");
            var gain = new LedgerAccount($"Revenue:Trading:Realized:SYM{symbol:D2}", LedgerAccountType.Revenue, $"SYM{symbol:D2}", $"FA{account + 1}");
            var amount = 1_000m + random.Next(9_000);
            var when = Start.AddMinutes(index / 3 * 5);
            var dimensions = strategies[random.Next(strategies.Length)];
            if (random.Next(2) == 0)
            {
                Post(when, "buy", (security, amount, 0m, dimensions), (cash[account], 0m, amount, dimensions));
            }
            else
            {
                var realized = Math.Round(amount * 0.02m, 2);
                Post(when, "sell", (cash[account], amount + realized, 0m, dimensions), (security, 0m, amount, dimensions),
                    (gain, 0m, realized, dimensions));
            }

            Post(when, "commission", (commission, 1.25m, 0m, dimensions), (cash[account], 0m, 1.25m, dimensions));
        }

        return (ledger, ledger.Journal[ledger.Journal.Count / 2].Lines[0].EntryId);

        void Post(DateTimeOffset when, string description,
            params (LedgerAccount Account, decimal Debit, decimal Credit, LedgerLineDimensionSet? Dimensions)[] lines)
        {
            var journalId = NextGuid();
            ledger.Post(new JournalEntry(journalId, when, description, lines
                .Select(line => new LedgerEntry(NextGuid(), journalId, when, line.Account, line.Debit, line.Credit, description, line.Dimensions))
                .ToArray()));
        }

        Guid NextGuid()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }
    }
}

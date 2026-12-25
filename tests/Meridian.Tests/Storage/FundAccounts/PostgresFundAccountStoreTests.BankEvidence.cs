using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    /// <summary>
    /// A bounded evidence read must decide every question exactly as the account's whole history does: through
    /// corrections that move a line out of the window, feeds that a statement covers, competing batches, mixed
    /// currencies and statements without lines.
    /// </summary>
    [FundAccountDatabaseFact]
    public async Task BankEvidence_DecidesEveryQuestionAsTheWholeHistoryDoes()
    {
        foreach (var seed in Enumerable.Range(1, 3))
            await CompareBankEvidenceAsync(seed);
    }

    private async Task CompareBankEvidenceAsync(int seed)
    {
        var store = CreateStore();
        var account = MakeAccount();
        await store.UpsertAccountAsync(account);
        await SeedBankHistoryAsync(store, account.AccountId, new Random(seed));
        var all = await store.GetBankStatementLinesAsync(account.AccountId, null, null);
        async Task<BankStatementEvidence> Read(BankStatementEvidenceScope scope)
            => await store.GetBankStatementEvidenceAsync(account.AccountId, scope);

        var latest = await Read(new BankStatementEvidenceScope.Latest());
        latest.RetainedLineCount.Should().Be(all.Count);
        latest.Lines.Count.Should().BeLessThan(all.Count);
        BankStatementClosingBalanceAuthority.LatestStatementDate(latest.Lines).Should().Be(BankStatementClosingBalanceAuthority.LatestStatementDate(all));
        foreach (var currency in new[] { "USD", "eur", "GBP" })
        {
            BankStatementClosingBalanceAuthority.SelectLatestLine(latest.Lines, currency).Should().Be(BankStatementClosingBalanceAuthority.SelectLatestLine(all, currency));
            BankStatementClosingBalanceAuthority.SelectClosingBalance(latest.Lines, currency).Should().Be(BankStatementClosingBalanceAuthority.SelectClosingBalance(all, currency));
        }

        var (conflicts, answers) = (0, 0);
        for (var from = StatementDay.AddDays(-64); from <= StatementDay.AddDays(4); from = from.AddDays(3))
        {
            foreach (var days in new[] { 0, 9, 40 })
            {
                var through = from.AddDays(days);
                var booked = (await Read(new BankStatementEvidenceScope.Booked(from, through))).Lines;
                var expected = BankStatementClosingBalanceAuthority.SelectBookedLines(all, from, through, out var expectedConflict);
                var actual = BankStatementClosingBalanceAuthority.SelectBookedLines(booked, from, through, out var conflict);
                actual.Should().BeEquivalentTo(expected, "booked {0} to {1}", from, through);
                conflict.Should().BeEquivalentTo(expectedConflict);
                (conflicts, answers) = expected is null ? (conflicts + 1, answers) : (conflicts, answers + 1);

                // The cash-flow view: what was known at the date, by value date, with the close as its fallback.
                var asOf = from.AddDays(days / 2);
                BankStatementLineDto[] Known(IEnumerable<BankStatementLineDto> lines) => lines
                    .Where(line => (line.IsTransactionFeed == true ? line.ValueDate : line.StatementDate) <= asOf).ToArray();
                var valued = Known((await Read(new BankStatementEvidenceScope.Valued(from, through, asOf))).Lines);
                IEnumerable<BankStatementLineDto>? Movements(BankStatementLineDto[] lines) => BankStatementClosingBalanceAuthority
                    .SelectAuthoritativeLines(lines, "USD", from, through)?.Where(line => line.ValueDate >= from && line.ValueDate <= through);
                Movements(valued).Should().BeEquivalentTo(Movements(Known(all)), "valued {0} to {1}", from, through);
                BankStatementClosingBalanceAuthority.SelectClosingBalance(valued, "USD", asOf)
                    .Should().Be(BankStatementClosingBalanceAuthority.SelectClosingBalance(Known(all), "USD", asOf));
            }

            foreach (var observedOn in new DateOnly?[] { null, from, from.AddDays(-7) })
            {
                var owner = account with { BaseCurrency = from.Day % 2 == 0 ? "USD" : "eur" };
                var snapshot = observedOn is { } date
                    ? new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, null, date, "USD", 10m, null, null, null, "PlaidCurrentDepositV1", DateTimeOffset.UnixEpoch, null)
                    : null;
                var review = (await Read(new BankStatementEvidenceScope.Review(observedOn, from, owner.BaseCurrency))).Lines;
                BankBalanceEvidence.Build(owner, snapshot, review, from).Should().Be(BankBalanceEvidence.Build(owner, snapshot, all, from));
            }
        }
        conflicts.Should().BePositive();
        answers.Should().BePositive();
    }

    [FundAccountDatabaseFact]
    public async Task BankEvidence_OfAnAccountWithoutLines_IsEmptyAndCountsNone()
    {
        var store = CreateStore();
        var account = MakeAccount();
        await store.UpsertAccountAsync(account);

        var latest = await store.GetBankStatementEvidenceAsync(account.AccountId, new BankStatementEvidenceScope.Latest());

        latest.Lines.Should().BeEmpty();
        latest.RetainedLineCount.Should().Be(0);
    }

    private static async Task SeedBankHistoryAsync(PostgresFundAccountStore store, Guid accountId, Random random)
    {
        for (var i = 0; i < 40; i++)
        {
            var feed = random.Next(3) == 0;
            // Some header dates repeat, so revisions replace one another and equal revisions compete.
            var date = StatementDay.AddDays(-random.Next(0, 60));
            var revision = feed ? 1 : random.Next(1, 4);
            var count = random.Next(0, 6);
            var batch = new BankStatementBatchDto(Guid.NewGuid(), accountId, date, "Bank", count, DateTimeOffset.UtcNow,
                "store-tests", revision, feed);
            var lines = Enumerable.Range(1, count).Select(n =>
            {
                var booked = date.AddDays(-random.Next(-2, 12));
                return new BankStatementLineDto(Guid.NewGuid(), batch.BatchId, accountId, booked, booked.AddDays(random.Next(-3, 4)),
                    random.Next(-10_000, 10_000) / 100m, random.Next(4) == 0 ? "EUR" : "USD", "transaction", $"movement {n}", $"R{i}-{n}",
                    feed ? null : 1_000m + n, n, revision, date, feed ? true : null);
            }).ToArray();
            await store.InsertBankStatementBatchAsync(batch, lines);
        }
    }
}

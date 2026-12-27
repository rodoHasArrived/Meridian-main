using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Storage;

/// <summary>
/// The account total an automated fill checks before it posts. The database total must equal the total of the
/// account's whole journal history, which stores without the capability still read.
/// </summary>
public sealed class LedgerAccountActivityTests
{
    private const string Tenant = "tenant-alpha";
    private static readonly DateTimeOffset Noon = new(2026, 5, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Noon.UtcDateTime);
    private static readonly LedgerAccount Cash = LedgerAccounts.CashFor("Account-1");

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task DatabaseTotal_EqualsTheTotalOfTheFullHistoryForEveryAccountAndCutoff()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (bookId, periodId) = await CreateBookAsync(database);
        var random = new Random(20261225);
        LedgerAccount[] accounts =
        [
            Cash,
            LedgerAccounts.CashFor("ACCOUNT-1"),
            LedgerAccounts.CashFor("account-2"),
            new("Cash", LedgerAccountType.Asset),
            new("Cash", LedgerAccountType.Liability, null, "account-1"),
            new("Cash at bank", LedgerAccountType.Asset, null, "account-1")
        ];
        for (var i = 0; i < 60; i++)
        {
            // Accounting date and posting time move independently, on both sides of the cut-offs below.
            await AppendAsync(database, bookId, periodId, accounts[i % accounts.Length], random.Next(-1_000_000, 1_000_000) / 100m + 0.005m,
                Noon.AddHours(random.Next(-60, 60)), random.Next(4) == 0 ? null : Today.AddDays(random.Next(-3, 4)));
        }
        var store = database.JournalStore;
        var history = HistoryOnly(store);

        foreach (var account in accounts)
        {
            foreach (var hours in new[] { -30, 0, 30, 400 })
            {
                var occurred = Noon.AddHours(hours);
                var effective = DateOnly.FromDateTime(occurred.UtcDateTime);
                (await store.ReadAccountActivityAsync(bookId, account, "USD", effective, occurred)).Should().Be(
                    await history.ReadAccountActivityAsync(bookId, account, "USD", effective, occurred), "{0} at {1}", account, occurred);
            }
        }
        var all = await store.ReadAccountActivityAsync(bookId, Cash, "USD", new(2026, 5, 31), Noon.AddYears(1));
        all.LineCount.Should().Be(20, "a financial account's spelling does not split its cash, and other accounts never join it");
        all.UnprovenCurrencyLineCount.Should().Be(0);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task UnprovenCurrency_IsCountedAndNeverPassesAsABalance()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (bookId, periodId) = await CreateBookAsync(database);
        await AppendAsync(database, bookId, periodId, Cash, 100m, Noon, Today);
        await AppendAsync(database, bookId, periodId, Cash, 50m, Noon, Today, static _ => null);
        await AppendAsync(database, bookId, periodId, Cash, 25m, Noon, Today,
            static amount => new LedgerEntryCurrency("EUR", "USD", Math.Max(amount, 0m) / 1.25m, Math.Max(-amount, 0m) / 1.25m, 1.25m));

        var activity = await database.JournalStore.ReadAccountActivityAsync(bookId, Cash, "USD", Today, Noon);

        activity.Should().Be(new LedgerAccountActivity(3, 2, 175m));
        activity.Should().Be(await HistoryOnly(database.JournalStore).ReadAccountActivityAsync(bookId, Cash, "USD", Today, Noon));
        (await database.JournalStore.ReadAccountActivityAsync(bookId, Cash, "EUR", Today, Noon)).UnprovenCurrencyLineCount.Should().Be(3);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task AnotherBookOrTenant_SeesNoActivityRatherThanAZeroBalance()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (bookId, periodId) = await CreateBookAsync(database);
        await AppendAsync(database, bookId, periodId, Cash, 100m, Noon, Today);
        Task<LedgerAccountActivity> ReadAs(string? tenant, Guid book)
        {
            var accessor = Substitute.For<IFundScopeTenantAccessor>();
            accessor.ResolveCallerTenant().Returns(tenant);
            return new PostgresLedgerJournalStore(database.Options, accessor, TenantScopeEnforcementOptions.FailClosed)
                .ReadAccountActivityAsync(book, Cash, "USD", Today, Noon);
        }

        (await ReadAs(Tenant, bookId)).Should().Be(new LedgerAccountActivity(1, 0, 100m));
        (await ReadAs(Tenant, Guid.NewGuid())).LineCount.Should().Be(0);
        (await ReadAs("tenant-beta", bookId)).LineCount.Should().Be(0);
        var unscoped = () => ReadAs(null, bookId);
        await unscoped.Should().ThrowAsync<TenantScopeRejectedException>();
    }

    private static ILedgerJournalStore HistoryOnly(ILedgerJournalStore store)
    {
        var history = Substitute.For<ILedgerJournalStore>();
        history.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => store.QueryAsync(call.Arg<LedgerJournalEntryQuery>(), call.Arg<CancellationToken>()));
        return history;
    }

    private static async Task<(Guid BookId, Guid PeriodId)> CreateBookAsync(LedgerPostgresTestDatabase database)
    {
        await new PostgresFundProfileTenancyRegistry(database.Options).BindAsync("fund-activity", Tenant);
        var bookId = Guid.NewGuid();
        await database.JournalStore.SaveLedgerBookAsync(new LedgerBookRecord(bookId, "fund-activity", Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Activity book", "USD", Noon, Noon));
        var period = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(Guid.NewGuid(), bookId, 2026, 5, "2026-05",
            new(2026, 5, 1), new(2026, 5, 31), "Open", Noon, null, 0), 0);
        return (bookId, period.PeriodId);
    }

    private static Task AppendAsync(LedgerPostgresTestDatabase database, Guid bookId, Guid periodId, LedgerAccount account,
        decimal amount, DateTimeOffset at, DateOnly? effectiveDate, Func<decimal, LedgerEntryCurrency?>? currency = null)
    {
        var id = Guid.NewGuid();
        currency ??= static signed => new LedgerEntryCurrency("USD", "USD", Math.Max(signed, 0m), Math.Max(-signed, 0m), 1m);
        LedgerEntry Line(LedgerAccount target, decimal signed) => new(Guid.NewGuid(), id, at, target,
            Math.Max(signed, 0m), Math.Max(-signed, 0m), "Synthetic movement", currency: currency(signed));
        return database.JournalStore.AppendAsync(new LedgerJournalEntryWrite(
            new JournalEntry(id, at, "Synthetic movement",
                [Line(account, amount), Line(new LedgerAccount("Capital", LedgerAccountType.Equity), -amount)],
                new JournalEntryMetadata(EffectiveDate: effectiveDate, IdempotencyKey: effectiveDate is null ? null : $"activity:{id:N}")),
            bookId, periodId, LedgerBookId: bookId));
    }
}

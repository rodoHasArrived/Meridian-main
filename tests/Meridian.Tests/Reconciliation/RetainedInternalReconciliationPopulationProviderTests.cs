using FluentAssertions;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.Domain;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundAccounts;
using Meridian.Storage.Ledger;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Tests.TestHelpers;
using NSubstitute;

namespace Meridian.Tests.Reconciliation;

/// <summary>
/// Verifies the retained internal-book provider that replaces the empty default across the browser
/// workstation and CLI graphs: it resolves Meridian's retained cash balance and position snapshot for a
/// fund account as of the statement period end, projects the account's posted journals into the
/// ledger-transaction population through the composed <see cref="IInternalLedgerTransactionSource"/>,
/// labels every record with the run's external account key, and fails closed to an empty book on any
/// resolution gap so the matcher never fabricates a match.
/// </summary>
public sealed class RetainedInternalReconciliationPopulationProviderTests
{
    private static readonly Guid AccountId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task ForeignBankCurrencyStillUsesExactBookOwnerAndPublicationWithoutReadingMismatchedPositions()
    {
        var fund = Guid.NewGuid();
        var entity = Guid.NewGuid();
        var bookId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var receipt = Guid.NewGuid();
        var context = Context(AccountId.ToString("D")) with
        {
            AccountingScope = new(fund.ToString("D"), bookId, periodId, new(2026, 5, 31)),
            SourceFileHash = new string('d', 64),
            ExpectedBankStatementReceiptId = receipt
        };
        var account = Account("EXT-1", "run-1") with
        {
            FundId = fund,
            EntityId = entity,
            AccountType = AccountTypeDto.Bank,
            BaseCurrency = "EUR"
        };
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>()).Returns(account);
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(bookId,
            fund.ToString("D"), fund, FundStructureNodeKindDto.Fund, "Book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        ledger.GetPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(new LedgerAccountingPeriod(periodId,
            bookId, 2026, 5, "May", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "Open", DateTimeOffset.UnixEpoch, null, 0));
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-a", "company-a"));
        var snapshots = Substitute.For<IPositionSnapshotStore>();
        var bank = Substitute.For<IBankReconciliationStore>();
        var evidence = new StatementBankActivity(AccountId, "EUR", context.SourceFileHash, receipt,
            Guid.NewGuid(), 1, context.StatementPeriodEnd, true, false, [], []);
        bank.ReadBankActivityAsync(StatementAccountScope.From(account, "tenant-a", "company-a"),
            context.SourceFileHash, context.StatementPeriodStart, context.StatementPeriodEnd, receipt, Arg.Any<CancellationToken>())
            .Returns(evidence);
        var resolutions = 0;
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, snapshots,
            ledgerStore: ledger, tenancy: tenancy, bankStoreResolver: () =>
            {
                resolutions++;
                return bank;
            });
        var resolved = await provider.GetPopulationsAsync(context);
        resolved.BankActivity.Should().BeSameAs(evidence);
        resolved.BookBaseCurrency.Should().Be("USD", "the ledger book's base currency, not the account's EUR");
        snapshots.ReceivedCalls().Should().BeEmpty();
        bank.ClearReceivedCalls();
        (await provider.GetPopulationsAsync(context with
        {
            AccountingScope = context.AccountingScope with { AccountingPeriodId = Guid.NewGuid() }
        })).BankActivity.Should().BeNull();
        bank.ReceivedCalls().Should().BeEmpty();
        resolutions.Should().Be(1, "an unauthorized book must not even resolve the bank reader");

        var unavailable = new RetainedInternalReconciliationPopulationProvider(accounts, snapshots,
            ledgerStore: ledger, tenancy: tenancy, bankStoreResolver: () => null);
        var read = () => unavailable.GetPopulationsAsync(context);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*Bank evidence*");
        (await unavailable.GetPopulationsAsync(context with { ExpectedBankStatementReceiptId = null }))
            .BankActivity.Should().BeNull();
    }

    [Fact]
    public async Task GovernedStatement_UsesExactOwnerHistoryAndNeverLegacyFallback()
    {
        var fund = Guid.NewGuid();
        var entity = Guid.NewGuid();
        var bookId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var context = Context(AccountId.ToString("D")) with
        {
            AccountingScope = new StatementAccountingScope(fund.ToString("D"), bookId, periodId, new DateOnly(2026, 5, 31))
        };
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Account("FUND-1", "run-1") with { FundId = fund, EntityId = entity });
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(bookId,
            fund.ToString("D"), fund, FundStructureNodeKindDto.Fund, "Book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        ledger.GetPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(new LedgerAccountingPeriod(periodId,
            bookId, 2026, 5, "May", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "Open", DateTimeOffset.UnixEpoch, null, 0));
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(fund.ToString("D"), Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership(fund.ToString("D"), "tenant-a", "company-a"));
        var owner = new PositionSnapshotOwnerScope("tenant-a", "company-a", fund.ToString("D"), bookId, entity.ToString("D"));
        var snapshots = Substitute.For<IPositionSnapshotStore>();
        snapshots.GetSnapshotHistoryAsync("run-1", AccountId.ToString("D"), owner,
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(Snapshot(new DateTimeOffset(2026, 5, 31, 16, 0, 0, TimeSpan.Zero),
                new PositionRecord("SPY", 12m, 500m, 0m, 0m)) with
            {
                TenantId = owner.TenantId,
                CompanyId = owner.CompanyId,
                FundProfileId = owner.FundProfileId,
                LedgerBookId = bookId,
                EntityId = owner.EntityId
            }));
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, snapshots,
            ledgerStore: ledger, tenancy: tenancy);

        var result = await provider.GetPopulationsAsync(context);

        result.Positions.Should().ContainSingle().Which.Quantity.Should().Be(12m);
        snapshots.DidNotReceive().GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AccountOwnedBook_ResolvesNamedProfileWithoutRequiringFundSpecialization()
    {
        var entity = Guid.NewGuid();
        var bookId = Guid.NewGuid();
        var periodId = Guid.NewGuid();
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Account("ACCOUNT", "run-1") with { EntityId = entity });
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(bookId,
            "named-profile", AccountId, FundStructureNodeKindDto.Account, "Account book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        ledger.GetPeriodAsync(periodId, Arg.Any<CancellationToken>()).Returns(new LedgerAccountingPeriod(periodId,
            bookId, 2026, 5, "May", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "Open", DateTimeOffset.UnixEpoch, null, 0));
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync("named-profile", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("named-profile", "tenant", "company"));
        var owner = new PositionSnapshotOwnerScope("tenant", "company", "named-profile", bookId, entity.ToString("D"));
        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync("run-1", AccountId.ToString("D"), owner,
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(Snapshot(new DateTimeOffset(2026, 5, 31, 16, 0, 0, TimeSpan.Zero),
                new PositionRecord("SPY", 10m, 500m, 0m, 0m)) with
            {
                TenantId = owner.TenantId,
                CompanyId = owner.CompanyId,
                FundProfileId = owner.FundProfileId,
                LedgerBookId = owner.LedgerBookId,
                EntityId = owner.EntityId
            }));
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, positions, ledgerStore: ledger, tenancy: tenancy);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")) with
        { AccountingScope = new StatementAccountingScope("named-profile", bookId, periodId, new DateOnly(2026, 5, 31)) });

        result.Positions.Should().ContainSingle().Which.Quantity.Should().Be(10m);
    }

    [Fact]
    public async Task GovernedStatement_MissingOwnerCannotReadUnownedSnapshot()
    {
        var fund = Guid.NewGuid();
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Account("FUND-1", "run-1") with { FundId = fund, EntityId = Guid.NewGuid() });
        var snapshots = Substitute.For<IPositionSnapshotStore>();
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, snapshots);
        var context = Context(AccountId.ToString("D")) with
        {
            AccountingScope = new StatementAccountingScope(fund.ToString("D"), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 5, 31))
        };

        var result = await provider.GetPopulationsAsync(context);

        result.Positions.Should().BeEmpty();
        snapshots.DidNotReceive().GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPopulationsAsync_ForwardsExactAccountingScopeForOwnedAccount()
    {
        var fundId = Guid.NewGuid();
        var scope = new StatementAccountingScope(fundId.ToString("D"), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 5, 31));
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Account("FUND-1", "run-1") with { FundId = fundId });
        var ledgerSource = Substitute.For<IInternalLedgerTransactionSource>();
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, ledgerTransactionSource: ledgerSource);

        await provider.GetPopulationsAsync(Context(AccountId.ToString("D")) with { AccountingScope = scope });

        await ledgerSource.Received(1).GetTransactionsAsync(
            Arg.Is<InternalLedgerTransactionQuery>(query => query.AccountingScope == scope), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPopulationsAsync_WrongFundScopeCannotReadAnyInternalPopulation()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>())
            .Returns(Account("FUND-1", "run-1") with { FundId = Guid.NewGuid() });
        var ledgerSource = Substitute.For<IInternalLedgerTransactionSource>();
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, ledgerTransactionSource: ledgerSource);
        var scope = new StatementAccountingScope(Guid.NewGuid().ToString("D"), Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 5, 31));

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")) with { AccountingScope = scope });

        result.Should().BeSameAs(InternalReconciliationPopulations.Empty);
        await accounts.DidNotReceive().GetBalanceTimelineAsync(
            Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
        await ledgerSource.DidNotReceive().GetTransactionsAsync(
            Arg.Any<InternalLedgerTransactionQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPopulationsAsync_MapsRetainedCashAndPositions()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        accounts.GetBalanceTimelineAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto> { Balance(new DateOnly(2026, 5, 31), 2500.25m) });

        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(Snapshot(
                new DateTimeOffset(2026, 5, 28, 0, 0, 0, TimeSpan.Zero),
                new PositionRecord("SPY", 10m, 500m, 0m, 0m))));

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, positions);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        var cash = result.CashBalances.Should().ContainSingle().Subject;
        cash.Account.Should().Be("EXT-1", "internal records are keyed by the run's external account");
        cash.Currency.Should().Be("USD");
        cash.Balance.Should().Be(2500.25m);

        var position = result.Positions.Should().ContainSingle().Subject;
        position.Account.Should().Be("EXT-1");
        position.SecurityId.Should().Be("SPY");
        position.Quantity.Should().Be(10m);
        position.AsOfDate.Should().Be(new DateOnly(2026, 5, 28));
        position.MarketValue.Should().BeNull("market value is left unspecified so the engine matches on quantity");

        result.LedgerTransactions.Should().BeEmpty("no ledger-transaction source is composed for this provider");
        position.AccruedInterest.Should().BeNull("an equity snapshot states no accrued interest");
    }

    [Fact]
    public async Task GetPopulationsAsync_CarriesSnapshotAccruedInterestOntoBondHolding()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        accounts.GetBalanceTimelineAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto>());
        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(Snapshot(
                new DateTimeOffset(2026, 5, 28, 0, 0, 0, TimeSpan.Zero),
                new PositionRecord("ACME4.5-2030", 100_000m, 0.9925m, 0m, 0m) { AccruedInterest = 937.50m })));

        var result = await new RetainedInternalReconciliationPopulationProvider(accounts, positions)
            .GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.Positions.Should().ContainSingle().Which.AccruedInterest.Should().Be(937.50m);
    }

    [Fact]
    public async Task GetPopulationsAsync_ProjectsLedgerTransactionsThroughComposedSource()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));

        var ledgerSource = Substitute.For<IInternalLedgerTransactionSource>();
        InternalLedgerTransactionQuery? captured = null;
        ledgerSource
            .GetTransactionsAsync(Arg.Do<InternalLedgerTransactionQuery>(query => captured = query), Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new InternalLedgerTransaction(
                    "internal-txn:EXT-1:j-1", "EXT-9", "EXT-1", "MSFT", "USD",
                    new DateOnly(2026, 5, 28), new DateOnly(2026, 5, 30), "trade", 5m, -100m, "internal:journal:j-1"),
            });

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, ledgerTransactionSource: ledgerSource);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        var transaction = result.LedgerTransactions.Should().ContainSingle().Subject;
        transaction.Account.Should().Be("EXT-1", "projected transactions are labeled with the run's external account key");
        captured.Should().NotBeNull();
        captured!.AccountLabel.Should().Be("EXT-1");
        captured.AccountAliases.Should().Contain(
            AccountId.ToString("D"), "journals stamped with the fund-account GUID must attribute to this account");
        captured.AccountAliases.Should().Contain(
            "EXT-1", "journals stamped with the external custodian key must attribute to this account");
        captured.PeriodStart.Should().Be(new DateOnly(2026, 5, 1));
        captured.PeriodEnd.Should().Be(new DateOnly(2026, 5, 31));
    }

    [Fact]
    public async Task GetPopulationsAsync_ComposedSourceFailureDoesNotLogExternalAccountIdentifier()
    {
        const string sensitiveIban = "GB82WEST12345698765432";
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        accounts.GetBalanceTimelineAsync(
                Arg.Any<Guid>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto>());

        var ledgerSource = Substitute.For<IInternalLedgerTransactionSource>();
        ledgerSource
            .GetTransactionsAsync(Arg.Any<InternalLedgerTransactionQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<InternalLedgerTransaction>>(
                new InvalidOperationException($"Provider account {sensitiveIban} is unavailable.")));
        var logger = new RecordingLogger<RetainedInternalReconciliationPopulationProvider>();
        var provider = new RetainedInternalReconciliationPopulationProvider(
            accounts,
            logger: logger,
            ledgerTransactionSource: ledgerSource);

        var result = await provider.GetPopulationsAsync(
            new InternalReconciliationPopulationContext(
                AccountId.ToString("D"),
                sensitiveIban,
                new DateOnly(2026, 5, 1),
                new DateOnly(2026, 5, 31),
                "USD"));

        result.Should().BeSameAs(InternalReconciliationPopulations.Empty);
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(sensitiveIban);
        entry.Exception.Should().BeNull();
    }

    [Fact]
    public async Task GetPopulationsAsync_ResolvesCashAsOfPeriodEnd()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        accounts.GetBalanceTimelineAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto>
            {
                Balance(new DateOnly(2026, 5, 31), 2500.25m),
                Balance(new DateOnly(2026, 6, 30), 9999.99m),
            });

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        var cash = result.CashBalances.Should().ContainSingle().Subject;
        cash.Balance.Should().Be(
            2500.25m,
            "the balance at or before the statement period end is used, never one recorded after the period closes");
    }

    [Theory]
    [InlineData(30, 31)]
    [InlineData(24, 25)]
    [InlineData(31, 31)]
    public async Task GetPopulationsAsync_NewerReadTheBankDatedEarlier_IsThePeriodEndBalance(int firstRead, int secondRead)
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        var newer = Balance(new DateOnly(2026, 5, secondRead), 80m);
        accounts.GetBalanceTimelineAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto>
            {
                Balance(new DateOnly(2026, 5, firstRead), 100m),
                newer with
                {
                    RecordedAt = newer.RecordedAt.AddDays(1),
                    ProviderBalanceAt = new DateTimeOffset(2026, 5, firstRead - 1, 21, 0, 0, TimeSpan.Zero)
                }
            });

        var result = await new RetainedInternalReconciliationPopulationProvider(accounts)
            .GetPopulationsAsync(Context(AccountId.ToString("D")));

        var cash = result.CashBalances.Should().ContainSingle().Subject;
        (cash.Balance, cash.AsOfDate).Should().Be((80m, new DateOnly(2026, 5, secondRead)));
    }

    [Fact]
    public async Task GetPopulationsAsync_ReturnsLatestBalancePerCurrency()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));
        accounts.GetBalanceTimelineAsync(Arg.Any<Guid>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(new List<AccountBalanceSnapshotDto>
            {
                Balance(new DateOnly(2026, 5, 20), 100m, "USD"),
                Balance(new DateOnly(2026, 5, 31), 2500.25m, "USD"),
                Balance(new DateOnly(2026, 5, 31), 900m, "EUR"),
            });

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.CashBalances.Should().HaveCount(2, "each retained currency keeps its own period-end balance");
        result.CashBalances.Should().ContainSingle(cash => cash.Currency == "USD" && cash.Balance == 2500.25m);
        result.CashBalances.Should().ContainSingle(cash => cash.Currency == "EUR" && cash.Balance == 900m);
    }

    [Fact]
    public async Task GetPopulationsAsync_SnapshotAfterPeriodEnd_ExcludesPositions()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));

        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(Snapshot(
                new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero),
                new PositionRecord("SPY", 10m, 500m, 0m, 0m))));

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, positions);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.Positions.Should().BeEmpty(
            "a snapshot captured after the statement period end fails closed rather than reconciling against a later book state");
    }

    [Fact]
    public async Task GetPopulationsAsync_SelectsLatestSnapshotAtOrBeforePeriodEnd()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));

        // Both a period-end (31 May) snapshot and a later (15 June) snapshot are retained for a 31 May
        // run. The period-appropriate 31 May book must be used, not discarded because a newer one exists.
        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(
                Snapshot(new DateTimeOffset(2026, 5, 31, 0, 0, 0, TimeSpan.Zero), new PositionRecord("SPY", 10m, 500m, 0m, 0m)),
                Snapshot(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero), new PositionRecord("QQQ", 99m, 900m, 0m, 0m))));

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, positions);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        var position = result.Positions.Should().ContainSingle().Subject;
        position.SecurityId.Should().Be("SPY", "the 31 May snapshot is the latest at or before the period end");
        position.AsOfDate.Should().Be(new DateOnly(2026, 5, 31));
    }

    [Fact]
    public async Task GetPopulationsAsync_ConflictingLatestInPeriodSnapshots_FailsClosedToEmpty()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Account("FUND-1", "run-1"));

        var positions = Substitute.For<IPositionSnapshotStore>();
        positions.GetSnapshotHistoryAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => AsyncStream(
                Snapshot(new DateTimeOffset(2026, 5, 31, 0, 0, 0, TimeSpan.Zero), new PositionRecord("SPY", 10m, 500m, 0m, 0m)),
                Snapshot(new DateTimeOffset(2026, 5, 31, 0, 0, 0, TimeSpan.Zero), new PositionRecord("QQQ", 99m, 900m, 0m, 0m))));

        var provider = new RetainedInternalReconciliationPopulationProvider(accounts, positions);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.Should().BeSameAs(
            InternalReconciliationPopulations.Empty,
            "conflicting snapshots at the latest in-period timestamp must not select a file-order-dependent internal book");
    }

    [Fact]
    public async Task GetPopulationsAsync_NonGuidFundAccount_FailsClosedToEmpty()
    {
        var provider = new RetainedInternalReconciliationPopulationProvider(Substitute.For<IAccountQueryService>());

        var result = await provider.GetPopulationsAsync(Context("FUND-LABEL"));

        result.Should().BeSameAs(InternalReconciliationPopulations.Empty);
    }

    [Fact]
    public async Task GetPopulationsAsync_InactiveAccount_ReturnsEmptyBook()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Account("FUND-1", "run-1") with { IsActive = false });
        var provider = new RetainedInternalReconciliationPopulationProvider(accounts);

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.Positions.Should().BeEmpty();
        result.CashBalances.Should().BeEmpty();
    }

    [Fact]
    public async Task GetPopulationsAsync_WithoutSources_FailsClosedToEmpty()
    {
        var provider = new RetainedInternalReconciliationPopulationProvider();

        var result = await provider.GetPopulationsAsync(Context(AccountId.ToString("D")));

        result.Should().BeSameAs(InternalReconciliationPopulations.Empty);
    }

    private static InternalReconciliationPopulationContext Context(string fundAccountId) =>
        new(fundAccountId, "EXT-1", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), "USD");

    private static AccountBalanceSnapshotDto Balance(DateOnly asOf, decimal cash, string currency = "USD") => new(
        Guid.NewGuid(), AccountId, null, asOf, currency, cash,
        null, null, null, "internal", DateTimeOffset.UnixEpoch, null);

    private static AccountSummaryDto Account(string code, string runId) => new(
        AccountId,
        AccountTypeDto.Brokerage,
        EntityId: null,
        FundId: null,
        SleeveId: null,
        VehicleId: null,
        AccountCode: code,
        DisplayName: "Fund One",
        BaseCurrency: "USD",
        Institution: null,
        IsActive: true,
        EffectiveFrom: DateTimeOffset.UnixEpoch,
        EffectiveTo: null,
        PortfolioId: null,
        LedgerReference: null,
        StrategyId: null,
        RunId: runId);

    private static AccountSnapshotRecord Snapshot(DateTimeOffset asOf, params PositionRecord[] positions) => new(
        "run-1", AccountId.ToString("D"), "Fund One", "Brokerage", 2500.25m, 0m, 0m, 0m, positions, asOf);

    private static async IAsyncEnumerable<AccountSnapshotRecord> AsyncStream(params AccountSnapshotRecord[] records)
    {
        foreach (var record in records)
        {
            yield return record;
        }

        await Task.CompletedTask;
    }
}

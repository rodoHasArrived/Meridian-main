using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

/// <summary>
/// Behavioral contract shared by <see cref="InMemoryFundAccountService"/> and
/// PostgresFundAccountService. The failure mode under guard: the in-memory and SQL
/// fund-account persistence paths drifting apart on money round-trips, ingestion
/// idempotency, account status policy, reconciliation, and readiness semantics — the
/// in-memory twin is heavily tested while production runs on SQL, so any divergence
/// ships silently. Test bodies live here as *_Core methods; each implementation
/// subclass exposes them through one-line facts so the Postgres lane keeps its
/// discovery-time Docker skip.
/// </summary>
public abstract partial class FundAccountServiceContractTests
{
    protected abstract IFundAccountService CreateService();

    // Postgres timestamptz stores microseconds and normalizes offsets, so
    // round-tripped timestamps are compared with a small tolerance.
    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromMilliseconds(2);

    // ── Account CRUD ──────────────────────────────────────────────────────────

    protected async Task CreateAccountAsync_NewAccount_ReturnsActiveSummaryAndIsReadable_Core()
    {
        var service = CreateService();
        var details = new CustodianAccountDetailsDto(
            SubAccountNumber: "SUB-001", DtcParticipantCode: "0352", CrestMemberCode: null,
            EuroclearAccountNumber: null, ClearstreamAccountNumber: null,
            PrimebrokerGiveupCode: null, SafekeepingLocation: "DTC", ServiceAgreementReference: "AGR-2026");
        var request = MakeCustodyRequest(institution: "JPM", ledgerReference: "LED-1", details: details);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var created = await service.CreateAccountAsync(request, cts.Token);

        created.IsActive.Should().BeTrue();
        created.EffectiveTo.Should().BeNull();
        created.AccountType.Should().Be(AccountTypeDto.Custody);
        created.AccountCode.Should().Be(request.AccountCode);
        created.DisplayName.Should().Be(request.DisplayName);
        created.BaseCurrency.Should().Be("USD");
        created.Institution.Should().Be("JPM");
        created.LedgerReference.Should().Be("LED-1");
        created.CustodianDetails.Should().BeEquivalentTo(details);

        var fetched = await service.GetAccountAsync(request.AccountId, cts.Token);
        fetched.Should().NotBeNull();
        fetched!.AccountId.Should().Be(request.AccountId);
        fetched.AccountCode.Should().Be(request.AccountCode);
        fetched.CustodianDetails.Should().BeEquivalentTo(details);
        fetched.EffectiveFrom.Should().BeCloseTo(request.EffectiveFrom, TimestampTolerance);
    }

    protected async Task CreateAccountAsync_DuplicateAccountId_ThrowsInvalidOperationException_Core()
    {
        var service = CreateService();
        var request = MakeCustodyRequest();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.CreateAccountAsync(request, cts.Token);

        // Different code (the active-code unique index would also fire), same id.
        var duplicate = request with { AccountCode = $"CUST-{Guid.NewGuid():N}" };
        var act = () => service.CreateAccountAsync(duplicate, cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    protected async Task CreateAccountAsync_NullRequest_ThrowsArgumentNullException_Core()
    {
        var service = CreateService();

        var act = () => service.CreateAccountAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    protected async Task Getters_UnknownAccount_ReturnNullOrEmpty_Core()
    {
        var service = CreateService();
        var unknown = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        (await service.GetAccountAsync(unknown, cts.Token)).Should().BeNull();
        (await service.GetLatestBalanceSnapshotAsync(unknown, cts.Token)).Should().BeNull();
        (await service.GetLatestSyncHistoryAsync(unknown, ct: cts.Token)).Should().BeNull();
        (await service.GetLatestMarginSnapshotAsync(unknown, cts.Token)).Should().BeNull();
        (await service.GetReadinessAsync(unknown, cts.Token)).Should().BeNull();
        (await service.GetBalanceHistoryAsync(unknown, ct: cts.Token)).Should().BeEmpty();
        (await service.GetCustodianPositionsAsync(unknown, Today(), cts.Token)).Should().BeEmpty();
        (await service.GetBankStatementLinesAsync(unknown, ct: cts.Token)).Should().BeEmpty();
        (await service.GetReconciliationRunsAsync(unknown, cts.Token)).Should().BeEmpty();
        (await service.GetReconciliationResultsAsync(Guid.NewGuid(), cts.Token)).Should().BeEmpty();
        (await service.GetSyncHistoryAsync(unknown, ct: cts.Token)).Should().BeEmpty();
        (await service.GetMarginSnapshotsAsync(unknown, cts.Token)).Should().BeEmpty();
        (await service.GetOpenBreaksAsync(unknown, cts.Token)).Should().BeEmpty();
        (await service.GetOpenPositionBreaksAsync(unknown, cts.Token)).Should().BeEmpty();
        (await service.GetOpenCashBreaksAsync(unknown, cts.Token)).Should().BeEmpty();
    }

    protected async Task QueryAccountsAsync_ByFundIdActiveOnly_ExcludesDeactivatedAndOtherFunds_Core()
    {
        var service = CreateService();
        var fundId = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var keep = await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);
        var deactivated = await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);
        await service.CreateAccountAsync(MakeCustodyRequest(fundId: Guid.NewGuid()), cts.Token);
        await service.DeactivateAccountAsync(deactivated.AccountId, "ops", cts.Token);

        var results = await service.QueryAccountsAsync(
            new AccountStructureQuery(FundId: fundId, ActiveOnly: true), cts.Token);

        // The Postgres query has no ORDER BY — always assert as a set.
        results.Select(a => a.AccountId).Should().BeEquivalentTo(new[] { keep.AccountId });
    }

    protected async Task QueryAccountsAsync_ByStrategyIdAndRunId_ReturnsExactMatches_Core()
    {
        var service = CreateService();
        var strategyId = $"strat-{Guid.NewGuid():N}";
        var runId = $"run-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var match = await service.CreateAccountAsync(
            MakeCustodyRequest() with { StrategyId = strategyId, RunId = runId }, cts.Token);
        await service.CreateAccountAsync(
            MakeCustodyRequest() with { StrategyId = $"other-{Guid.NewGuid():N}" }, cts.Token);

        var byStrategy = await service.QueryAccountsAsync(new AccountStructureQuery(StrategyId: strategyId), cts.Token);
        var byRun = await service.QueryAccountsAsync(new AccountStructureQuery(RunId: runId), cts.Token);

        byStrategy.Select(a => a.AccountId).Should().BeEquivalentTo(new[] { match.AccountId });
        byRun.Select(a => a.AccountId).Should().BeEquivalentTo(new[] { match.AccountId });
    }

    protected async Task UpdateCustodianDetailsAsync_ActiveAccount_ReplacesAndPersistsDetails_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var newDetails = new CustodianAccountDetailsDto(
            SubAccountNumber: "SUB-NEW", DtcParticipantCode: "0999", CrestMemberCode: null,
            EuroclearAccountNumber: null, ClearstreamAccountNumber: null,
            PrimebrokerGiveupCode: null, SafekeepingLocation: null, ServiceAgreementReference: null);

        var updated = await service.UpdateCustodianDetailsAsync(
            account.AccountId, new UpdateCustodianAccountDetailsRequest(newDetails, "ops"), cts.Token);

        updated.Should().NotBeNull();
        updated!.CustodianDetails.Should().BeEquivalentTo(newDetails);
        var fetched = await service.GetAccountAsync(account.AccountId, cts.Token);
        fetched!.CustodianDetails.Should().BeEquivalentTo(newDetails,
            "details are replaced wholesale and must persist through the JSONB path");
    }

    protected async Task UpdateCustodianDetailsAsync_UnknownAccount_ReturnsNull_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var result = await service.UpdateCustodianDetailsAsync(
            Guid.NewGuid(),
            new UpdateCustodianAccountDetailsRequest(EmptyCustodianDetails(), "ops"),
            cts.Token);

        result.Should().BeNull();
    }

    protected async Task UpdateCustodianDetailsAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest() with { OperationalStatus = AccountOperationalStatusDto.Closed }, cts.Token);

        var act = () => service.UpdateCustodianDetailsAsync(
            account.AccountId, new UpdateCustodianAccountDetailsRequest(EmptyCustodianDetails(), "ops"), cts.Token);

        var exception = (await act.Should().ThrowAsync<AccountStatusPolicyException>()).Which;
        exception.Status.Should().Be(AccountOperationalStatusDto.Closed);
        exception.Operation.Should().Be("update-custodian-details");
        exception.BackfillAttempted.Should().BeFalse();
    }

    protected async Task UpdateBankDetailsAsync_SuspendedAccount_ThrowsAccountStatusPolicyException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeBankRequest() with { OperationalStatus = AccountOperationalStatusDto.Suspended }, cts.Token);

        var act = () => service.UpdateBankDetailsAsync(
            account.AccountId, new UpdateBankAccountDetailsRequest(EmptyBankDetails(), "ops"), cts.Token);

        (await act.Should().ThrowAsync<AccountStatusPolicyException>())
            .Which.Status.Should().Be(AccountOperationalStatusDto.Suspended);
    }

    protected async Task UpdateBankDetailsAsync_ActiveBankAccount_ReplacesAndPersistsDetails_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var newDetails = EmptyBankDetails() with
        {
            AccountNumber = "12345678",
            Iban = "GB29NWBK60161331926819",
            BicSwift = "NWBKGB2L"
        };

        var updated = await service.UpdateBankDetailsAsync(
            account.AccountId, new UpdateBankAccountDetailsRequest(newDetails, "ops"), cts.Token);

        updated!.BankDetails.Should().BeEquivalentTo(newDetails);
        (await service.GetAccountAsync(account.AccountId, cts.Token))!
            .BankDetails.Should().BeEquivalentTo(newDetails);
    }

    protected async Task DeactivateAccountAsync_ActiveAccount_SetsInactiveWithEffectiveTo_Core()
    {
        var service = CreateService();
        var fundId = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);

        var deactivated = await service.DeactivateAccountAsync(account.AccountId, "ops", cts.Token);

        deactivated!.IsActive.Should().BeFalse();
        deactivated.EffectiveTo.Should().NotBeNull();
        (await service.QueryAccountsAsync(new AccountStructureQuery(FundId: fundId, ActiveOnly: true), cts.Token))
            .Should().BeEmpty();
        var fundAccounts = await service.GetFundAccountsAsync(fundId, cts.Token);
        fundAccounts.CustodianAccounts.Should().BeEmpty(
            "a deactivated account must vanish from the fund's operational views");
    }

    protected async Task GetFundAccountsAsync_MixedAccountTypes_GroupsByTypeAndExcludesInactive_Core()
    {
        var service = CreateService();
        var fundId = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);
        await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);
        await service.CreateAccountAsync(MakeBankRequest(fundId: fundId), cts.Token);
        await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Brokerage, fundId: fundId), cts.Token);
        await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin, fundId: fundId), cts.Token);
        var inactive = await service.CreateAccountAsync(MakeCustodyRequest(fundId: fundId), cts.Token);
        await service.DeactivateAccountAsync(inactive.AccountId, "ops", cts.Token);
        await service.CreateAccountAsync(MakeCustodyRequest(fundId: Guid.NewGuid()), cts.Token);

        var result = await service.GetFundAccountsAsync(fundId, cts.Token);

        result.CustodianAccounts.Should().HaveCount(2);
        result.BankAccounts.Should().HaveCount(1);
        result.BrokerageAccounts.Should().HaveCount(1);
        result.OtherAccounts.Should().HaveCount(1, "Margin accounts land in the Other bucket");
    }

    // ── Balance snapshots ─────────────────────────────────────────────────────

    protected async Task RecordBalanceSnapshotAsync_ActiveAccount_PersistsMoneyFieldsExactly_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var request = new RecordAccountBalanceSnapshotRequest(
            AccountId: account.AccountId,
            AsOfDate: Today(),
            Currency: "USD",
            CashBalance: 1234567.123456m,
            Source: "manual",
            SecuritiesMarketValue: 9876543.654321m,
            AccruedInterest: 152.375m,
            PendingSettlement: -25000.5m,
            UnrealizedPnl: 4321.0125m,
            RealizedPnl: -1234.56m);

        var recorded = await service.RecordBalanceSnapshotAsync(request, cts.Token);
        var history = await service.GetBalanceHistoryAsync(account.AccountId, ct: cts.Token);

        history.Should().ContainSingle();
        var snapshot = history[0];
        snapshot.SnapshotId.Should().Be(recorded.SnapshotId);
        snapshot.CashBalance.Should().Be(1234567.123456m, "money must round-trip numeric(24,6) exactly");
        snapshot.SecuritiesMarketValue.Should().Be(9876543.654321m);
        snapshot.AccruedInterest.Should().Be(152.375m);
        snapshot.PendingSettlement.Should().Be(-25000.5m);
        snapshot.UnrealizedPnl.Should().Be(4321.0125m);
        snapshot.RealizedPnl.Should().Be(-1234.56m);
    }

    protected async Task RecordBalanceSnapshotAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest() with { OperationalStatus = AccountOperationalStatusDto.Closed }, cts.Token);

        var act = () => service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(account.AccountId, Today(), 100m), cts.Token);

        (await act.Should().ThrowAsync<AccountStatusPolicyException>())
            .Which.Status.Should().Be(AccountOperationalStatusDto.Closed);
    }

    protected async Task GetBalanceHistoryAsync_FromToRange_FiltersInclusivelyNewestFirst_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var day0 = Today().AddDays(-2);
        var day1 = day0.AddDays(1);
        var day2 = day0.AddDays(2);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, day0, 100m), cts.Token);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, day1, 200m), cts.Token);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, day2, 300m), cts.Token);

        var ranged = await service.GetBalanceHistoryAsync(account.AccountId, day0, day1, cts.Token);
        var fromOnly = await service.GetBalanceHistoryAsync(account.AccountId, fromDate: day1, ct: cts.Token);
        var toOnly = await service.GetBalanceHistoryAsync(account.AccountId, toDate: day1, ct: cts.Token);

        ranged.Select(s => s.AsOfDate).Should().Equal(new[] { day1, day0 },
            "boundaries are inclusive, newest first");
        fromOnly.Select(s => s.AsOfDate).Should().Equal(day2, day1);
        toOnly.Select(s => s.AsOfDate).Should().Equal(day1, day0);
    }

    protected async Task GetLatestBalanceSnapshotAsync_MultipleDates_ReturnsLatestAsOfDate_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today().AddDays(-1), 100m), cts.Token);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 200m), cts.Token);

        var latest = await service.GetLatestBalanceSnapshotAsync(account.AccountId, cts.Token);

        latest!.AsOfDate.Should().Be(Today());
        latest.CashBalance.Should().Be(200m);
    }

    // ── Statement ingestion ───────────────────────────────────────────────────

    protected async Task IngestCustodianStatementAsync_ActiveAccount_RoundTripsPositionLines_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        var request = MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 1);
        var line = request.Lines[0] with
        {
            Quantity = 1500.12345678m,
            MarketValue = 765432.123456m,
            SecurityName = "Apple Inc",
            AssetClass = "Equity",
            IsShort = true
        };
        request = request with { Lines = new[] { line } };

        var batch = await service.IngestCustodianStatementAsync(request, cts.Token);
        var positions = await service.GetCustodianPositionsAsync(account.AccountId, asOf, cts.Token);
        var otherDate = await service.GetCustodianPositionsAsync(account.AccountId, asOf.AddDays(-1), cts.Token);

        batch.BatchId.Should().Be(request.BatchId);
        batch.LineCount.Should().Be(1);
        batch.LoadedBy.Should().Be(request.LoadedBy);
        positions.Should().ContainSingle();
        positions[0].LineId.Should().Be(line.LineId);
        positions[0].Identifier.Should().Be(line.Identifier);
        positions[0].IdentifierType.Should().Be(line.IdentifierType);
        positions[0].Quantity.Should().Be(1500.12345678m, "quantities must round-trip numeric(24,8) exactly");
        positions[0].MarketValue.Should().Be(765432.123456m);
        positions[0].Currency.Should().Be(line.Currency);
        positions[0].SecurityName.Should().Be("Apple Inc", "descriptive fields ride the raw-payload JSONB on the SQL path");
        positions[0].AssetClass.Should().Be("Equity");
        positions[0].IsShort.Should().BeTrue();
        otherDate.Should().BeEmpty("the as-of date filter is exact");
    }

    protected async Task IngestCustodianStatementAsync_ReIngestingSameLines_DoesNotDuplicatePositions_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        // Identical BatchId AND LineIds: both the in-memory content-key dedup and the
        // Postgres position_line_id primary key must agree on the replay.
        var request = MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 2);

        await service.IngestCustodianStatementAsync(request, cts.Token);
        await service.IngestCustodianStatementAsync(request, cts.Token);

        (await service.GetCustodianPositionsAsync(account.AccountId, asOf, cts.Token))
            .Should().HaveCount(2, "a replayed statement must not duplicate positions");
    }

    protected async Task RecordStatementTieOutAsync_KeepsBreaksOpenUntilTheSameDateAgrees_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeCustodyRequest());
        var date = Today();
        async Task<AccountReconciliationRunDto> RecordAsync(DateOnly on, decimal? held, string requestedBy = "owner")
            => await service.RecordStatementTieOutAsync(new(account.AccountId, on, requestedBy,
            [
                new(StatementTieOut.Cash, "Cash", 100m, 100m, "Cash compared."),
                new(StatementTieOut.Position("ABC"), "Positions", held, 12m, "Quantity compared.")
            ]));
        async Task<IReadOnlyList<AccountReconciliationResultDto>> OpenAsync()
            => await service.GetReconciliationResultsForAccountsAsync([account.AccountId], openOnly: true);

        var differs = await RecordAsync(date, 10m);
        differs.Status.Should().Be("Breaks");
        differs.BreakAmountTotal.Should().Be(0m, "a quantity is not money");
        var open = (await OpenAsync()).Should().ContainSingle().Subject;
        (open.ExpectedAmount, open.ActualAmount, open.Variance).Should().Be((12m, 10m, -2m));

        // Neither another date, an unknown quantity nor a sync's own run settles it.
        await RecordAsync(date.AddDays(-1), 12m);
        await RecordAsync(date, null);
        await service.ReconcileAccountAsync(new(account.AccountId, date, "sync"));
        (await OpenAsync()).Should().ContainSingle().Which.ResultId.Should().Be(open.ResultId);

        await RecordAsync(date, 12m, "owner-2");
        (await OpenAsync()).Should().BeEmpty();
        var runs = await service.GetReconciliationRunsAsync(account.AccountId);
        var results = (await service.GetReconciliationResultsForAccountsAsync([account.AccountId])).ToLookup(row => row.ReconciliationRunId);
        var latest = StatementTieOut.Latest(runs, results)!.Value;
        (latest.Run.RequestedBy, latest.Run.AsOfDate, latest.Status).Should().Be(("owner-2", date, StatementTieOutStatus.Matches));

        await FluentActions.Awaiting(() => service.RecordStatementTieOutAsync(new(account.AccountId, date, "owner",
            [new("CashBalance", "Cash", 1m, 1m, "Not a statement check.")]))).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => service.RecordStatementTieOutAsync(new(Guid.NewGuid(), date, "owner",
            [new(StatementTieOut.Cash, "Cash", 1m, 1m, "Unknown account.")]))).Should().ThrowAsync<Exception>();
    }

    protected async Task ReconcileAccountAsync_AcceptedFullRevisionDoesNotUnionRetainedHoldings_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeCustodyRequest());
        var date = Today();
        var original = MakeCustodianStatementRequest(account.AccountId, date, 2) with
        { Authority = new(1, "reviewed-original", new string('a', 64)) };
        var originalBatch = await service.IngestCustodianStatementAsync(original);
        var revised = MakeCustodianStatementRequest(account.AccountId, date, 1) with
        { Authority = new(2, "reviewed-correction", new string('b', 64), SupersedesBatchId: original.BatchId) };
        revised = revised with { Lines = [revised.Lines[0] with { Quantity = 110m, MarketValue = 11_000m }] };
        await service.IngestCustodianStatementAsync(revised);
        var current = (await service.GetCustodianPositionsAsync(account.AccountId, date)).Should().ContainSingle().Subject;
        current.Should().Be(revised.Lines[0]);
        current.Quantity.Should().Be(110m, "the original 100 and corrected 110 are separate retained populations");
        var historical = await ((IAccountQueryService)service).GetCustodianSnapshotAsync(account.AccountId, date, originalBatch.IngestedAt);
        historical.Should().NotBeNull();
        historical!.Lines.Should().BeEquivalentTo(original.Lines, "selecting current holdings cannot erase the immutable earlier population");

        var run = await service.ReconcileAccountAsync(new(account.AccountId, date, "reviewer"));
        var position = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId)).Single(row => row.Category == "Positions");
        position.Status.Should().Be("Matched");
        position.ExpectedAmount.Should().Be(1m);
        position.ActualAmount.Should().Be(1m, "the superseded population cannot be counted as current holdings");

        var flat = MakeCustodianStatementRequest(account.AccountId, date, 0) with
        { Authority = new(3, "reviewed-flat-account", new string('c', 64), SupersedesBatchId: revised.BatchId) };
        await service.IngestCustodianStatementAsync(flat);
        (await service.GetCustodianPositionsAsync(account.AccountId, date)).Should().BeEmpty();
        (await ((IAccountQueryService)service).GetCustodianSnapshotAsync(account.AccountId, date, originalBatch.IngestedAt))!
            .Lines.Should().BeEquivalentTo(original.Lines);
        var flatRun = await service.ReconcileAccountAsync(new(account.AccountId, date, "reviewer"));
        var flatPosition = (await service.GetReconciliationResultsAsync(flatRun.ReconciliationRunId)).Single(row => row.Category == "Positions");
        flatPosition.Status.Should().Be("Matched");
        flatPosition.ExpectedAmount.Should().Be(0m);
        flatPosition.ActualAmount.Should().Be(0m, "an accepted empty full state replaces the prior population");
    }

    protected async Task ReconcileAccountAsync_InvalidCanonicalFullStateCannotFallbackToLegacyHoldings_Core()
    {
        foreach (var accepted in new[] { false, true })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest());
            var date = Today();
            await service.IngestCustodianStatementAsync(MakeCustodianStatementRequest(account.AccountId, date, 1));
            var canonical = MakeCustodianStatementRequest(account.AccountId, date, 1) with
            { Authority = new(1, "canonical-full-source", new string('a', 64), IsAccepted: accepted) };
            await service.IngestCustodianStatementAsync(canonical);
            if (accepted)
                await service.IngestCustodianStatementAsync(MakeCustodianStatementRequest(account.AccountId, date, 1) with
                { Authority = new(1, "competing-full-source", new string('b', 64)) });
            await service.Invoking(value => value.ReconcileAccountAsync(new(account.AccountId, date, "reviewer")))
                .Should().ThrowAsync<InvalidOperationException>();
            await service.Invoking(value => value.GetCustodianPositionsAsync(account.AccountId, date))
                .Should().ThrowAsync<InvalidOperationException>();
            (await service.GetReconciliationRunsAsync(account.AccountId)).Should().BeEmpty(
                "unaccepted or competing canonical states cannot produce a run from legacy observations");
        }
    }

    protected async Task GetCustodianPositionsAsync_CurrentRevisionPreservesExactDateAccountAndRetryScope_Core()
    {
        foreach (var correctionFirst in new[] { false, true })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest());
            var other = await service.CreateAccountAsync(MakeCustodyRequest());
            var date = Today();
            var original = MakeCustodianStatementRequest(account.AccountId, date, 1) with
            { Authority = new(1, "reviewed-original", new string('a', 64)) };
            var correction = MakeCustodianStatementRequest(account.AccountId, date, 1) with
            { Authority = new(2, "reviewed-correction", new string('b', 64)) };
            correction = correction with { Lines = [correction.Lines[0] with { Quantity = 110m, MarketValue = 11_000m }] };
            original.Lines[0].Quantity.Should().Be(100m);
            correction.Lines[0].LineId.Should().NotBe(original.Lines[0].LineId);
            await service.IngestCustodianStatementAsync(correctionFirst ? correction : original);
            await service.IngestCustodianStatementAsync(correctionFirst ? original : correction);
            await service.IngestCustodianStatementAsync(original);
            await service.IngestCustodianStatementAsync(MakeCustodianStatementRequest(other.AccountId, date, 1) with
            { Authority = new(99, "other-account", new string('c', 64)) });
            await service.IngestCustodianStatementAsync(MakeCustodianStatementRequest(account.AccountId, date.AddDays(1), 1) with
            { Authority = new(99, "future-date", new string('d', 64)) });

            (await service.GetCustodianPositionsAsync(account.AccountId, date)).Should().ContainSingle()
                .Which.Should().Be(correction.Lines[0]);
            (await service.GetCustodianPositionsAsync(other.AccountId, date)).Should().ContainSingle()
                .Which.AccountId.Should().Be(other.AccountId);
            (await service.GetCustodianPositionsAsync(account.AccountId, date.AddDays(-1))).Should().BeEmpty();
            (await service.GetCustodianPositionsAsync(account.AccountId, date.AddDays(2))).Should().BeEmpty(
                "the current-position API is an exact-date read, not a carry-forward snapshot query");
        }
    }

    protected async Task IngestCustodianStatementAsync_SuspendedAccount_IsAllowed_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest() with { OperationalStatus = AccountOperationalStatusDto.Suspended }, cts.Token);
        var asOf = Today();

        await service.IngestCustodianStatementAsync(
            MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 1), cts.Token);

        (await service.GetCustodianPositionsAsync(account.AccountId, asOf, cts.Token))
            .Should().ContainSingle("statement ingestion stays open for suspended accounts by design");
    }

    protected async Task IngestCustodianStatementAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest() with { OperationalStatus = AccountOperationalStatusDto.Closed }, cts.Token);

        var act = () => service.IngestCustodianStatementAsync(
            MakeCustodianStatementRequest(account.AccountId, Today(), lineCount: 1), cts.Token);

        (await act.Should().ThrowAsync<AccountStatusPolicyException>())
            .Which.Status.Should().Be(AccountOperationalStatusDto.Closed);
    }

    protected async Task IngestBankStatementAsync_AmountFinerThanTheColumn_IsRefusedNotRounded_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var batchId = Guid.NewGuid();
        var exact = MakeBankLine(batchId, account.AccountId, Today(), amount: 0.123456m) with
        {
            ClosingBalance = 999999999999999999.999999m
        };
        Task Ingest(BankStatementLineDto line) => service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, Today(), "JPM", Notes: null, Lines: [line], LoadedBy: "ops"), cts.Token);

        foreach (var refused in new[]
        {
            exact with { Amount = 0.1234567m },
            exact with { Amount = 1000000000000000000m },
            exact with { ClosingBalance = 0.1234567m }
        })
        {
            await FluentActions.Awaiting(() => Ingest(refused)).Should().ThrowAsync<ArgumentException>();
        }
        (await service.GetBankStatementLinesAsync(account.AccountId, ct: cts.Token)).Should().BeEmpty();

        await Ingest(exact);
        var stored = (await service.GetBankStatementLinesAsync(account.AccountId, ct: cts.Token)).Should().ContainSingle().Which;
        stored.Amount.Should().Be(0.123456m);
        stored.ClosingBalance.Should().Be(999999999999999999.999999m);
    }

    protected async Task IngestBankStatementAsync_ActiveAccount_RoundTripsStatementLines_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var statementDate = Today();
        var batchId = Guid.NewGuid();
        var populated = MakeBankLine(batchId, account.AccountId, statementDate, amount: -1500.25m) with
        {
            Reference = "WIRE-42",
            ClosingBalance = 98500.75m
        };
        var nullable = MakeBankLine(batchId, account.AccountId, statementDate, amount: 250m) with
        {
            Reference = null,
            ClosingBalance = null
        };

        var batch = await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, statementDate, "JPM", Notes: null,
            Lines: new[] { populated, nullable }, LoadedBy: "ops"), cts.Token);
        var lines = await service.GetBankStatementLinesAsync(account.AccountId, ct: cts.Token);

        batch.LineCount.Should().Be(2);
        lines.Should().HaveCount(2);
        var readPopulated = lines.Single(l => l.LineId == populated.LineId);
        readPopulated.Amount.Should().Be(-1500.25m);
        readPopulated.TransactionDate.Should().Be(populated.TransactionDate);
        readPopulated.ValueDate.Should().Be(populated.ValueDate);
        readPopulated.TransactionType.Should().Be(populated.TransactionType);
        readPopulated.Description.Should().Be(populated.Description);
        readPopulated.Reference.Should().Be("WIRE-42");
        readPopulated.ClosingBalance.Should().Be(98500.75m);
        var readNullable = lines.Single(l => l.LineId == nullable.LineId);
        readNullable.Reference.Should().BeNull("null optionals must round-trip as nulls, not empty strings");
        readNullable.ClosingBalance.Should().BeNull();
    }

    protected async Task IngestStatements_ReusedIdentityAcrossAccounts_RejectsWithoutWriting_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var second = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var date = new DateOnly(2026, 3, 24);
        var batchId = Guid.NewGuid();
        var line = MakeBankLine(batchId, first.AccountId, date, -100m);
        var bank = new IngestBankStatementRequest(batchId, first.AccountId, date, "Bank", null, [line], "ops");
        await service.IngestBankStatementAsync(bank, cts.Token);

        var otherLine = line with { AccountId = second.AccountId };
        var sameBatch = () => service.IngestBankStatementAsync(
            bank with { AccountId = second.AccountId, Lines = [otherLine] }, cts.Token);
        await sameBatch.Should().ThrowAsync<UnauthorizedAccessException>();
        var newBatchId = Guid.NewGuid();
        var sameLine = () => service.IngestBankStatementAsync(bank with
        {
            BatchId = newBatchId,
            AccountId = second.AccountId,
            Lines = [otherLine with { BatchId = newBatchId }]
        }, cts.Token);
        await sameLine.Should().ThrowAsync<InvalidOperationException>();
        (await service.GetBankStatementLinesAsync(first.AccountId, ct: cts.Token)).Should().ContainSingle()
            .Which.Amount.Should().Be(-100m);
        (await service.GetBankStatementLinesAsync(second.AccountId, ct: cts.Token)).Should().BeEmpty();

        var custodian = MakeCustodianStatementRequest(first.AccountId, date, 1);
        await service.IngestCustodianStatementAsync(custodian, cts.Token);
        var reusedCustodian = () => service.IngestCustodianStatementAsync(custodian with
        {
            AccountId = second.AccountId,
            Lines = custodian.Lines.Select(item => item with { AccountId = second.AccountId }).ToArray()
        }, cts.Token);
        await reusedCustodian.Should().ThrowAsync<UnauthorizedAccessException>();
        (await service.GetCustodianPositionsAsync(second.AccountId, date, cts.Token)).Should().BeEmpty();
    }

    protected async Task GetBankStatementLinesAsync_FromToRange_FiltersByTransactionDate_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var day0 = Today().AddDays(-2);
        var batchId = Guid.NewGuid();
        var lines = new[]
        {
            MakeBankLine(batchId, account.AccountId, day0, amount: 1m),
            MakeBankLine(batchId, account.AccountId, day0.AddDays(1), amount: 2m),
            MakeBankLine(batchId, account.AccountId, day0.AddDays(2), amount: 3m)
        };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, day0.AddDays(2), "JPM", Notes: null, Lines: lines, LoadedBy: "ops"), cts.Token);

        var ranged = await service.GetBankStatementLinesAsync(account.AccountId, day0, day0.AddDays(1), cts.Token);

        ranged.Select(l => l.TransactionDate).Should().Equal(new[] { day0.AddDays(1), day0 },
            "the range is inclusive on TransactionDate, newest first");
    }

    protected async Task GetBankStatementLinesForStatementDateAsync_SelectsByHeaderAndKeepsEveryRevision_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var day = Today().AddDays(-2);
        async Task IngestAsync(DateOnly header, int revision, bool feed, params DateOnly[] bookings)
        {
            var batchId = Guid.NewGuid();
            await service.IngestBankStatementAsync(new(batchId, account.AccountId, header, "Bank", null,
                bookings.Select((date, i) => MakeBankLine(batchId, account.AccountId, date, amount: i + revision)).ToArray(),
                "ops", StatementRevision: revision, IsTransactionFeed: feed));
        }
        await IngestAsync(day, 1, false, day.AddDays(-9), day);
        // The correction moves its row to another date, and a neighbouring statement books a row on the requested one.
        await IngestAsync(day, 2, false, day.AddDays(-1));
        await IngestAsync(day, 1, true, day.AddDays(-1));
        await IngestAsync(day.AddDays(1), 1, false, day, day.AddDays(1));

        var selected = await service.GetBankStatementLinesForStatementDateAsync(account.AccountId, day);

        selected.Should().HaveCount(4).And.OnlyContain(line => line.StatementAsOfDate == day);
        selected.Should().BeEquivalentTo(BankStatementClosingBalanceAuthority.ForStatementDate(
            await service.GetBankStatementLinesAsync(account.AccountId), day), options => options.WithStrictOrdering());
        (await service.GetBankStatementLinesForStatementDateAsync(account.AccountId, day.AddDays(-9))).Should().BeEmpty(
            "a booking date is not a statement date");
    }

    // ── Reconciliation ────────────────────────────────────────────────────────

    protected async Task ReconcileAccountAsync_NewerReadTheBankDatedEarlier_IsComparedWithTheReadDaysStatement_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 100m));
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 80m) with
        { ProviderBalanceAt = new DateTimeOffset(asOf.AddDays(-1).ToDateTime(new TimeOnly(21, 0)), TimeSpan.Zero) });
        var batchId = Guid.NewGuid();
        var line = MakeBankLine(batchId, account.AccountId, asOf, 10m) with { ClosingBalance = 80m, LineSequence = 1 };
        await service.IngestBankStatementAsync(new(batchId, account.AccountId, asOf, "Bank", null, [line], "ops"));

        var run = await service.ReconcileAccountAsync(new(account.AccountId, asOf, "ops"));

        (await service.GetBalanceHistoryAsync(account.AccountId)).Select(snapshot => snapshot.CashBalance)
            .Should().Equal(new[] { 80m, 100m }, "the balance recorded last comes first on the same date");
        var cash = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId)).Single(r => r.CheckLabel == "CashBalance");
        (cash.Status, cash.ExpectedAmount, cash.ActualAmount).Should().Be(("Matched", 80m, 80m));
    }

    protected async Task ReconcileAccountAsync_SameDayBalances_UsesSourceSequence_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 100m));
        var batchId = Guid.NewGuid();
        var first = MakeBankLine(batchId, account.AccountId, asOf, 10m) with
        {
            LineId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            ClosingBalance = 90m,
            LineSequence = 10
        };
        var final = first with
        {
            LineId = Guid.NewGuid(),
            ClosingBalance = 100m,
            LineSequence = 20
        };
        // Deliberately reverse request arrival and UUID order relative to source authority.
        await service.IngestBankStatementAsync(new(batchId, account.AccountId, asOf, "Bank", null, [final, first], "ops"));
        var run = await service.ReconcileAccountAsync(new(account.AccountId, asOf, "ops"));

        var cash = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId)).Single(r => r.CheckLabel == "CashBalance");
        cash.IsMatch.Should().BeTrue();
        cash.ActualAmount.Should().Be(100m);
        var retained = await service.GetBankStatementLinesAsync(account.AccountId);
        retained.Should().HaveCount(2, "identical transaction details at distinct source ordinals remain separate evidence");
        retained.Should().OnlyContain(line => line.StatementRevision == 1 && line.StatementAsOfDate == asOf);
        retained.Single(line => line.LineId == final.LineId).LineSequence.Should().Be(20);
    }

    protected async Task ReconcileAccountAsync_CorrectedStatement_UsesRevisionRegardlessOfArrival_Core()
    {
        foreach (var correctionFirst in new[] { false, true })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeBankRequest());
            var asOf = Today();
            await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 100m));
            var oldBatch = Guid.NewGuid();
            var correctedBatch = Guid.NewGuid();
            var oldLine = MakeBankLine(oldBatch, account.AccountId, asOf, 10m) with { ClosingBalance = 90m };
            var correctedLine = oldLine with
            {
                LineId = Guid.NewGuid(),
                BatchId = correctedBatch,
                ClosingBalance = 100m,
                TransactionDate = asOf.AddDays(-1),
                ValueDate = asOf.AddDays(-1)
            };
            var original = new IngestBankStatementRequest(oldBatch, account.AccountId, asOf, "Bank", null, [oldLine], "ops", StatementRevision: 1);
            var correction = new IngestBankStatementRequest(correctedBatch, account.AccountId, asOf, "Bank", null, [correctedLine], "ops", StatementRevision: 2);
            await service.IngestBankStatementAsync(correctionFirst ? correction : original);
            await service.IngestBankStatementAsync(correctionFirst ? original : correction);
            // Replaying the original never replaces either historical or corrected evidence.
            await service.IngestBankStatementAsync(original);
            var run = await service.ReconcileAccountAsync(new(account.AccountId, asOf, "ops"));

            var cash = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId)).Single(r => r.CheckLabel == "CashBalance");
            cash.IsMatch.Should().BeTrue();
            cash.ActualAmount.Should().Be(100m);
            var retained = await service.GetBankStatementLinesAsync(account.AccountId);
            retained.Should().HaveCount(2);
            retained.Should().Contain(line => line.BatchId == oldBatch && line.ClosingBalance == 90m && line.LineSequence == 1);
            retained.Should().Contain(line => line.BatchId == correctedBatch && line.StatementRevision == 2);
        }
    }

    protected async Task IngestBankStatementAsync_RetainedBatchCannotReplaceLineIdentity_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        var batchId = Guid.NewGuid();
        var original = MakeBankLine(batchId, account.AccountId, asOf, 10m) with { ClosingBalance = 90m, LineSequence = 1 };
        var request = new IngestBankStatementRequest(batchId, account.AccountId, asOf, "Bank", null, [original], "ops");
        await service.IngestBankStatementAsync(request);
        var replacement = original with { LineId = Guid.NewGuid(), LineSequence = 2, ClosingBalance = 100m };

        var change = () => service.IngestBankStatementAsync(request with { Lines = [replacement] });
        await change.Should().ThrowAsync<InvalidOperationException>();
        var retained = await service.GetBankStatementLinesAsync(account.AccountId);
        retained.Should().ContainSingle().Which.LineId.Should().Be(original.LineId);
        BankStatementClosingBalanceAuthority.SelectClosingBalance(retained).Should().Be(90m);
    }

    protected async Task IngestBankStatementAsync_ReplayingRetractedFeedDelivery_PreservesLaterEvidence_Core()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest(), ct);
        var other = await service.CreateAccountAsync(MakeBankRequest(), ct);
        var date = Today();
        var batch = Guid.NewGuid();
        var credit = MakeBankLine(batch, account.AccountId, date, 46.28m);
        var delivery = new IngestBankStatementRequest(batch, account.AccountId, date, "Bank", null,
            [credit], "sync", IsTransactionFeed: true, RemovedFeedLineIds: []);
        await service.IngestBankStatementAsync(delivery, ct);

        var unrepresentable = Guid.NewGuid();
        var roundOff = () => service.IngestBankStatementAsync(delivery with
        {
            BatchId = unrepresentable,
            Lines = [credit with { BatchId = unrepresentable, Amount = 0.0000001m }]
        }, ct);
        await roundOff.Should().ThrowAsync<ArgumentException>();

        var separateBatch = Guid.NewGuid();
        var statement = MakeBankLine(separateBatch, account.AccountId, date, 22m) with { ClosingBalance = 203m };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(separateBatch, account.AccountId,
            date, "Bank", null, [statement], "operator"), ct);
        var otherBatch = Guid.NewGuid();
        var unrelated = MakeBankLine(otherBatch, other.AccountId, date, -9m);
        await service.IngestBankStatementAsync(delivery with
        {
            BatchId = otherBatch,
            AccountId = other.AccountId,
            Lines = [unrelated]
        }, ct);
        var supersededCredit = (await service.GetBankStatementLinesAsync(account.AccountId, ct: ct))
            .Single(line => line.LineId == credit.LineId);

        var retraction = delivery with
        {
            BatchId = Guid.NewGuid(),
            Lines = [],
            RemovedFeedLineIds = [credit.LineId, statement.LineId, unrelated.LineId, Guid.NewGuid()]
        };
        var receipt = await service.IngestBankStatementAsync(retraction, ct);
        receipt.FeedDelivery!.RemovedLineIds.Should().BeEquivalentTo(retraction.RemovedFeedLineIds);
        receipt.FeedDelivery.SupersededLines.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(supersededCredit);
        await service.IngestBankStatementAsync(delivery, ct);
        (await service.GetBankStatementLinesAsync(account.AccountId, ct: ct)).Should().ContainSingle()
            .Which.LineId.Should().Be(statement.LineId);
        (await service.GetBankStatementLinesAsync(other.AccountId, ct: ct)).Should().ContainSingle()
            .Which.Amount.Should().Be(-9m);

        var subsequent = Guid.NewGuid();
        await service.IngestBankStatementAsync(delivery with
        {
            BatchId = subsequent,
            Lines = [credit with { BatchId = subsequent, Amount = 47.03m }]
        }, ct);
        var replayedReceipt = await service.IngestBankStatementAsync(retraction, ct);
        replayedReceipt.IngestedAt.Should().BeCloseTo(receipt.IngestedAt, TimestampTolerance);
        replayedReceipt.FeedDelivery!.SupersededLines.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(supersededCredit);
        (await service.GetBankStatementLinesAsync(account.AccountId, ct: ct))
            .Should().ContainSingle(line => line.LineId == credit.LineId).Which.Amount.Should().Be(47.03m);
        var conflict = () => service.IngestBankStatementAsync(retraction with { RemovedFeedLineIds = [credit.LineId] }, ct);
        await conflict.Should().ThrowAsync<InvalidOperationException>();
    }

    protected async Task IngestBankStatementAsync_FeedReceiptFreezesSupersededAuthority_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var date = new DateOnly(2026, 3, 24);
        var sourceId = Guid.NewGuid();
        var originalLine = MakeBankLine(sourceId, account.AccountId, date, 15m);
        var source = new IngestBankStatementRequest(sourceId, account.AccountId, date, "Bank", null,
            [originalLine], "sync", IsTransactionFeed: true);
        await service.IngestBankStatementAsync(source, cts.Token);
        var expected = (await service.GetBankStatementLinesAsync(account.AccountId, ct: cts.Token)).Single();
        var retraction = new IngestBankStatementRequest(Guid.NewGuid(), account.AccountId, date, "Bank", null,
            [], "sync", IsTransactionFeed: true, RemovedFeedLineIds: [originalLine.LineId]);
        var firstReceipt = await service.IngestBankStatementAsync(retraction, cts.Token);

        var laterDate = date.AddDays(1);
        await service.IngestBankStatementAsync(source with
        {
            StatementDate = laterDate,
            Lines = [MakeBankLine(sourceId, account.AccountId, laterDate, 20m)]
        }, cts.Token);
        var replay = await service.IngestBankStatementAsync(retraction, cts.Token);

        firstReceipt.FeedDelivery!.SupersededLines.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
        replay.FeedDelivery!.SupersededLines.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
    }

    protected async Task IngestBankStatementAsync_TransactionFeedRedelivery_MovesItsHeaderDate_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        var earlier = asOf.AddDays(-1);
        var batchId = Guid.NewGuid();
        var coffee = MakeBankLine(batchId, account.AccountId, earlier, -25.10m) with { Description = "Coffee" };
        var rent = MakeBankLine(batchId, account.AccountId, earlier, -900m) with { Description = "Rent" };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, earlier, "Plaid", null, [coffee, rent], "sync", IsBackfill: true, IsTransactionFeed: true));

        // The same transactions, so the same batch identity, with one re-dated: the delivery's header date moves.
        var redatedRent = rent with { TransactionDate = asOf, ValueDate = asOf };
        var redeliver = () => service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, asOf, "Plaid", null, [coffee, redatedRent], "sync", IsBackfill: true, IsTransactionFeed: true));

        await redeliver.Should().NotThrowAsync("a corrected feed delivery must not stall the sync cursor");
        var retained = await service.GetBankStatementLinesAsync(account.AccountId);
        retained.Should().HaveCount(2);
        retained.Should().ContainSingle(line => line.LineId == rent.LineId).Which.ValueDate.Should().Be(asOf);
    }

    protected async Task IngestBankStatementAsync_TransactionFeedRedeliveryInAnotherOrder_ReassignsItsOrdinals_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        var batchId = Guid.NewGuid();
        var coffee = MakeBankLine(batchId, account.AccountId, asOf, -25.10m) with { Description = "Coffee" };
        var rent = MakeBankLine(batchId, account.AccountId, asOf, -900m) with { Description = "Rent" };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, asOf, "Plaid", null, [coffee, rent], "sync", IsBackfill: true, IsTransactionFeed: true));

        // The same transactions, so the same batch identity, delivered in the other order.
        var redeliver = () => service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, asOf, "Plaid", null, [rent, coffee], "sync", IsBackfill: true, IsTransactionFeed: true));

        await redeliver.Should().NotThrowAsync("a reordered feed delivery must not stall the sync cursor");
        var retained = await service.GetBankStatementLinesAsync(account.AccountId);
        retained.Should().HaveCount(2);
        retained.Select(line => line.LineSequence).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        retained.Single(line => line.LineId == coffee.LineId).LineSequence.Should().Be(2);
        retained.Single(line => line.LineId == rent.LineId).LineSequence.Should().Be(1);
    }

    protected async Task IngestBankStatementAsync_TransactionFeedBatches_AreAdditiveAndSupersedeByLineIdentity_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var asOf = Today();
        var firstBatch = Guid.NewGuid();
        var coffee = MakeBankLine(firstBatch, account.AccountId, asOf, -25.10m) with { Description = "Coffee" };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            firstBatch, account.AccountId, asOf, "Plaid", null, [coffee], "sync", IsBackfill: true, IsTransactionFeed: true));

        // A later incremental sync on the same day adds a transaction and corrects the first one's amount.
        var secondBatch = Guid.NewGuid();
        var refund = MakeBankLine(secondBatch, account.AccountId, asOf, 100m) with { Description = "Refund" };
        var correctedCoffee = coffee with { BatchId = secondBatch, Amount = -27.10m };
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            secondBatch, account.AccountId, asOf, "Plaid", null, [refund, correctedCoffee], "sync", IsBackfill: true, IsTransactionFeed: true));

        var retained = await service.GetBankStatementLinesAsync(account.AccountId);
        retained.Should().HaveCount(2);
        retained.Should().ContainSingle(line => line.LineId == coffee.LineId)
            .Which.Should().BeEquivalentTo(new { Amount = -27.10m, BatchId = secondBatch });
        retained.Should().ContainSingle(line => line.LineId == refund.LineId);
        retained.Should().OnlyContain(line => line.IsTransactionFeed == true);
        var authoritative = BankStatementClosingBalanceAuthority.SelectAuthoritativeLines(retained);
        authoritative.Should().NotBeNull("incremental feed deltas on one day are additive, not competing statements");
        authoritative!.Sum(line => line.Amount).Should().Be(72.90m);

        // A statement batch keeps its fail-closed identity rules.
        var statementBatch = Guid.NewGuid();
        var statementLine = MakeBankLine(statementBatch, account.AccountId, asOf.AddDays(1), 5m) with { ClosingBalance = 500m };
        var statement = new IngestBankStatementRequest(statementBatch, account.AccountId, asOf.AddDays(1), "Bank", null, [statementLine], "ops");
        await service.IngestBankStatementAsync(statement);
        var change = () => service.IngestBankStatementAsync(statement with { Lines = [statementLine with { Amount = 6m }] });
        await change.Should().ThrowAsync<InvalidOperationException>();
    }

    protected async Task ReconcileAccountAsync_SnapshotAndPositions_ProducesMatchedRun_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 50000m), cts.Token);
        // Independent cash evidence: the bank statement closing balance agrees with the snapshot.
        var bankBatchId = Guid.NewGuid();
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            bankBatchId, account.AccountId, asOf, "JPM", Notes: null,
            Lines: new[] { MakeBankLine(bankBatchId, account.AccountId, asOf, amount: 1000m) with { ClosingBalance = 50000m } },
            LoadedBy: "ops"), cts.Token);
        await service.IngestCustodianStatementAsync(
            MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 1), cts.Token);

        var run = await service.ReconcileAccountAsync(
            new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        run.Status.Should().Be("Matched");
        run.TotalChecks.Should().Be(2);
        run.TotalMatched.Should().Be(2);
        run.TotalBreaks.Should().Be(0);
        run.BreakAmountTotal.Should().Be(0m);
        (await service.GetReconciliationRunsAsync(account.AccountId, cts.Token))
            .Should().Contain(r => r.ReconciliationRunId == run.ReconciliationRunId);
        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, cts.Token);
        results.Should().HaveCount(2).And.OnlyContain(r => r.IsMatch);
        results.Select(r => r.Category).Should().BeEquivalentTo(new[] { "Cash", "Positions" });
        var cash = results.Single(r => r.Category == "Cash");
        cash.ExpectedAmount.Should().Be(50000m, "the expected side is the internally recorded snapshot balance");
        cash.ActualAmount.Should().Be(50000m, "the actual side is the independent bank statement closing balance");
        var positions = results.Single(r => r.Category == "Positions");
        positions.ExpectedAmount.Should().Be(1m, "the expected side is the custodian statement's declared line count");
        positions.ActualAmount.Should().Be(1m, "the actual side is the persisted position record count");
    }

    protected async Task ReconcileAccountAsync_CashDivergingFromBankClosingBalance_ProducesCashBreak_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 50000m), cts.Token);
        var batchId = Guid.NewGuid();
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, asOf, "JPM", Notes: null,
            Lines: new[] { MakeBankLine(batchId, account.AccountId, asOf, amount: -1000m) with { ClosingBalance = 49000m } },
            LoadedBy: "ops"), cts.Token);

        var run = await service.ReconcileAccountAsync(
            new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        run.Status.Should().Be("Breaks");
        run.TotalBreaks.Should().Be(1);
        run.BreakAmountTotal.Should().Be(1000m,
            "a $1,000 divergence between the recorded balance and the bank statement is a money-integrity break");
        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, cts.Token);
        var cash = results.Single(r => r.CheckLabel == "CashBalance");
        cash.IsMatch.Should().BeFalse();
        cash.Status.Should().Be("Break");
        cash.ExpectedAmount.Should().Be(50000m);
        cash.ActualAmount.Should().Be(49000m);
        cash.Variance.Should().Be(-1000m);
        (await service.GetOpenCashBreaksAsync(account.AccountId, cts.Token)).Should().ContainSingle(
            "a genuine cash disagreement must surface on the cash break queue");
    }

    protected async Task ReconcileAccountAsync_SnapshotWithoutIndependentEvidence_ReportsUnverifiedNotMatched_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 50000m), cts.Token);

        var run = await service.ReconcileAccountAsync(
            new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        run.Status.Should().Be("Unverified",
            "a snapshot with no independent counterpart must never reconcile as Matched");
        run.TotalChecks.Should().Be(1);
        run.TotalMatched.Should().Be(0);
        run.TotalBreaks.Should().Be(0, "an unverified check is not a break: nothing was compared");
        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, cts.Token);
        var cash = results.Single(r => r.CheckLabel == "CashBalance");
        cash.IsMatch.Should().BeFalse();
        cash.Status.Should().Be("Unverified");
        cash.ExpectedAmount.Should().Be(50000m);
        cash.ActualAmount.Should().BeNull();
        cash.Variance.Should().BeNull();
        cash.Reason.Should().Contain("No independent source");
        (await service.GetOpenCashBreaksAsync(account.AccountId, cts.Token)).Should().BeEmpty(
            "unverified checks stay off the break queues");
    }

    protected async Task ReconcileAccountAsync_PositionCountDivergingFromDeclaredLineCount_ProducesPositionBreak_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        // Two single-line statements for the same as-of date leave two persisted position
        // lines, while the latest statement declares only one — whichever ingested last.
        await service.IngestCustodianStatementAsync(
            MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 1), cts.Token);
        var second = MakeCustodianStatementRequest(account.AccountId, asOf, lineCount: 1);
        second = second with { Lines = new[] { second.Lines[0] with { Identifier = "US5949181045" } } };
        await service.IngestCustodianStatementAsync(second, cts.Token);

        var run = await service.ReconcileAccountAsync(
            new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        run.Status.Should().Be("Breaks");
        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, cts.Token);
        var positionCheck = results.Single(r => r.Category == "Positions");
        positionCheck.IsMatch.Should().BeFalse();
        positionCheck.Status.Should().Be("Break");
        positionCheck.ExpectedAmount.Should().Be(1m, "the latest custodian statement declared one line");
        positionCheck.ActualAmount.Should().Be(2m, "two position lines are persisted for the as-of date");
        positionCheck.Variance.Should().Be(1m);
        (await service.GetOpenPositionBreaksAsync(account.AccountId, cts.Token)).Should().ContainSingle(
            "a position-count disagreement must surface on the position break queue");
    }

    protected async Task ReconcileAccountAsync_MixedBreaks_RetainsOnlyCashInMonetaryTotal_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), ct);
        var id = account.AccountId;
        var date = Today().AddDays(-1);
        var sync = await service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(id, date, 1040.25m) with { Source = "brokerage-sync:test" }, ct);

        // Legacy statements retain both positions, but the latest header declares one.
        await service.IngestCustodianStatementAsync(MakeCustodianStatementRequest(id, date, 1), ct);
        var second = MakeCustodianStatementRequest(id, date, 1);
        await service.IngestCustodianStatementAsync(second with
        {
            Lines = [second.Lines[0] with { Identifier = "US5949181045" }]
        }, ct);
        var batch = Guid.NewGuid();
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batch, id, date, "JPM", null,
            [MakeBankLine(batch, id, date, 100m) with { ClosingBalance = 749.90m }], "ops"), ct);
        // Separate the observations even with a coarse clock and PostgreSQL microsecond precision.
        while (DateTimeOffset.UtcNow <= sync.RecordedAt.AddMicroseconds(1))
            await Task.Delay(1, ct);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(id, date, 1000m), ct);
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(id, date.AddDays(1), 7000m), ct);

        var run = await service.ReconcileAccountAsync(new(id, date, "ops"), ct);
        var retained = (await service.GetReconciliationRunsAsync(id, ct))
            .Single(r => r.ReconciliationRunId == run.ReconciliationRunId);
        retained.AccountId.Should().Be(id);
        retained.AsOfDate.Should().Be(date);
        retained.RequestedBy.Should().Be("ops");
        retained.Status.Should().Be("Breaks");
        retained.TotalChecks.Should().Be(3);
        retained.TotalMatched.Should().Be(0);
        retained.TotalBreaks.Should().Be(3);
        // |749.90 - 1000| + |1040.25 - 1000|. The extra position is not a dollar.
        retained.BreakAmountTotal.Should().Be(290.35m);
        run.BreakAmountTotal.Should().Be(retained.BreakAmountTotal);

        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, ct);
        results.Should().HaveCount(3).And.OnlyContain(r =>
            r.ReconciliationRunId == run.ReconciliationRunId && r.Status == "Break" && !r.IsMatch);
        results.Single(r => r.Category == "Cash").Variance.Should().Be(-250.10m);
        results.Single(r => r.Category == "Continuity").Variance.Should().Be(40.25m);
        results.Single(r => r.Category == "Positions").Variance.Should().Be(1m);
    }

    protected async Task ReconcileAccountAsync_DivergentBrokerageSyncCash_ProducesContinuityBreak_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(account.AccountId, asOf, 1000.00m) with { Source = "brokerage-sync:test" }, cts.Token);
        await service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(account.AccountId, asOf, 900.00m) with { Source = "manual" }, cts.Token);

        var run = await service.ReconcileAccountAsync(
            new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        run.Status.Should().Be("Breaks");
        run.TotalBreaks.Should().Be(1);
        run.BreakAmountTotal.Should().Be(100.00m,
            "a $100 divergence between sync-derived and run-derived cash is a money-integrity break");
        var results = await service.GetReconciliationResultsAsync(run.ReconciliationRunId, cts.Token);
        var continuity = results.Single(r => r.CheckLabel == "RunVsAccountSyncCashContinuity");
        continuity.IsMatch.Should().BeFalse();
        continuity.Category.Should().Be("Continuity");
        continuity.ExpectedAmount.Should().Be(900.00m);
        continuity.ActualAmount.Should().Be(1000.00m);
        continuity.Variance.Should().Be(100.00m);
    }

    protected async Task GetOpenBreaksAsync_ContinuityOnlyBreak_ReturnsNoCashOrPositionBreaks_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var asOf = Today();
        await service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(account.AccountId, asOf, 1000m) with { Source = "brokerage-sync:test" }, cts.Token);
        await service.RecordBalanceSnapshotAsync(
            MakeSnapshotRequest(account.AccountId, asOf, 900m) with { Source = "manual" }, cts.Token);
        await service.ReconcileAccountAsync(new ReconcileAccountRequest(account.AccountId, asOf, "ops"), cts.Token);

        (await service.GetOpenBreaksAsync(account.AccountId, cts.Token)).Should().BeEmpty(
            "break views filter to Cash/Position categories, so continuity breaks stay off them");
        (await service.GetOpenCashBreaksAsync(account.AccountId, cts.Token)).Should().BeEmpty();
        (await service.GetOpenPositionBreaksAsync(account.AccountId, cts.Token)).Should().BeEmpty();
    }

    // ── Sync history ──────────────────────────────────────────────────────────

    protected async Task RecordSyncHistoryAsync_BlankCapability_ThrowsArgumentException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);

        var act = () => service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, Capability: "   ", Status: AccountSyncStatusDto.Succeeded), cts.Token);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    protected async Task RecordSyncHistoryAsync_FailedWithoutFailureKind_NormalizesToUnknown_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);

        var entry = await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Failed,
            FailureKind: AccountSyncFailureKindDto.None), cts.Token);

        entry.FailureKind.Should().Be(AccountSyncFailureKindDto.Unknown,
            "a failure without a classified kind must never look like a clean state");
    }

    protected async Task RecordSyncHistoryAsync_SucceededWithFailureKind_ForcesFailureKindNone_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);

        var entry = await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded,
            FailureKind: AccountSyncFailureKindDto.RateLimited), cts.Token);

        entry.FailureKind.Should().Be(AccountSyncFailureKindDto.None);
    }

    protected async Task RecordSyncHistoryAsync_MessyWarnings_TrimsAndDeduplicates_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);

        var entry = await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded,
            SecurityMissingCount: -5,
            Warnings: new[] { " stale price ", "stale price", "", "  ", "MISSING FX" }), cts.Token);

        entry.Warnings.Should().BeEquivalentTo("stale price", "MISSING FX");
        entry.SecurityMissingCount.Should().Be(0, "negative missing counts clamp to zero");
    }

    protected async Task RecordSyncHistoryAsync_SameCapabilityAndCorrelation_ReusesEntryInsteadOfAppending_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        var correlationId = $"corr-{Guid.NewGuid():N}";
        var freshUntil = DateTimeOffset.UtcNow.AddHours(1);

        var pending = await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Pending,
            AttemptedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            CorrelationId: correlationId), cts.Token);
        var completed = await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded,
            AttemptedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow,
            FreshUntil: freshUntil,
            CorrelationId: correlationId), cts.Token);

        completed.SyncHistoryId.Should().Be(pending.SyncHistoryId,
            "the same correlation must update the attempt, not append a second one");
        var history = await service.GetSyncHistoryAsync(account.AccountId, ct: cts.Token);
        history.Should().ContainSingle();
        history[0].Status.Should().Be(AccountSyncStatusDto.Succeeded);
        history[0].FreshUntil.Should().BeCloseTo(freshUntil, TimestampTolerance);
    }

    protected async Task GetSyncHistoryAsync_CapabilityFilter_MatchesCaseInsensitively_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "Balances", AccountSyncStatusDto.Succeeded), cts.Token);

        (await service.GetSyncHistoryAsync(account.AccountId, "balances", cts.Token)).Should().ContainSingle();
        (await service.GetSyncHistoryAsync(account.AccountId, "positions", cts.Token)).Should().BeEmpty();
        (await service.GetSyncHistoryAsync(account.AccountId, ct: cts.Token)).Should().ContainSingle();
    }

    protected async Task GetLatestSyncHistoryAsync_MultipleAttempts_ReturnsMostRecent_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), cts.Token);
        await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Failed,
            FailureKind: AccountSyncFailureKindDto.Timeout,
            AttemptedAt: DateTimeOffset.UtcNow.AddHours(-1),
            CorrelationId: $"corr-{Guid.NewGuid():N}"), cts.Token);
        await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded,
            AttemptedAt: DateTimeOffset.UtcNow,
            CorrelationId: $"corr-{Guid.NewGuid():N}"), cts.Token);

        var latest = await service.GetLatestSyncHistoryAsync(account.AccountId, ct: cts.Token);

        latest!.Status.Should().Be(AccountSyncStatusDto.Succeeded, "attempts order newest first");
    }

    // ── Readiness ─────────────────────────────────────────────────────────────

    protected async Task GetReadinessAsync_HealthyLinkedAccount_IsReadyWithNoIssues_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest(institution: "JPM", ledgerReference: "LED-1"), cts.Token);
        await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded,
            ProviderLinkStatus: AccountProviderLinkStatusDto.Linked,
            CompletedAt: DateTimeOffset.UtcNow,
            FreshUntil: DateTimeOffset.UtcNow.AddHours(1)), cts.Token);

        var readiness = await service.GetReadinessAsync(account.AccountId, cts.Token);

        readiness.Should().NotBeNull();
        readiness!.IsReady.Should().BeTrue();
        readiness.Issues.Should().BeEmpty();
        readiness.LatestSyncStatus.Should().Be(AccountSyncStatusDto.Succeeded);
    }

    protected async Task GetReadinessAsync_NoSyncNoLedgerReference_FlagsNeverRunAndLedgerMapping_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeCustodyRequest(institution: "JPM"), cts.Token);

        var readiness = await service.GetReadinessAsync(account.AccountId, cts.Token);

        readiness!.IsReady.Should().BeFalse();
        readiness.Issues.Should().Contain(i =>
            i.Code == "account.sync.never_run" && i.Severity == AccountReadinessSeverityDto.Warning);
        readiness.Issues.Should().Contain(i =>
            i.Code == "account.ledger_mapping.missing" && i.Severity == AccountReadinessSeverityDto.Critical);
    }

    protected async Task GetReadinessAsync_MarginAccountWithoutSnapshot_FlagsCriticalMarginIssue_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(
            MakeRequest(AccountTypeDto.Margin, institution: "IB", ledgerReference: "LED-M"), cts.Token);

        var readiness = await service.GetReadinessAsync(account.AccountId, cts.Token);

        readiness!.Issues.Should().Contain(i =>
            i.Code == "account.margin.snapshot.missing" && i.Severity == AccountReadinessSeverityDto.Critical,
            "a margin account without a margin snapshot must never look production-ready");
    }

    protected async Task GetReadinessAsync_UnsafeMarginSnapshot_RetainsRiskAndEvidence_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var account = await service.CreateAccountAsync(
            MakeRequest(AccountTypeDto.Margin, institution: "IB", ledgerReference: "LED-M"), cts.Token);
        await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "margin-sync", AccountSyncStatusDto.Succeeded,
            AccountProviderLinkStatusDto.Verified, ProviderId: "broker",
            AttemptedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            FreshUntil: DateTimeOffset.UtcNow.AddHours(1)), cts.Token);
        await service.RecordMarginSnapshotAsync(new RecordMarginSnapshotRequest(
            account.AccountId, DateTimeOffset.UtcNow.AddMinutes(-1), "USD", MarginModelTypeDto.Unsupported,
            MarginCallStatus: MarginCallStatusDto.Active, ExcessLiquidity: -25m,
            MissingRequirementCount: 1, ProviderId: "broker", FreshUntil: DateTimeOffset.UnixEpoch,
            SnapshotEvidencePath: "evidence/margin.json"), cts.Token);

        var readiness = await service.GetReadinessAsync(account.AccountId, cts.Token);

        readiness!.IsReady.Should().BeFalse();
        foreach (var code in new[]
                 {
                     "account.margin.model.unsupported", "account.margin.requirements.missing",
                     "account.margin.excess_liquidity.negative", "account.margin.call.active"
                 })
        {
            var issue = readiness.Issues.Should().ContainSingle(item => item.Code == code).Which;
            issue.Severity.Should().Be(AccountReadinessSeverityDto.Critical);
            issue.EvidenceLink.Should().Be("evidence/margin.json");
        }
        readiness.Issues.Should().ContainSingle(item =>
            item.Code == "account.margin.snapshot.stale"
            && item.Severity == AccountReadinessSeverityDto.Warning
            && item.EvidenceLink == "evidence/margin.json");
    }

    // ── Margin snapshots ──────────────────────────────────────────────────────

    protected async Task RecordMarginSnapshotAsync_LowercaseCurrency_NormalizesToUppercase_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);

        await service.RecordMarginSnapshotAsync(
            MakeMarginRequest(account.AccountId) with { Currency = "usd" }, cts.Token);

        (await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token))
            .Should().ContainSingle().Which.Currency.Should().Be("USD");
    }

    protected async Task RecordMarginSnapshotAsync_BlankCurrency_ThrowsArgumentException_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);

        var act = () => service.RecordMarginSnapshotAsync(
            MakeMarginRequest(account.AccountId) with { Currency = "  " }, cts.Token);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    protected async Task RecordMarginSnapshotAsync_SameCorrelationSameEffectiveAt_ReplacesSnapshot_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var effectiveAt = DateTimeOffset.UtcNow;
        var correlationId = $"corr-{Guid.NewGuid():N}";

        var first = await service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = effectiveAt,
            CorrelationId = correlationId,
            ExcessLiquidity = 10000m
        }, cts.Token);
        var second = await service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = effectiveAt,
            CorrelationId = correlationId,
            ExcessLiquidity = 12500m
        }, cts.Token);

        second.MarginSnapshotId.Should().Be(first.MarginSnapshotId,
            "the same correlation must update the snapshot, not append a duplicate");
        var snapshots = await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token);
        snapshots.Should().ContainSingle().Which.ExcessLiquidity.Should().Be(12500m);
    }

    protected async Task RecordMarginSnapshotAsync_SameCorrelationCorrectedEffectiveTime_PreservesIdentity_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var request = MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero),
            CorrelationId = "corrected-margin",
            ExcessLiquidity = 10_000m
        };
        var first = await service.RecordMarginSnapshotAsync(request, cts.Token);

        var corrected = await service.RecordMarginSnapshotAsync(request with
        {
            EffectiveAt = request.EffectiveAt.AddHours(1),
            ExcessLiquidity = 12_500m
        }, cts.Token);

        corrected.MarginSnapshotId.Should().Be(first.MarginSnapshotId);
        var snapshots = await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token);
        snapshots.Should().ContainSingle();
        snapshots[0].EffectiveAt.Should().Be(corrected.EffectiveAt);
        snapshots[0].ExcessLiquidity.Should().Be(12_500m);
    }

    protected async Task RecordMarginSnapshotAsync_CorrectedEffectiveTimeAlreadyOccupied_RejectsWithoutReplacing_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var request = MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero),
            CorrelationId = "first-margin",
            ExcessLiquidity = 10_000m
        };
        var first = await service.RecordMarginSnapshotAsync(request, cts.Token);
        var second = await service.RecordMarginSnapshotAsync(request with
        {
            EffectiveAt = request.EffectiveAt.AddHours(1),
            CorrelationId = "second-margin",
            ExcessLiquidity = 15_000m
        }, cts.Token);

        var act = () => service.RecordMarginSnapshotAsync(request with
        {
            EffectiveAt = second.EffectiveAt,
            ExcessLiquidity = 12_500m
        }, cts.Token);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var snapshots = await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token);
        snapshots.Should().HaveCount(2);
        snapshots.Single(s => s.MarginSnapshotId == first.MarginSnapshotId).ExcessLiquidity.Should().Be(10_000m);
        snapshots.Single(s => s.MarginSnapshotId == second.MarginSnapshotId).ExcessLiquidity.Should().Be(15_000m);
    }

    protected async Task RecordMarginSnapshotAsync_DifferentCorrelationAtSameTime_RejectsWithoutReplacing_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var request = MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero),
            CorrelationId = "first-margin",
            ExcessLiquidity = 10_000m
        };
        var first = await service.RecordMarginSnapshotAsync(request, cts.Token);
        var collision = () => service.RecordMarginSnapshotAsync(request with
        {
            CorrelationId = "second-margin",
            ExcessLiquidity = 15_000m
        }, cts.Token);

        await collision.Should().ThrowAsync<InvalidOperationException>();
        var retained = (await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token))
            .Should().ContainSingle().Subject;
        retained.MarginSnapshotId.Should().Be(first.MarginSnapshotId);
        retained.ExcessLiquidity.Should().Be(10_000m);
    }

    protected async Task RecordMarginSnapshotAsync_ConcurrentDifferentCorrelationsAtSameTime_RetainsOne_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var request = MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero),
            CorrelationId = "first-margin",
            ExcessLiquidity = 10_000m
        };
        var results = await Task.WhenAll(
            Record.ExceptionAsync(() => service.RecordMarginSnapshotAsync(request, cts.Token)),
            Record.ExceptionAsync(() => service.RecordMarginSnapshotAsync(request with
            {
                CorrelationId = "second-margin",
                ExcessLiquidity = 15_000m
            }, cts.Token)));

        results.Count(error => error is null).Should().Be(1);
        results.Should().ContainSingle(error => error is InvalidOperationException);
        var retained = (await service.GetMarginSnapshotsAsync(account.AccountId, cts.Token))
            .Should().ContainSingle().Subject;
        retained.ExcessLiquidity.Should().BeOneOf(10_000m, 15_000m);
    }

    protected async Task GetLatestMarginSnapshotAsync_MultipleEffectiveTimes_ReturnsLatest_Core()
    {
        var service = CreateService();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        var older = DateTimeOffset.UtcNow.AddHours(-1);
        var newer = DateTimeOffset.UtcNow;
        await service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = older,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            ExcessLiquidity = 1m
        }, cts.Token);
        await service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId) with
        {
            EffectiveAt = newer,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            ExcessLiquidity = 2m
        }, cts.Token);

        var latest = await service.GetLatestMarginSnapshotAsync(account.AccountId, cts.Token);

        latest!.ExcessLiquidity.Should().Be(2m);
        latest.EffectiveAt.Should().BeCloseTo(newer, TimestampTolerance);
    }

    // ── Cancellation ──────────────────────────────────────────────────────────

    protected async Task RecordSyncHistoryAsync_PreCancelledToken_ThrowsOperationCanceled_Core()
    {
        var service = CreateService();
        using var setupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeCustodyRequest(), setupCts.Token);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        cancelled.Cancel();

        var act = () => service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
            account.AccountId, "balances", AccountSyncStatusDto.Succeeded), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    protected async Task RecordMarginSnapshotAsync_PreCancelledToken_ThrowsOperationCanceled_Core()
    {
        var service = CreateService();
        using var setupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), setupCts.Token);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        cancelled.Cancel();

        var act = () => service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId), cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    protected async Task RecordBalanceSnapshotAsync_PreservesAccountFundOwnership_Core()
    {
        var service = CreateService();
        var fundId = Guid.NewGuid();
        var account = await service.CreateAccountAsync(MakeBankRequest(fundId));

        var recorded = await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 123m));

        recorded.FundId.Should().Be(fundId);
        (await service.GetLatestBalanceSnapshotAsync(account.AccountId))!.FundId.Should().Be(fundId);
    }

    protected async Task ClosedAccount_ExplicitBackfillRecordsHistoricalEvidence_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeCustodyRequest() with
        {
            OperationalStatus = AccountOperationalStatusDto.Closed
        });
        var asOf = Today().AddDays(-30);

        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 100m) with { IsBackfill = true });
        await service.IngestCustodianStatementAsync(
            MakeCustodianStatementRequest(account.AccountId, asOf, 1) with { IsBackfill = true });
        var batchId = Guid.NewGuid();
        await service.IngestBankStatementAsync(new IngestBankStatementRequest(
            batchId, account.AccountId, asOf, "Historical bank", null,
            [MakeBankLine(batchId, account.AccountId, asOf, 10m)], "tests", IsBackfill: true));

        (await service.GetBalanceHistoryAsync(account.AccountId)).Should().ContainSingle();
        (await service.GetCustodianPositionsAsync(account.AccountId, asOf)).Should().ContainSingle();
        (await service.GetBankStatementLinesAsync(account.AccountId)).Should().ContainSingle();
        (await service.GetAccountAsync(account.AccountId))!.OperationalStatus.Should().Be(AccountOperationalStatusDto.Closed);
    }

    protected async Task IngestCustodianStatementAsync_InvalidLineLineageRejectsEntireBatch_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeCustodyRequest());
        var request = MakeCustodianStatementRequest(account.AccountId, Today(), 2);
        var valid = request.Lines[0];
        var lastLine = request.Lines[1];
        var invalidLines = new[]
        {
            lastLine with { AccountId = Guid.NewGuid() },
            lastLine with { BatchId = Guid.NewGuid() },
            lastLine with { AsOfDate = Today().AddDays(-1) },
            null!
        };

        foreach (var invalid in invalidLines)
        {
            var act = () => service.IngestCustodianStatementAsync(request with { Lines = [valid, invalid] });
            await act.Should().ThrowAsync<ArgumentException>();
        }

        var missingLines = () => service.IngestCustodianStatementAsync(request with { Lines = null! });
        await missingLines.Should().ThrowAsync<ArgumentNullException>();
        (await service.GetCustodianPositionsAsync(account.AccountId, Today())).Should().BeEmpty();
        var run = await service.ReconcileAccountAsync(new ReconcileAccountRequest(account.AccountId, Today(), "tests"));
        run.TotalChecks.Should().Be(0, "rejected lines must not leave a custodian batch header behind");
    }

    protected async Task PenceStatedAsAnAccountAmount_IsRefusedAndNothingIsRetained_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest() with { BaseCurrency = "GBP" });
        var batch = Guid.NewGuid();
        foreach (var unit in new[] { "GBp", "GBX", "ZAr" })
        {
            var line = MakeBankLine(batch, account.AccountId, Today(), 250m) with { Currency = unit, ClosingBalance = 250m };
            var actions = new Func<Task>[]
            {
                () => service.IngestBankStatementAsync(new(batch, account.AccountId, Today(), "Bank", null, [line], "tests")),
                () => service.RecordBalanceSnapshotAsync(new(account.AccountId, Today(), unit, 250m, "manual")),
                () => service.RecordMarginSnapshotAsync(MakeMarginRequest(account.AccountId) with { Currency = unit, LoanBalance = 250m })
            };
            foreach (var act in actions)
                (await act.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().Contain($"'{unit}'");
        }

        (await service.GetBankStatementLinesAsync(account.AccountId)).Should().BeEmpty();
        (await service.GetBalanceHistoryAsync(account.AccountId)).Should().BeEmpty();
        (await service.GetMarginSnapshotsAsync(account.AccountId)).Should().BeEmpty();
    }

    protected async Task IngestBankStatementAsync_InvalidLineLineageRejectsEntireBatch_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var batchId = Guid.NewGuid();
        var valid = MakeBankLine(batchId, account.AccountId, Today(), 10m);
        var lastLine = MakeBankLine(batchId, account.AccountId, Today(), 20m);
        var request = new IngestBankStatementRequest(batchId, account.AccountId, Today(), "Bank", null, [], "tests");
        var invalidLines = new[]
        {
            lastLine with { AccountId = Guid.NewGuid() },
            lastLine with { BatchId = Guid.NewGuid() },
            null!
        };

        foreach (var invalid in invalidLines)
        {
            var act = () => service.IngestBankStatementAsync(request with { Lines = [valid, invalid] });
            await act.Should().ThrowAsync<ArgumentException>();
        }

        var missingLines = () => service.IngestBankStatementAsync(request with { Lines = null! });
        await missingLines.Should().ThrowAsync<ArgumentNullException>();
        // An empty revision would keep its batch header while the lower revision stayed authoritative.
        var emptyRevision = () => service.IngestBankStatementAsync(request with { Lines = [] });
        await emptyRevision.Should().ThrowAsync<ArgumentException>();
        (await service.GetBankStatementLinesAsync(account.AccountId)).Should().BeEmpty();
    }

    protected async Task ReconcileAccountAsync_ForeignCurrencySyncCannotVerifyOrBreakCashContinuity_Core()
    {
        foreach (var syncedCash in new[] { 100m, 125m })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest());
            await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), syncedCash) with
            {
                Currency = "EUR",
                Source = "brokerage-sync:test"
            });
            await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 100m));

            var run = await service.ReconcileAccountAsync(new ReconcileAccountRequest(account.AccountId, Today(), "tests"));
            var continuity = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId))
                .Single(result => result.Category == "Continuity");

            run.Status.Should().Be("Unverified");
            run.TotalBreaks.Should().Be(0);
            continuity.Status.Should().Be("Unverified");
            continuity.IsMatch.Should().BeFalse();
            continuity.ExpectedAmount.Should().Be(100m);
            continuity.ActualAmount.Should().BeNull();
            continuity.Variance.Should().BeNull();
            continuity.Reason.Should().Contain("USD");
        }
    }

    protected async Task ReconcileAccountAsync_UsesLatestSyncInInternalSnapshotCurrency_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeCustodyRequest());
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 100m) with
        {
            Source = "brokerage-sync:test"
        });
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 500m) with
        {
            Currency = "EUR",
            Source = "brokerage-sync:test"
        });
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, Today(), 100m));

        var run = await service.ReconcileAccountAsync(new ReconcileAccountRequest(account.AccountId, Today(), "tests"));
        var continuity = (await service.GetReconciliationResultsAsync(run.ReconciliationRunId))
            .Single(result => result.Category == "Continuity");

        continuity.Status.Should().Be("Matched");
        continuity.ActualAmount.Should().Be(100m);
        continuity.Variance.Should().Be(0m);
        run.TotalBreaks.Should().Be(0);
    }

    protected async Task GetReadinessAsync_UnavailableAccountCannotBeReady_Core()
    {
        foreach (var status in new[] { AccountOperationalStatusDto.Active, AccountOperationalStatusDto.Suspended, AccountOperationalStatusDto.Closed })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest(institution: "Provider", ledgerReference: "Ledger") with
            {
                OperationalStatus = status
            });
            await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
                account.AccountId, "balances", AccountSyncStatusDto.Succeeded, AccountProviderLinkStatusDto.Verified));
            if (status == AccountOperationalStatusDto.Active)
            {
                await service.DeactivateAccountAsync(account.AccountId, "tests");
            }

            var readiness = await service.GetReadinessAsync(account.AccountId);

            readiness!.IsReady.Should().BeFalse();
            readiness.Issues.Should().Contain(issue => issue.Code == "account.operational_status.unavailable"
                && issue.Severity == AccountReadinessSeverityDto.Critical);
        }
    }

    protected async Task GetReadinessAsync_IncompleteSyncCannotBeReady_Core()
    {
        foreach (var status in new[] { AccountSyncStatusDto.Pending, AccountSyncStatusDto.Cancelled, AccountSyncStatusDto.Degraded })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest(institution: "Provider", ledgerReference: "Ledger"));
            await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
                account.AccountId, "balances", status, AccountProviderLinkStatusDto.Verified));

            var readiness = await service.GetReadinessAsync(account.AccountId);

            readiness!.IsReady.Should().BeFalse();
            readiness.Issues.Should().Contain(issue => issue.Code == $"account.sync.{status.ToString().ToLowerInvariant()}");
        }
    }

    protected async Task GetReadinessAsync_UnavailableProviderSyncCannotBeReady_Core()
    {
        foreach (var status in new[] { AccountProviderLinkStatusDto.Degraded, AccountProviderLinkStatusDto.SyncPending, AccountProviderLinkStatusDto.SyncFailed })
        {
            var service = CreateService();
            var account = await service.CreateAccountAsync(MakeCustodyRequest(institution: "Provider", ledgerReference: "Ledger"));
            await service.RecordSyncHistoryAsync(new RecordAccountSyncHistoryRequest(
                account.AccountId, "balances", AccountSyncStatusDto.Succeeded, status));

            var readiness = await service.GetReadinessAsync(account.AccountId);

            readiness!.IsReady.Should().BeFalse();
            readiness.Issues.Should().Contain(issue => issue.Code == "account.provider_link.sync_unavailable");
        }
    }

    protected async Task Reconciliation_CorrectedEvidenceClearsOnlyMatchingActiveScopeAndRetainsHistory_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var date = Today();
        foreach (var asOf in new[] { date, date.AddDays(-1) })
        {
            await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, asOf, 50000m));
            var batch = Guid.NewGuid();
            await service.IngestBankStatementAsync(new(batch, account.AccountId, asOf, "Bank", null,
                [MakeBankLine(batch, account.AccountId, asOf, 100m) with { ClosingBalance = 49000m }], "ops"));
            await service.ReconcileAccountAsync(new(account.AccountId, asOf, "ops"));
        }
        var original = (await service.GetReconciliationRunsAsync(account.AccountId)).Single(r => r.AsOfDate == date);
        await service.ReconcileAccountAsync(new(account.AccountId, date, "ops"));
        (await service.GetOpenCashBreaksAsync(account.AccountId)).Should().HaveCount(2, "repeated breaks supersede the same check");

        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, date, 50000m) with { Currency = "EUR" });
        await service.ReconcileAccountAsync(new(account.AccountId, date, "ops"));
        (await service.GetOpenCashBreaksAsync(account.AccountId)).Should().HaveCount(2, "missing independent evidence cannot clear a break");

        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, date, 49000m));
        var corrected = await service.ReconcileAccountAsync(new(account.AccountId, date, "ops"));
        corrected.TotalBreaks.Should().Be(0);
        (await service.GetOpenCashBreaksAsync(account.AccountId)).Should().ContainSingle().Which.AsOfDate.Should().Be(date.AddDays(-1));
        (await service.GetReadinessAsync(account.AccountId))!.Issues
            .Single(issue => issue.Code == "account.reconciliation.breaks_open").Message.Should().StartWith("1 ");
        var history = await service.GetReconciliationResultsAsync(original.ReconciliationRunId);
        history.Single(r => r.CheckLabel == "CashBalance").IsMatch.Should().BeFalse();
        history.Single(r => r.CheckLabel == "CashBalance").SupersededByResultId.Should().NotBeNull();
        var allRuns = await service.GetReconciliationRunsAsync(account.AccountId);
        var allResults = new List<AccountReconciliationResultDto>();
        foreach (var run in allRuns)
            allResults.AddRange(await service.GetReconciliationResultsAsync(run.ReconciliationRunId));
        allResults.Should().Contain(r => r.ResolvedAt != null && !r.IsMatch);
        var queue = await ((Meridian.PortfolioRecords.Accounts.IAccountQueryService)service).ListOpenBreaksAsync(account.AccountId);
        queue.Should().ContainSingle();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, date.AddDays(-1), 49000m));
        await service.ReconcileAccountAsync(new(account.AccountId, date.AddDays(-1), "ops"));
        (await service.GetReadinessAsync(account.AccountId))!.Issues.Should()
            .NotContain(issue => issue.Code == "account.reconciliation.breaks_open");
        (await service.GetOpenBreaksAsync(account.AccountId)).Should().BeEmpty();
    }

    protected async Task Reconciliation_BatchedReadsKeepExactAccountScopeAndRetainedHistory_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var other = await service.CreateAccountAsync(MakeBankRequest());
        var date = Today();
        foreach (var owner in new[] { account, other })
        {
            await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(owner.AccountId, date, 100m));
            var batch = Guid.NewGuid();
            await service.IngestBankStatementAsync(new(batch, owner.AccountId, date, "Bank", null,
                [MakeBankLine(batch, owner.AccountId, date, 90m) with { ClosingBalance = 90m }], "ops"));
            await service.ReconcileAccountAsync(new(owner.AccountId, date, "ops"));
        }
        (await ((Meridian.PortfolioRecords.Accounts.IAccountQueryService)service).ListOpenBreaksAsync())
            .Select(item => item.AccountId).Should().Contain([account.AccountId, other.AccountId]);
        var original = (await service.GetReconciliationRunsAsync(account.AccountId)).Single();
        await service.RecordBalanceSnapshotAsync(MakeSnapshotRequest(account.AccountId, date, 90m));
        await service.ReconcileAccountAsync(new(account.AccountId, date, "ops"));

        var scoped = await service.GetReconciliationResultsForAccountsAsync([account.AccountId]);
        scoped.Should().HaveCount(2);
        scoped.Should().Contain(result => !result.IsMatch && result.SupersededByResultId != null);
        (await service.GetReconciliationResultsForAccountsAsync([account.AccountId], openOnly: true)).Should().BeEmpty();
        var both = await service.GetReconciliationResultsForAccountsAsync([account.AccountId, other.AccountId], openOnly: true);
        both.Should().ContainSingle();
        (await ((Meridian.PortfolioRecords.Accounts.IAccountQueryService)service).ListOpenBreaksAsync())
            .Select(item => item.AccountId).Should().Contain(other.AccountId).And.NotContain(account.AccountId);
        both.Single().ReconciliationRunId.Should().NotBe(original.ReconciliationRunId);
        (await service.GetReconciliationResultsForAccountsAsync([])).Should().BeEmpty();
        (await service.GetReconciliationResultsAsync(original.ReconciliationRunId)).Single().IsMatch.Should().BeFalse();
    }

    protected async Task SyncHistory_SimultaneousCorrelatedRetriesRetainSuccessWithoutRegression_Core()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest());
        var now = DateTimeOffset.UtcNow;
        var request = new RecordAccountSyncHistoryRequest(account.AccountId, "balances", AccountSyncStatusDto.Pending,
            AccountProviderLinkStatusDto.Verified, CorrelationId: " Retry-1 ", AttemptedAt: now);
        await Task.WhenAll(Enumerable.Range(0, 18).Select(i => service.RecordSyncHistoryAsync(request with
        {
            Capability = i % 2 == 0 ? "balances" : "BALANCES",
            CorrelationId = i % 2 == 0 ? "Retry-1" : "retry-1",
            Status = i % 3 == 0 ? AccountSyncStatusDto.Succeeded : AccountSyncStatusDto.Pending,
            CompletedAt = i % 3 == 0 ? now : null
        })));
        var retained = (await service.GetSyncHistoryAsync(account.AccountId, "balances")).Should().ContainSingle().Subject;
        retained.Status.Should().Be(AccountSyncStatusDto.Succeeded);
        (await service.GetSyncHistoryAsync(account.AccountId, " BALANCES ")).Should().ContainSingle()
            .Which.SyncHistoryId.Should().Be(retained.SyncHistoryId);
        var late = await service.RecordSyncHistoryAsync(request with { Status = AccountSyncStatusDto.Failed, CompletedAt = now.AddHours(1) });
        late.SyncHistoryId.Should().Be(retained.SyncHistoryId);
        late.Status.Should().Be(AccountSyncStatusDto.Succeeded);
        var pending = await service.RecordSyncHistoryAsync(request with { AttemptedAt = now.AddHours(2) });
        pending.Status.Should().Be(AccountSyncStatusDto.Succeeded);
        (await service.GetSyncHistoryAsync(account.AccountId)).Should().ContainSingle();
        await service.RecordSyncHistoryAsync(request with { Capability = "positions" });
        (await service.GetSyncHistoryAsync(account.AccountId)).Should().HaveCount(2, "capability is part of the atomic scope");
    }

    // ── Request factories ─────────────────────────────────────────────────────

    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.UtcNow);

    protected static CreateAccountRequest MakeCustodyRequest(
        Guid? fundId = null,
        string? institution = null,
        string? ledgerReference = null,
        CustodianAccountDetailsDto? details = null) =>
        MakeRequest(AccountTypeDto.Custody, fundId, institution, ledgerReference) with
        {
            CustodianDetails = details
        };

    protected static CreateAccountRequest MakeBankRequest(Guid? fundId = null) =>
        MakeRequest(AccountTypeDto.Bank, fundId);

    protected static CreateAccountRequest MakeRequest(
        AccountTypeDto accountType,
        Guid? fundId = null,
        string? institution = null,
        string? ledgerReference = null) =>
        new(
            AccountId: Guid.NewGuid(),
            AccountType: accountType,
            AccountCode: $"{accountType.ToString().ToUpperInvariant()}-{Guid.NewGuid():N}",
            DisplayName: $"{accountType} account",
            BaseCurrency: "USD",
            EffectiveFrom: DateTimeOffset.UtcNow,
            CreatedBy: "contract-tests",
            FundId: fundId,
            Institution: institution,
            LedgerReference: ledgerReference);

    private static RecordAccountBalanceSnapshotRequest MakeSnapshotRequest(
        Guid accountId, DateOnly asOfDate, decimal cashBalance) =>
        new(accountId, asOfDate, "USD", cashBalance, Source: "manual", RecordedBy: "contract-tests");

    private static IngestCustodianStatementRequest MakeCustodianStatementRequest(
        Guid accountId, DateOnly asOfDate, int lineCount)
    {
        var batchId = Guid.NewGuid();
        var lines = Enumerable.Range(0, lineCount)
            .Select(i => new CustodianPositionLineDto(
                LineId: Guid.NewGuid(),
                BatchId: batchId,
                AccountId: accountId,
                AsOfDate: asOfDate,
                Identifier: $"US03783310{i}",
                IdentifierType: "CUSIP",
                Quantity: 100m + i,
                MarketValue: 19_000.25m + i,
                Currency: "USD",
                SecurityName: $"Security {i}",
                AssetClass: "Equity",
                IsShort: false))
            .ToArray();
        return new IngestCustodianStatementRequest(
            batchId, accountId, asOfDate, CustodianName: "JPM", SourceFormat: "csv",
            Notes: null, Lines: lines, LoadedBy: "contract-tests");
    }

    private static BankStatementLineDto MakeBankLine(
        Guid batchId, Guid accountId, DateOnly transactionDate, decimal amount) =>
        new(
            LineId: Guid.NewGuid(),
            BatchId: batchId,
            AccountId: accountId,
            TransactionDate: transactionDate,
            ValueDate: transactionDate.AddDays(1),
            Amount: amount,
            Currency: "USD",
            TransactionType: amount < 0 ? "DEBIT" : "CREDIT",
            Description: "Wire transfer",
            Reference: null,
            ClosingBalance: null);

    private static RecordMarginSnapshotRequest MakeMarginRequest(Guid accountId) =>
        new(
            AccountId: accountId,
            EffectiveAt: DateTimeOffset.UtcNow,
            Currency: "USD",
            MarginType: MarginModelTypeDto.RegT);

    private static CustodianAccountDetailsDto EmptyCustodianDetails() =>
        new(null, null, null, null, null, null, null, null);

    private static BankAccountDetailsDto EmptyBankDetails() =>
        new(null, null, null, null, null, null, null, null, null, null, null);
}

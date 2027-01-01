using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.Storage.FundAccounts;
using Npgsql;
using Xunit;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

/// <summary>
/// Runs the shared fund-account behavioral contract against
/// <see cref="PostgresFundAccountService"/> backed by the real
/// <see cref="PostgresFundAccountStore"/> and PostgreSQL schema — the production
/// persistence path that previously had only DI-registration coverage. Skips at
/// discovery time when Docker and MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING are both
/// unavailable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresFundAccountServiceContractTests : FundAccountServiceContractTests, IClassFixture<FundAccountDatabaseFixture>
{
    private readonly FundAccountDatabaseFixture _fixture;

    public PostgresFundAccountServiceContractTests(FundAccountDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    protected override IFundAccountService CreateService() =>
        new PostgresFundAccountService(new PostgresFundAccountStore(_fixture.Options));

    [FundAccountDatabaseFact]
    public async Task LegacyFeedReceipt_ReconstructsOnlyImmutableSourceAuthority()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = CreateService();
        foreach (var trackedSource in new[] { true, false })
        {
            var account = await service.CreateAccountAsync(MakeBankRequest(), cts.Token);
            var date = new DateOnly(2026, 3, 24);
            var sourceId = Guid.NewGuid();
            var line = new BankStatementLineDto(Guid.NewGuid(), sourceId, account.AccountId, date, date,
                15m, "USD", "Credit", "Synthetic", "reference", null);
            var source = new IngestBankStatementRequest(sourceId, account.AccountId, date, "Bank", null,
                [line], "sync", IsTransactionFeed: true,
                RemovedFeedLineIds: trackedSource ? [] : null);
            await service.IngestBankStatementAsync(source, cts.Token);
            var expected = (await service.GetBankStatementLinesAsync(account.AccountId, ct: cts.Token)).Single();
            var retraction = new IngestBankStatementRequest(Guid.NewGuid(), account.AccountId, date, "Bank", null,
                [], "sync", IsTransactionFeed: true, RemovedFeedLineIds: [line.LineId]);
            await service.IngestBankStatementAsync(retraction, cts.Token);

            await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
            await connection.OpenAsync(cts.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE {_fixture.Options.Schema}.bank_statement_batch SET feed_delivery = jsonb_set(feed_delivery, '{{supersededLines}}', 'null'::jsonb) WHERE batch_id = @batch";
            command.Parameters.AddWithValue("batch", retraction.BatchId);
            (await command.ExecuteNonQueryAsync(cts.Token)).Should().Be(1);

            var replay = () => service.IngestBankStatementAsync(retraction, cts.Token);
            if (trackedSource)
            {
                var retained = await replay();
                retained.FeedDelivery!.SupersededLines.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);
            }
            else
            {
                await replay.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unverifiable source authority*");
            }
        }
    }

    [FundAccountDatabaseFact]
    public Task CreateAccountAsync_NewAccount_ReturnsActiveSummaryAndIsReadable() => CreateAccountAsync_NewAccount_ReturnsActiveSummaryAndIsReadable_Core();

    [FundAccountDatabaseFact]
    public Task CreateAccountAsync_DuplicateAccountId_ThrowsInvalidOperationException() => CreateAccountAsync_DuplicateAccountId_ThrowsInvalidOperationException_Core();

    [FundAccountDatabaseFact]
    public Task CreateAccountAsync_NullRequest_ThrowsArgumentNullException() => CreateAccountAsync_NullRequest_ThrowsArgumentNullException_Core();

    [FundAccountDatabaseFact]
    public Task Getters_UnknownAccount_ReturnNullOrEmpty() => Getters_UnknownAccount_ReturnNullOrEmpty_Core();

    [FundAccountDatabaseFact]
    public Task QueryAccountsAsync_ByFundIdActiveOnly_ExcludesDeactivatedAndOtherFunds() => QueryAccountsAsync_ByFundIdActiveOnly_ExcludesDeactivatedAndOtherFunds_Core();

    [FundAccountDatabaseFact]
    public Task QueryAccountsAsync_ByStrategyIdAndRunId_ReturnsExactMatches() => QueryAccountsAsync_ByStrategyIdAndRunId_ReturnsExactMatches_Core();

    [FundAccountDatabaseFact]
    public Task UpdateCustodianDetailsAsync_ActiveAccount_ReplacesAndPersistsDetails() => UpdateCustodianDetailsAsync_ActiveAccount_ReplacesAndPersistsDetails_Core();

    [FundAccountDatabaseFact]
    public Task UpdateCustodianDetailsAsync_UnknownAccount_ReturnsNull() => UpdateCustodianDetailsAsync_UnknownAccount_ReturnsNull_Core();

    [FundAccountDatabaseFact]
    public Task UpdateCustodianDetailsAsync_ClosedAccount_ThrowsAccountStatusPolicyException() => UpdateCustodianDetailsAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core();

    [FundAccountDatabaseFact]
    public Task UpdateBankDetailsAsync_SuspendedAccount_ThrowsAccountStatusPolicyException() => UpdateBankDetailsAsync_SuspendedAccount_ThrowsAccountStatusPolicyException_Core();

    [FundAccountDatabaseFact]
    public Task UpdateBankDetailsAsync_ActiveBankAccount_ReplacesAndPersistsDetails() => UpdateBankDetailsAsync_ActiveBankAccount_ReplacesAndPersistsDetails_Core();

    [FundAccountDatabaseFact]
    public Task DeactivateAccountAsync_ActiveAccount_SetsInactiveWithEffectiveTo() => DeactivateAccountAsync_ActiveAccount_SetsInactiveWithEffectiveTo_Core();

    [FundAccountDatabaseFact]
    public Task PhysicalProfile_DeactivatedAccountPreservesDatedCashAndOpenBreaks() =>
        PhysicalProfile_DeactivatedAccountPreservesDatedCashAndOpenBreaks_Core();

    [FundAccountDatabaseFact]
    public Task PhysicalProfile_ScheduledMarginCannotCreateOrClearACurrentCall() =>
        PhysicalProfile_ScheduledMarginCannotCreateOrClearACurrentCall_Core();

    [FundAccountDatabaseFact]
    public Task GetFundAccountsAsync_MixedAccountTypes_GroupsByTypeAndExcludesInactive() => GetFundAccountsAsync_MixedAccountTypes_GroupsByTypeAndExcludesInactive_Core();

    [FundAccountDatabaseFact]
    public Task RecordBalanceSnapshotAsync_ActiveAccount_PersistsMoneyFieldsExactly() => RecordBalanceSnapshotAsync_ActiveAccount_PersistsMoneyFieldsExactly_Core();

    [FundAccountDatabaseFact]
    public Task RecordBalanceSnapshotAsync_ClosedAccount_ThrowsAccountStatusPolicyException() => RecordBalanceSnapshotAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core();

    [FundAccountDatabaseFact]
    public Task GetBalanceHistoryAsync_FromToRange_FiltersInclusivelyNewestFirst() => GetBalanceHistoryAsync_FromToRange_FiltersInclusivelyNewestFirst_Core();

    [FundAccountDatabaseFact]
    public Task GetLatestBalanceSnapshotAsync_MultipleDates_ReturnsLatestAsOfDate() => GetLatestBalanceSnapshotAsync_MultipleDates_ReturnsLatestAsOfDate_Core();

    [FundAccountDatabaseFact]
    public Task IngestCustodianStatementAsync_ActiveAccount_RoundTripsPositionLines() => IngestCustodianStatementAsync_ActiveAccount_RoundTripsPositionLines_Core();

    [FundAccountDatabaseFact]
    public Task IngestCustodianStatementAsync_ReIngestingSameLines_DoesNotDuplicatePositions() => IngestCustodianStatementAsync_ReIngestingSameLines_DoesNotDuplicatePositions_Core();

    [FundAccountDatabaseFact]
    public Task IngestCustodianStatementAsync_SuspendedAccount_IsAllowed() => IngestCustodianStatementAsync_SuspendedAccount_IsAllowed_Core();

    [FundAccountDatabaseFact]
    public Task IngestCustodianStatementAsync_ClosedAccount_ThrowsAccountStatusPolicyException() => IngestCustodianStatementAsync_ClosedAccount_ThrowsAccountStatusPolicyException_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_ActiveAccount_RoundTripsStatementLines() => IngestBankStatementAsync_ActiveAccount_RoundTripsStatementLines_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_AmountFinerThanTheColumn_IsRefusedNotRounded() => IngestBankStatementAsync_AmountFinerThanTheColumn_IsRefusedNotRounded_Core();

    [FundAccountDatabaseFact]
    public Task GetBankStatementLinesAsync_FromToRange_FiltersByTransactionDate() => GetBankStatementLinesAsync_FromToRange_FiltersByTransactionDate_Core();

    [FundAccountDatabaseFact]
    public Task GetBankStatementLinesForStatementDateAsync_SelectsByHeaderAndKeepsEveryRevision() => GetBankStatementLinesForStatementDateAsync_SelectsByHeaderAndKeepsEveryRevision_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_SnapshotAndPositions_ProducesMatchedRun() => ReconcileAccountAsync_SnapshotAndPositions_ProducesMatchedRun_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_NewerReadTheBankDatedEarlier_IsComparedWithTheReadDaysStatement() => ReconcileAccountAsync_NewerReadTheBankDatedEarlier_IsComparedWithTheReadDaysStatement_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_SameDayBalances_UsesSourceSequence() => ReconcileAccountAsync_SameDayBalances_UsesSourceSequence_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_CorrectedStatement_UsesRevisionRegardlessOfArrival() => ReconcileAccountAsync_CorrectedStatement_UsesRevisionRegardlessOfArrival_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_RetainedBatchCannotReplaceLineIdentity() => IngestBankStatementAsync_RetainedBatchCannotReplaceLineIdentity_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_TransactionFeedBatches_AreAdditiveAndSupersedeByLineIdentity() => IngestBankStatementAsync_TransactionFeedBatches_AreAdditiveAndSupersedeByLineIdentity_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_ReplayingRetractedFeedDelivery_PreservesLaterEvidence() => IngestBankStatementAsync_ReplayingRetractedFeedDelivery_PreservesLaterEvidence_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_TransactionFeedRedelivery_MovesItsHeaderDate() => IngestBankStatementAsync_TransactionFeedRedelivery_MovesItsHeaderDate_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_TransactionFeedRedeliveryInAnotherOrder_ReassignsItsOrdinals() => IngestBankStatementAsync_TransactionFeedRedeliveryInAnotherOrder_ReassignsItsOrdinals_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_CashDivergingFromBankClosingBalance_ProducesCashBreak() => ReconcileAccountAsync_CashDivergingFromBankClosingBalance_ProducesCashBreak_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_SnapshotWithoutIndependentEvidence_ReportsUnverifiedNotMatched() => ReconcileAccountAsync_SnapshotWithoutIndependentEvidence_ReportsUnverifiedNotMatched_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_PositionCountDivergingFromDeclaredLineCount_ProducesPositionBreak() => ReconcileAccountAsync_PositionCountDivergingFromDeclaredLineCount_ProducesPositionBreak_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_MixedBreaks_RetainsOnlyCashInMonetaryTotal() => ReconcileAccountAsync_MixedBreaks_RetainsOnlyCashInMonetaryTotal_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_DivergentBrokerageSyncCash_ProducesContinuityBreak() => ReconcileAccountAsync_DivergentBrokerageSyncCash_ProducesContinuityBreak_Core();

    [FundAccountDatabaseFact]
    public Task GetOpenBreaksAsync_ContinuityOnlyBreak_ReturnsNoCashOrPositionBreaks() => GetOpenBreaksAsync_ContinuityOnlyBreak_ReturnsNoCashOrPositionBreaks_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_BlankCapability_ThrowsArgumentException() => RecordSyncHistoryAsync_BlankCapability_ThrowsArgumentException_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_FailedWithoutFailureKind_NormalizesToUnknown() => RecordSyncHistoryAsync_FailedWithoutFailureKind_NormalizesToUnknown_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_SucceededWithFailureKind_ForcesFailureKindNone() => RecordSyncHistoryAsync_SucceededWithFailureKind_ForcesFailureKindNone_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_MessyWarnings_TrimsAndDeduplicates() => RecordSyncHistoryAsync_MessyWarnings_TrimsAndDeduplicates_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_SameCapabilityAndCorrelation_ReusesEntryInsteadOfAppending() => RecordSyncHistoryAsync_SameCapabilityAndCorrelation_ReusesEntryInsteadOfAppending_Core();

    [FundAccountDatabaseFact]
    public Task GetSyncHistoryAsync_CapabilityFilter_MatchesCaseInsensitively() => GetSyncHistoryAsync_CapabilityFilter_MatchesCaseInsensitively_Core();

    [FundAccountDatabaseFact]
    public Task GetLatestSyncHistoryAsync_MultipleAttempts_ReturnsMostRecent() => GetLatestSyncHistoryAsync_MultipleAttempts_ReturnsMostRecent_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_HealthyLinkedAccount_IsReadyWithNoIssues() => GetReadinessAsync_HealthyLinkedAccount_IsReadyWithNoIssues_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_NoSyncNoLedgerReference_FlagsNeverRunAndLedgerMapping() => GetReadinessAsync_NoSyncNoLedgerReference_FlagsNeverRunAndLedgerMapping_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_MarginAccountWithoutSnapshot_FlagsCriticalMarginIssue() => GetReadinessAsync_MarginAccountWithoutSnapshot_FlagsCriticalMarginIssue_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_UnsafeMarginSnapshot_RetainsRiskAndEvidence() => GetReadinessAsync_UnsafeMarginSnapshot_RetainsRiskAndEvidence_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_LowercaseCurrency_NormalizesToUppercase() => RecordMarginSnapshotAsync_LowercaseCurrency_NormalizesToUppercase_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_BlankCurrency_ThrowsArgumentException() => RecordMarginSnapshotAsync_BlankCurrency_ThrowsArgumentException_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_SameCorrelationSameEffectiveAt_ReplacesSnapshot() => RecordMarginSnapshotAsync_SameCorrelationSameEffectiveAt_ReplacesSnapshot_Core();

    [FundAccountDatabaseFact]
    public Task GetLatestMarginSnapshotAsync_MultipleEffectiveTimes_ReturnsLatest() => GetLatestMarginSnapshotAsync_MultipleEffectiveTimes_ReturnsLatest_Core();

    [FundAccountDatabaseFact]
    public Task RecordSyncHistoryAsync_PreCancelledToken_ThrowsOperationCanceled() => RecordSyncHistoryAsync_PreCancelledToken_ThrowsOperationCanceled_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_PreCancelledToken_ThrowsOperationCanceled() => RecordMarginSnapshotAsync_PreCancelledToken_ThrowsOperationCanceled_Core();

    [FundAccountDatabaseFact]
    public Task RecordBalanceSnapshotAsync_PreservesAccountFundOwnership() => RecordBalanceSnapshotAsync_PreservesAccountFundOwnership_Core();

    [FundAccountDatabaseFact]
    public Task ClosedAccount_ExplicitBackfillRecordsHistoricalEvidence() => ClosedAccount_ExplicitBackfillRecordsHistoricalEvidence_Core();

    [FundAccountDatabaseFact]
    public Task IngestCustodianStatementAsync_InvalidLineLineageRejectsEntireBatch() => IngestCustodianStatementAsync_InvalidLineLineageRejectsEntireBatch_Core();

    [FundAccountDatabaseFact]
    public async Task PenceLinesRetainedByAnEarlierVersion_CanBeSentAgainUnchanged()
    {
        var service = CreateService();
        var account = await service.CreateAccountAsync(MakeBankRequest() with { BaseCurrency = "GBP" });
        var date = new DateOnly(2026, 3, 24);
        var id = Guid.NewGuid();
        var line = new BankStatementLineDto(Guid.NewGuid(), id, account.AccountId, date, date, 250m, "GBp", "Credit", "Synthetic",
            "reference", 250m, 1, 1, date);
        await new PostgresFundAccountStore(_fixture.Options).InsertBankStatementBatchAsync(
            new(id, account.AccountId, date, "Bank", 1, DateTimeOffset.UnixEpoch, "tests", 1), [line]);
        var request = new IngestBankStatementRequest(id, account.AccountId, date, "Bank", null, [line], "tests");

        (await service.IngestBankStatementAsync(request)).BatchId.Should().Be(id);
        var changed = () => service.IngestBankStatementAsync(request with { Lines = [line with { Amount = 251m }] });

        await changed.Should().ThrowAsync<ArgumentException>();
        (await service.GetBankStatementLinesAsync(account.AccountId)).Single().Amount.Should().Be(250m);
    }

    [FundAccountDatabaseFact]
    public Task PenceStatedAsAnAccountAmount_IsRefusedAndNothingIsRetained() =>
        PenceStatedAsAnAccountAmount_IsRefusedAndNothingIsRetained_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_InvalidLineLineageRejectsEntireBatch() => IngestBankStatementAsync_InvalidLineLineageRejectsEntireBatch_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_ForeignCurrencySyncCannotVerifyOrBreakCashContinuity() => ReconcileAccountAsync_ForeignCurrencySyncCannotVerifyOrBreakCashContinuity_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_UsesLatestSyncInInternalSnapshotCurrency() => ReconcileAccountAsync_UsesLatestSyncInInternalSnapshotCurrency_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_UnavailableAccountCannotBeReady() => GetReadinessAsync_UnavailableAccountCannotBeReady_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_IncompleteSyncCannotBeReady() => GetReadinessAsync_IncompleteSyncCannotBeReady_Core();

    [FundAccountDatabaseFact]
    public Task GetReadinessAsync_UnavailableProviderSyncCannotBeReady() => GetReadinessAsync_UnavailableProviderSyncCannotBeReady_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_SameCorrelationCorrectedEffectiveTime_PreservesIdentity() => RecordMarginSnapshotAsync_SameCorrelationCorrectedEffectiveTime_PreservesIdentity_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_CorrectedEffectiveTimeAlreadyOccupied_RejectsWithoutReplacing() => RecordMarginSnapshotAsync_CorrectedEffectiveTimeAlreadyOccupied_RejectsWithoutReplacing_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_DifferentCorrelationAtSameTime_RejectsWithoutReplacing() => RecordMarginSnapshotAsync_DifferentCorrelationAtSameTime_RejectsWithoutReplacing_Core();

    [FundAccountDatabaseFact]
    public Task RecordMarginSnapshotAsync_ConcurrentDifferentCorrelationsAtSameTime_RetainsOne() => RecordMarginSnapshotAsync_ConcurrentDifferentCorrelationsAtSameTime_RetainsOne_Core();

    [FundAccountDatabaseFact]
    public async Task RecordMarginSnapshotAsync_ConcurrentSameCorrelationFirstDeliveries_ConvergeOnRetainedIdentity()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new PostgresFundAccountStore(_fixture.Options);
        var account = await new PostgresFundAccountService(store)
            .CreateAccountAsync(MakeRequest(AccountTypeDto.Margin), cts.Token);
        // Both deliveries must finish their correlation lookup (and see no snapshot) before either writes.
        var barrierStore = DispatchProxy.Create<IFundAccountStore, MarginLookupBarrierStore>();
        ((MarginLookupBarrierStore)(object)barrierStore).Configure(store, participants: 2);
        var service = new PostgresFundAccountService(barrierStore);
        var request = new RecordMarginSnapshotRequest(
            account.AccountId, new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero), "USD", MarginModelTypeDto.RegT)
        {
            CorrelationId = "retried-margin",
            ExcessLiquidity = 10_000m
        };

        var results = await Task.WhenAll(
            service.RecordMarginSnapshotAsync(request, cts.Token),
            service.RecordMarginSnapshotAsync(request with { CorrelationId = "RETRIED-MARGIN", ExcessLiquidity = 12_500m }, cts.Token));

        results[1].MarginSnapshotId.Should().Be(results[0].MarginSnapshotId,
            "a correlated retry converges on the retained snapshot instead of being rejected as a different snapshot");
        var retained = (await store.GetMarginSnapshotsAsync(account.AccountId, cts.Token)).Should().ContainSingle().Subject;
        retained.MarginSnapshotId.Should().Be(results[0].MarginSnapshotId);
        retained.ExcessLiquidity.Should().BeOneOf(10_000m, 12_500m);
    }

    /// <summary>Forwards every store call and holds margin-snapshot lookups until all participants have read.</summary>
    public class MarginLookupBarrierStore : DispatchProxy
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IFundAccountStore _inner = null!;
        private int _participants;
        private int _arrived;

        internal void Configure(IFundAccountStore inner, int participants)
        {
            _inner = inner;
            _participants = participants;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var result = targetMethod.Invoke(_inner, args);
            return targetMethod.Name == nameof(IFundAccountStore.GetMarginSnapshotsAsync)
                ? HoldUntilAllHaveReadAsync((Task<IReadOnlyList<MarginSnapshotDto>>)result!)
                : result;
        }

        private async Task<IReadOnlyList<MarginSnapshotDto>> HoldUntilAllHaveReadAsync(Task<IReadOnlyList<MarginSnapshotDto>> read)
        {
            var snapshots = await read.ConfigureAwait(false);
            if (Interlocked.Increment(ref _arrived) >= _participants)
                _released.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return snapshots;
        }
    }

    [FundAccountDatabaseFact]
    public Task IngestStatements_ReusedIdentityAcrossAccounts_RejectsWithoutWriting() => IngestStatements_ReusedIdentityAcrossAccounts_RejectsWithoutWriting_Core();

    [FundAccountDatabaseFact]
    public Task IngestBankStatementAsync_FeedReceiptFreezesSupersededAuthority() => IngestBankStatementAsync_FeedReceiptFreezesSupersededAuthority_Core();
    [FundAccountDatabaseFact]
    public Task Reconciliation_CorrectedEvidenceClearsOnlyMatchingActiveScopeAndRetainsHistory()
        => Reconciliation_CorrectedEvidenceClearsOnlyMatchingActiveScopeAndRetainsHistory_Core();

    [FundAccountDatabaseFact]
    public Task SyncHistory_SimultaneousCorrelatedRetriesRetainSuccessWithoutRegression()
        => SyncHistory_SimultaneousCorrelatedRetriesRetainSuccessWithoutRegression_Core();
    [FundAccountDatabaseFact]
    public Task Reconciliation_BatchedReadsKeepExactAccountScopeAndRetainedHistory()
        => Reconciliation_BatchedReadsKeepExactAccountScopeAndRetainedHistory_Core();

    [FundAccountDatabaseFact]
    public Task RecordStatementTieOutAsync_KeepsBreaksOpenUntilTheSameDateAgrees()
        => RecordStatementTieOutAsync_KeepsBreaksOpenUntilTheSameDateAgrees_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_AcceptedFullRevisionDoesNotUnionRetainedHoldings()
        => ReconcileAccountAsync_AcceptedFullRevisionDoesNotUnionRetainedHoldings_Core();

    [FundAccountDatabaseFact]
    public Task GetCustodianPositionsAsync_CurrentRevisionPreservesExactDateAccountAndRetryScope()
        => GetCustodianPositionsAsync_CurrentRevisionPreservesExactDateAccountAndRetryScope_Core();

    [FundAccountDatabaseFact]
    public Task ReconcileAccountAsync_InvalidCanonicalFullStateCannotFallbackToLegacyHoldings()
        => ReconcileAccountAsync_InvalidCanonicalFullStateCannotFallbackToLegacyHoldings_Core();
}

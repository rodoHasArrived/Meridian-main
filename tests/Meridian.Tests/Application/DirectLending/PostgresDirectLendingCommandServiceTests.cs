using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.FinancialOperations.Ledger;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Application.DirectLending;

public sealed partial class PostgresDirectLendingCommandServiceTests
{
    [Fact]
    public async Task PrincipalRetry_CommittedBeforeStateLoad_ReturnsRetainedState()
    {
        var loanId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var date = new DateOnly(2026, 3, 24);
        var request = new ApplyPrincipalPaymentRequest(500_000m, date, "wire");
        var servicing = BuildServicing(loanId) with
        {
            Balances = BuildServicing(loanId).Balances with { PrincipalOutstanding = 0m }
        };
        var state = new PersistedDirectLendingState(loanId, 8, BuildContract(loanId), servicing);
        var history = new[]
        {
            new LoanEventLineageDto(Guid.NewGuid(), 8, "loan.principal-payment-applied", 1, date,
                DateTimeOffset.UtcNow, """{"requestedAmount":500000,"effectiveDate":"2026-03-24","externalRef":"wire"}""",
                null, null, commandId, "test", false)
        };
        var query = Substitute.For<IDirectLendingQueryService>();
        var loaded = false;
        query.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            loaded = true;
            return state;
        });
        query.GetHistoryAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(_ => loaded ? history : Array.Empty<LoanEventLineageDto>());
        var service = new PostgresDirectLendingCommandService(
            Substitute.For<IDirectLendingStateStore>(), Substitute.For<IDirectLendingOperationsStore>(), query,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions());

        var result = await service.ApplyPrincipalPaymentAsync(loanId, request,
            new DirectLendingCommandMetadataDto(commandId, null, null, "test", false));

        result.IsSuccess.Should().BeTrue();
        result.Value!.Balances.PrincipalOutstanding.Should().Be(0m);
    }

    [Fact]
    public async Task RefundRetry_CommittedBeforeDuplicateCheck_ReturnsRetainedState()
    {
        var loanId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var date = new DateOnly(2026, 3, 24);
        var request = new RefundUnappliedCashRequest(1m, date, "refund");
        var initial = BuildServicing(loanId);
        initial = initial with { Balances = initial.Balances with { UnappliedCash = 1m } };
        var committed = initial with { Balances = initial.Balances with { UnappliedCash = 0m } };
        var originalState = new PersistedDirectLendingState(loanId, 7, BuildContract(loanId), initial);
        var committedState = new PersistedDirectLendingState(loanId, 8, BuildContract(loanId), committed);
        var eventId = Guid.NewGuid();
        var history = new[]
        {
            new LoanEventLineageDto(eventId, 8, "loan.unapplied-cash-refunded", 1, date, DateTimeOffset.UtcNow,
                """{"amount":1,"effectiveDate":"2026-03-24","externalRef":"refund"}""",
                null, null, commandId, "test", false)
        };
        var query = Substitute.For<IDirectLendingQueryService>();
        var completed = false;
        query.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>()).Returns(_ => completed ? committedState : originalState);
        query.GetHistoryAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(_ => completed ? history : Array.Empty<LoanEventLineageDto>());
        var operations = Substitute.For<IDirectLendingOperationsStore>();
        operations.GetCashTransactionsAsync(loanId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            completed = true;
            return new[]
            {
                new CashTransactionDto(Guid.NewGuid(), loanId, "UnappliedCashRefund", date, date, date, 1m,
                    CurrencyCode.USD, "refund", eventId, DateTimeOffset.UtcNow, false)
            };
        });
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var service = new PostgresDirectLendingCommandService(
            stateStore, operations, query,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions());

        var result = await service.RefundUnappliedCashAsync(loanId, request,
            new DirectLendingCommandMetadataDto(commandId, null, null, "test", false));

        result.IsSuccess.Should().BeTrue();
        result.Value!.Balances.UnappliedCash.Should().Be(0m);
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(default, default, default, default!, default!,
            default!, default, default, default!, default!, default, default, default, default);
    }

    [Theory]
    [InlineData("loan.drawdown-booked", "{\"amount\":1000}")]
    [InlineData("loan.daily-accrual-posted", "{\"interestAmount\":10}")]
    [InlineData("loan.principal-payment-applied", "{\"amount\":1000}")]
    [InlineData("loan.daily-accrual-reversed", "{\"interestAmount\":10}")]
    public async Task LoanProjection_PreservesTypedCurrencyAcrossLineReconstruction(string eventType, string json)
    {
        var loanId = Guid.NewGuid();
        using var payload = JsonDocument.Parse(json);
        var projector = new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService());
        var writes = await projector.ProjectAsync(loanId, BuildContract(loanId), eventType,
            new DateOnly(2026, 3, 24), payload, Guid.NewGuid(), new(null, null, Guid.NewGuid(), "synthetic", false), default);

        var journal = writes.Should().ContainSingle().Subject.Entry;
        journal.IsBalanced.Should().BeTrue();
        journal.Lines.Should().OnlyContain(line => line.Currency != null &&
            line.Currency.TransactionCurrency == "USD" && line.Currency.FunctionalCurrency == "USD" &&
            line.Currency.FxRateToFunctional == 1m && line.Currency.TransactionDebit == line.Debit &&
            line.Currency.TransactionCredit == line.Credit);
    }

    [Fact]
    public async Task ConfiguredLoanProjection_UsesPinnedChartRetainedOwnerAndExactCustomBookPolicy()
    {
        var loanId = Guid.NewGuid();
        var store = BuildLedgerJournalStore();
        var period = (await store.ListPeriodsAsync()).Single();
        var bookId = period.LedgerBookId!.Value;
        store.ListPeriodsAsync(bookId, null, null, null, Arg.Any<CancellationToken>()).Returns([period]);
        var book = new LedgerBookRecord(
            bookId, "synthetic-entity", Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Synthetic USD book", "USD",
            period.OpenedAt, period.OpenedAt, AccountingBasis: AccountingBasisKindDto.Gaap,
            AccountingPolicyId: "synthetic-loan-book-policy", AccountingPolicyVersion: "v7");
        store.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(book);
        var policies = new AccountingPolicyService();
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(book.AccountingBasis,
            book.AccountingPolicyId, book.AccountingPolicyVersion, "Synthetic scoped loan book policy", new(2026, 1, 1),
            FundProfileId: book.FundProfileId, FundStructureNodeId: book.FundStructureNodeId));
        await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(book.AccountingBasis,
            book.AccountingPolicyId, "v8", "Later default must not replace the book's pinned version", new(2026, 2, 1),
            IsDefault: true, FundProfileId: book.FundProfileId, FundStructureNodeId: book.FundStructureNodeId));
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        var caller = Substitute.For<IFundScopeTenantAccessor>();
        caller.ResolveCallerTenant().Returns("synthetic-tenant");
        owners.ResolveAsync("synthetic-entity", Arg.Any<CancellationToken>())
            .Returns(new FundProfileOwnership("synthetic-entity", "synthetic-tenant", "synthetic-company"));
        var resolver = Substitute.For<IConfiguredLedgerAccountResolver>();
        resolver.ResolveAsync(Arg.Any<ConfiguredLedgerAccountRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<ConfiguredLedgerAccountRequestDto>();
                return new ChartOfAccountsNodeDto(request.AccountPath, request.AccountPath,
                    request.AccountPath == "Assets:Cash" ? "Cash" : "Loan Principal", request.ExpectedAccountType)
                { AccountCode = request.AccountPath == "Assets:Cash" ? "1000" : "1500" };
            });
        var options = new DirectLendingOptions
        {
            LedgerBookId = bookId,
            LedgerChartMappingRevision = "approved-chart-v1",
            LedgerAccountPaths = new(StringComparer.OrdinalIgnoreCase)
            {
                ["LoanPrincipal"] = "Assets:Loans",
                ["Cash"] = "Assets:Cash"
            }
        };
        using var payload = JsonDocument.Parse("{\"amount\":1000}");
        var projector = new LoanAccountingProjector(store, policies,
            BuildSecurityMasterQueryService(), options, resolver, owners, caller);

        var writes = await projector.ProjectAsync(loanId, BuildContract(loanId), "loan.drawdown-booked",
            new DateOnly(2026, 3, 24), payload, Guid.NewGuid(), new(null, null, Guid.NewGuid(), "synthetic", false), default);

        writes.Single().Entry.Lines.Select(line => line.Account.Name).Should().Equal("Loan Principal", "Cash");
        writes.Single().Entry.Lines.Select(line => line.ChartAccount).Should().Equal(
            new LedgerAccountChartReference("Assets:Loans", "approved-chart-v1", "1500"),
            new LedgerAccountChartReference("Assets:Cash", "approved-chart-v1", "1000"));
        writes.Single().AccountingBasis.Should().Be(AccountingBasisKindDto.Gaap);
        writes.Single().AccountingPolicyId.Should().Be(book.AccountingPolicyId);
        writes.Single().AccountingPolicyVersion.Should().Be(book.AccountingPolicyVersion);
        await resolver.Received(2).ResolveAsync(Arg.Is<ConfiguredLedgerAccountRequestDto>(request =>
            request.TenantId == "synthetic-tenant" && request.CompanyId == "synthetic-company" &&
            request.LedgerBookId == bookId && request.ConfigurationVersion == "approved-chart-v1"), Arg.Any<CancellationToken>());
        options.LedgerAccountPaths.Remove("Cash");
        await FluentActions.Awaiting(() => projector.ProjectAsync(loanId, BuildContract(loanId), "loan.drawdown-booked",
            new DateOnly(2026, 3, 24), payload, Guid.NewGuid(), new(null, null, Guid.NewGuid(), "synthetic", false), default))
            .Should().ThrowAsync<LedgerValidationException>().WithMessage("*No configured chart mapping*");
        options.LedgerAccountPaths["Cash"] = "Assets:Cash";
        caller.ResolveCallerTenant().Returns("other-tenant");
        await FluentActions.Awaiting(() => projector.ProjectAsync(loanId, BuildContract(loanId), "loan.drawdown-booked",
            new DateOnly(2026, 3, 24), payload, Guid.NewGuid(), new(null, null, Guid.NewGuid(), "synthetic", false), default))
            .Should().ThrowAsync<LedgerValidationException>().WithMessage("*outside the caller's tenant*");
    }

    [Fact]
    public async Task ServiceFacade_DerivedRuns_PreserveRetryMetadata()
    {
        var loanId = Guid.NewGuid();
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "test", false);
        var commands = Substitute.For<IDirectLendingCommandService>();
        commands.RequestProjectionAsync(loanId, null, metadata, Arg.Any<CancellationToken>())
            .Returns(DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.NotFound, "Missing loan"));
        commands.ReconcileAsync(loanId, metadata, Arg.Any<CancellationToken>())
            .Returns(DirectLendingCommandResult<ReconciliationRunDto>.Failure(DirectLendingErrorCode.NotFound, "Missing loan"));
        var service = new PostgresDirectLendingService(commands, Substitute.For<IDirectLendingQueryService>());
        var projection = () => service.RequestProjectionAsync(loanId, metadata: metadata);
        await projection.Should().ThrowAsync<DirectLendingCommandException>();
        var reconciliation = () => service.ReconcileAsync(loanId, metadata: metadata);
        await reconciliation.Should().ThrowAsync<DirectLendingCommandException>();
        await commands.Received(1).RequestProjectionAsync(loanId, null, metadata, Arg.Any<CancellationToken>());
        await commands.Received(1).ReconcileAsync(loanId, metadata, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RequestProjectionAsync_RetryAfterPublicationFailure_RetainsCommittedRunAndFlows()
    {
        var loanId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var contract = BuildContract(loanId);
        var runs = new List<ProjectionRunDto>();
        var savedFlows = new Dictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>>();
        var operations = Substitute.For<IDirectLendingOperationsStore>();
        operations.GetProjectionRunsAsync(loanId, Arg.Any<CancellationToken>()).Returns(_ => runs.ToArray());
        operations.GetProjectedCashFlowsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => savedFlows[call.ArgAt<Guid>(0)]);
        operations.GetCashTransactionsAsync(loanId, Arg.Any<CancellationToken>()).Returns([]);
        operations.GetReconciliationRunsAsync(loanId, Arg.Any<CancellationToken>()).Returns([]);
        operations.SaveProjectionRunAsync(Arg.Any<ProjectionRunDto>(), Arg.Any<IReadOnlyList<ProjectedCashFlowDto>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var run = call.ArgAt<ProjectionRunDto>(0);
                if (runs.Any(existing => existing.ProjectionRunId == run.ProjectionRunId))
                    return runs.Single(existing => existing.ProjectionRunId == run.ProjectionRunId);
                runs.Add(run);
                savedFlows.Add(run.ProjectionRunId, call.ArgAt<IReadOnlyList<ProjectedCashFlowDto>>(1));
                return run;
            });
        var query = Substitute.For<IDirectLendingQueryService>();
        query.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, BuildServicing(loanId)));
        query.GetHistoryAsync(loanId, Arg.Any<CancellationToken>()).Returns([
            new LoanEventLineageDto(Guid.NewGuid(), 7, "loan.daily-accrual-posted", 3,
                new DateOnly(2026, 3, 24), DateTimeOffset.UtcNow, "{}", null, null, commandId, "test", false)]);
        var assetOperations = Substitute.For<IAssetOperationsCommandService>();
        var publications = 0;
        assetOperations.UpsertProjectionAsync(Arg.Any<AssetOperationsProjectionDto>(),
                Arg.Any<AssetOperationsWriteApprovalDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++publications == 1)
                    throw new IOException("publication failed after run commit");
                var projection = call.ArgAt<AssetOperationsProjectionDto>(0);
                return new AssetOperationsDetailDto(projection.Subject, projection.TermsHistory,
                    projection.LifecycleEvents, projection.CashFlowProjectionRuns, projection.ProjectedCashFlows,
                    projection.ActualActivity, projection.ReconciliationRuns, projection.ReconciliationResults,
                    projection.LedgerProjections, projection.Readiness, projection.WorkflowAudit);
            });
        PostgresDirectLendingCommandService CreateService() => new(Substitute.For<IDirectLendingStateStore>(),
            operations, query, new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions(), assetOperations);
        var metadata = new DirectLendingCommandMetadataDto(commandId, null, null, "test", true);
        var accepted = await CreateService().RequestProjectionAsync(loanId, new DateOnly(2026, 6, 30), metadata);
        accepted.IsSuccess.Should().BeTrue();
        publications.Should().Be(0, "committed requests leave publication to the durable worker");
        await FluentActions.Awaiting(() => CreateService().PublishAssetOperationsAsync(loanId, metadata))
            .Should().ThrowAsync<IOException>();
        var committed = runs.Should().ContainSingle().Subject;
        var committedFlowIds = savedFlows[committed.ProjectionRunId].Select(flow => flow.ProjectedCashFlowId).ToArray();

        var retried = await CreateService().RequestProjectionAsync(loanId, new DateOnly(2026, 6, 30), metadata);

        retried.IsSuccess.Should().BeTrue();
        retried.Value!.ProjectionRunId.Should().Be(committed.ProjectionRunId);
        runs.Should().ContainSingle("publication retry must reuse the committed projection");
        savedFlows[committed.ProjectionRunId].Select(flow => flow.ProjectedCashFlowId).Should().Equal(committedFlowIds);
        publications.Should().Be(1, "request retries must not publish synchronously");
        (await CreateService().PublishAssetOperationsAsync(loanId, metadata)).IsSuccess.Should().BeTrue();
        publications.Should().Be(2);
    }

    [Fact]
    public async Task PublicationWorker_PublishesCommittedSecurityMasterBackedAssetOperationsProjection()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var commandId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var contract = BuildContract(loanId);
        var servicing = BuildServicing(loanId);
        AssetOperationsProjectionDto? capturedProjection = null;
        AssetOperationsWriteApprovalDto? capturedApproval = null;

        ProjectionRunDto? committedRun = null;
        IReadOnlyList<ProjectedCashFlowDto> committedFlows = [];
        var operationsStore = Substitute.For<IDirectLendingOperationsStore>();
        operationsStore.GetProjectionRunsAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(_ => committedRun is null ? [] : new[] { committedRun });
        operationsStore.GetProjectedCashFlowsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => committedFlows);
        operationsStore.SaveProjectionRunAsync(
                Arg.Any<ProjectionRunDto>(),
                Arg.Any<IReadOnlyList<ProjectedCashFlowDto>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                committedRun = call.ArgAt<ProjectionRunDto>(0);
                committedFlows = call.ArgAt<IReadOnlyList<ProjectedCashFlowDto>>(1);
                return committedRun;
            });
        operationsStore.GetCashTransactionsAsync(loanId, Arg.Any<CancellationToken>())
            .Returns([]);
        operationsStore.GetReconciliationRunsAsync(loanId, Arg.Any<CancellationToken>())
            .Returns([]);

        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));
        queryService.GetHistoryAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(
            [
                new LoanEventLineageDto(
                    Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
                    7,
                    "loan.daily-accrual-posted",
                    3,
                    new DateOnly(2026, 3, 24),
                    DateTimeOffset.Parse("2026-03-24T00:00:00Z"),
                    "{}",
                    null,
                    null,
                    commandId,
                    "unit-test",
                    false)
            ]);

        var assetOperations = Substitute.For<IAssetOperationsCommandService>();
        assetOperations.UpsertProjectionAsync(
                Arg.Any<AssetOperationsProjectionDto>(),
                Arg.Any<AssetOperationsWriteApprovalDto>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedProjection = call.ArgAt<AssetOperationsProjectionDto>(0);
                capturedApproval = call.ArgAt<AssetOperationsWriteApprovalDto>(1);
                return Task.FromResult(new AssetOperationsDetailDto(
                    capturedProjection.Subject,
                    capturedProjection.TermsHistory,
                    capturedProjection.LifecycleEvents,
                    capturedProjection.CashFlowProjectionRuns,
                    capturedProjection.ProjectedCashFlows,
                    capturedProjection.ActualActivity,
                    capturedProjection.ReconciliationRuns,
                    capturedProjection.ReconciliationResults,
                    capturedProjection.LedgerProjections,
                    capturedProjection.Readiness,
                    capturedProjection.WorkflowAudit));
            });

        var service = new PostgresDirectLendingCommandService(
            Substitute.For<IDirectLendingStateStore>(),
            operationsStore,
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 },
            assetOperations);

        var result = await service.RequestProjectionAsync(
            loanId,
            new DateOnly(2026, 6, 30),
            new DirectLendingCommandMetadataDto(commandId, null, null, "unit-test", false));

        result.IsSuccess.Should().BeTrue();
        capturedProjection.Should().BeNull("publication is not part of the request response");
        (await service.PublishAssetOperationsAsync(loanId,
            new DirectLendingCommandMetadataDto(commandId, null, null, "unit-test", true))).IsSuccess.Should().BeTrue();
        capturedProjection.Should().NotBeNull();
        capturedProjection!.Subject.SecurityId.Should().Be(Guid.Parse("99999999-9999-9999-9999-999999999999"));
        capturedProjection.Subject.AssetClass.Should().Be("DirectLoan");
        capturedProjection.ProjectedCashFlows.Should().Contain(static flow => flow.FlowType == "Interest");
        capturedProjection.LedgerProjections.Should().ContainSingle(static row => row.SourceDomain == "LoanAccountingProjector");
        capturedApproval.Should().NotBeNull();
        capturedApproval!.ApprovalReference.Should().Be(commandId.ToString("D"));
        capturedApproval.Actor.Should().Be("unit-test");
    }

    [Fact]
    public async Task PostDailyAccrualAsync_PassesProjectedLedgerEntriesToStateStoreWithEventLineage()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var commandId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var correlationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var contract = BuildContract(loanId);
        var servicing = BuildServicing(loanId);
        IReadOnlyList<LedgerJournalEntryWrite>? capturedLedgerEntries = null;
        Guid capturedEventId = Guid.Empty;

        var stateStore = Substitute.For<IDirectLendingStateStore>();
        stateStore.SaveAsync(
                loanId,
                expectedVersion: 7,
                nextVersion: 8,
                Arg.Any<LoanContractDetailDto>(),
                Arg.Any<LoanServicingStateDto>(),
                eventType: "loan.daily-accrual-posted",
                eventSchemaVersion: 3,
                effectiveDate: new DateOnly(2026, 3, 24),
                Arg.Any<JsonDocument>(),
                Arg.Any<DirectLendingEventWriteMetadata>(),
                Arg.Any<DirectLendingPersistenceBatch?>(),
                Arg.Any<IReadOnlyList<LedgerJournalEntryWrite>?>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(call =>
            {
                capturedLedgerEntries = call.ArgAt<IReadOnlyList<LedgerJournalEntryWrite>?>(11);
                capturedEventId = call.ArgAt<Guid>(12);
            });

        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));

        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var result = await service.PostDailyAccrualAsync(
            loanId,
            new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)),
            new DirectLendingCommandMetadataDto(
                CommandId: commandId,
                CorrelationId: correlationId,
                CausationId: null,
                SourceSystem: "unit-test",
                ReplayFlag: false));

        result.IsSuccess.Should().BeTrue();
        capturedEventId.Should().NotBeEmpty();
        capturedLedgerEntries.Should().ContainSingle();
        var write = capturedLedgerEntries![0];
        write.AggregateId.Should().Be(loanId);
        write.SourceEventId.Should().Be(capturedEventId);
        write.CommandId.Should().Be(commandId);
        write.CorrelationId.Should().Be(correlationId);
        write.PostingKind.Should().Be(LedgerPostingKindDto.Originating);
        write.Entry.IsBalanced.Should().BeTrue();
        write.Entry.Metadata.Symbol.Should().Be("NWTERM26");
        write.Entry.Metadata.SecurityId.Should().Be(Guid.Parse("99999999-9999-9999-9999-999999999999"));
        write.Entry.Metadata.Tags.Should().ContainKey("sourceEventId")
            .WhoseValue.Should().Be(capturedEventId.ToString("D"));
        write.Entry.Metadata.Tags.Should().ContainKey("securityMasterProvenance")
            .WhoseValue.Should().Contain("server-resolved:true");
        write.Entry.Metadata.Tags.Should().ContainKey("securityMasterLineage")
            .WhoseValue.Should().Contain("ledger-map:direct-lending:NWTERM26");
        write.Entry.Metadata.EffectiveDate.Should().Be(new DateOnly(2026, 3, 24));
        write.Entry.Metadata.IdempotencyKey.Should().Be($"direct-lending:{loanId:N}:loan.daily-accrual-posted:{capturedEventId:N}");
        write.Entry.Metadata.EvidenceReferences.Should().ContainSingle(evidence =>
            evidence.Uri == $"direct-lending://events/{capturedEventId:D}" &&
            evidence.Kind == AccountingPostingEvidenceKindDto.Source.ToString());
        write.PostingCommand.Should().NotBeNull();
        write.PostingCommand!.CommandId.Should().Be(commandId);
        write.PostingCommand.AggregateId.Should().Be(loanId);
        write.PostingCommand.PeriodId.Should().NotBeEmpty();
        write.LedgerBookId.Should().Be(Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"));
        write.PostingCommand.LedgerBookId.Should().Be(Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"));
        write.PostingCommand.SourceEventId.Should().Be(capturedEventId);
        write.PostingCommand.CorrelationId.Should().Be(correlationId);
        write.PostingCommand.IdempotencyKey.Should().Be($"direct-lending:{loanId:N}:loan.daily-accrual-posted:{capturedEventId:N}");
        write.PostingCommand.ApprovalState.Should().Be(AccountingPostingApprovalStateDto.NotRequired);
        write.PostingCommand.Evidence.Should().ContainSingle(evidence =>
            evidence.Uri == $"direct-lending://events/{capturedEventId:D}" &&
            evidence.Kind == AccountingPostingEvidenceKindDto.Source);
        write.Entry.Lines.Should().OnlyContain(line =>
            line.Dimensions != null &&
            line.Dimensions.EntityId == contract.Borrower.LegalEntityId!.Value.ToString("D") &&
            line.Dimensions.InstrumentId == Guid.Parse("99999999-9999-9999-9999-999999999999") &&
            line.Dimensions.CounterpartyId == contract.Borrower.BorrowerId.ToString("D") &&
            line.Dimensions.BookId == "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee" &&
            line.Dimensions.AccountId == loanId.ToString("D"));
        write.Entry.Lines
            .Where(static line => !string.Equals(line.Account.Name, "Cash", StringComparison.OrdinalIgnoreCase))
            .Should()
            .OnlyContain(static line => line.Account.Symbol == "NWTERM26");
    }

    [Fact]
    public async Task PostDailyAccrualAsync_BlocksOriginatingPostingWhenAccountingPeriodIsClosed()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var contract = BuildContract(loanId);
        var servicing = BuildServicing(loanId);
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));

        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore("HardClosed"), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var act = () => service.PostDailyAccrualAsync(
            loanId,
            new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));

        await act.Should().ThrowAsync<DirectLendingCommandException>()
            .Where(ex =>
                ex.Error.Code == DirectLendingErrorCode.Validation &&
                ex.Error.Message.Contains("No ledger accounting period accepts Originating posting date '2026-03-24'.", StringComparison.Ordinal));

        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default,
            default);
    }

    [Fact]
    public async Task RefundUnappliedCashAsync_RetryUnderARecordedExternalReference_IsRefusedWithoutSaving()
    {
        // PRD-115: a refund whose response was lost is retried with a fresh command id. The cash
        // transaction write would be skipped as a duplicate, but the state, event and journal would not.
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var servicing = BuildServicing(loanId);
        servicing = servicing with { Balances = servicing.Balances with { UnappliedCash = 2_000m } };
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, BuildContract(loanId), servicing));
        var operations = Substitute.For<IDirectLendingOperationsStore>();
        operations.GetCashTransactionsAsync(loanId, Arg.Any<CancellationToken>()).Returns(
        [
            new CashTransactionDto(Guid.NewGuid(), loanId, "UnappliedCashRefund", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 1),
                new DateOnly(2026, 4, 1), 500m, CurrencyCode.USD, "wire-out-1", Guid.NewGuid(), DateTimeOffset.UtcNow, false)
        ]);
        var service = new PostgresDirectLendingCommandService(
            stateStore,
            operations,
            queryService,
            new LoanAccountingProjector(null, new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var result = await service.RefundUnappliedCashAsync(loanId, new RefundUnappliedCashRequest(500m, new DateOnly(2026, 4, 1), "wire-out-1"));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be(DirectLendingErrorCode.Conflict);
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default, default, default, default!, default!, default!, default, default, default!, default!, default, default, default, default);
    }

    [Theory]
    [InlineData("loan.unapplied-cash-applied", 100, true, true)]
    [InlineData("loan.unapplied-cash-applied", 100, false, false)]
    [InlineData("loan.mixed-payment-applied", 100, true, false)]
    [InlineData("loan.unapplied-cash-applied", 200, true, false)]
    public async Task ApplyUnappliedCashAsync_RetryOfACommittedCommand_ReturnsTheCommittedStateWithoutSaving(string recordedEventType, int recordedAmount, bool hasRequestedBreakdown, bool isReplay)
    {
        // PRD-115: the retry carries the same command id. Recomputing it would report a second,
        // unsaved application (or a payload the store refuses as a conflict).
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var commandId = Guid.NewGuid();
        var servicing = BuildServicing(loanId);
        servicing = servicing with { Balances = servicing.Balances with { UnappliedCash = 900m } };
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, BuildContract(loanId), servicing));
        var requestedBreakdown = hasRequestedBreakdown ? ""","requestedBreakdown":null""" : "";
        queryService.GetHistoryAsync(loanId, Arg.Any<CancellationToken>()).Returns(
        [
            new LoanEventLineageDto(Guid.NewGuid(), 7, recordedEventType, 3, new DateOnly(2026, 4, 1), DateTimeOffset.UtcNow,
                $$"""{"loanId":"{{loanId}}","amount":{{recordedAmount}},"appliedAmount":{{recordedAmount}},"effectiveDate":"2026-04-01","externalRef":null{{requestedBreakdown}}}""",
                null, null, commandId, "meridian.wpf", false)
        ]);
        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(null, new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var result = await service.ApplyUnappliedCashAsync(
            loanId,
            new ApplyUnappliedCashRequest(100m, new DateOnly(2026, 4, 1), null, null),
            new DirectLendingCommandMetadataDto(commandId, null, null, "meridian.wpf", false));

        if (isReplay)
        {
            result.IsSuccess.Should().BeTrue();
            result.Value.Should().BeSameAs(servicing, "the committed state is returned, not a second application");
        }
        else
        {
            result.Error!.Code.Should().Be(DirectLendingErrorCode.Conflict);
        }

        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default, default, default, default!, default!, default!, default, default, default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task AddCollateralAsync_PersistsServicingStateInsteadOfReturningPostgresNoOp()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var contract = BuildContract(loanId);
        var servicing = BuildServicing(loanId);
        LoanServicingStateDto? savedServicing = null;
        string? savedEventType = null;

        var stateStore = Substitute.For<IDirectLendingStateStore>();
        stateStore.SaveAsync(
                loanId,
                expectedVersion: 7,
                nextVersion: 8,
                Arg.Any<LoanContractDetailDto>(),
                Arg.Any<LoanServicingStateDto>(),
                Arg.Any<string>(),
                eventSchemaVersion: 3,
                effectiveDate: new DateOnly(2026, 4, 1),
                Arg.Any<JsonDocument>(),
                Arg.Any<DirectLendingEventWriteMetadata>(),
                Arg.Any<DirectLendingPersistenceBatch?>(),
                Arg.Any<IReadOnlyList<LedgerJournalEntryWrite>?>(),
                Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask)
            .AndDoes(call =>
            {
                savedServicing = call.ArgAt<LoanServicingStateDto>(4);
                savedEventType = call.ArgAt<string>(5);
            });

        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));

        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(null, new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var result = await service.AddCollateralAsync(
            loanId,
            new AddCollateralRequest(
                CollateralType.RealEstate,
                "Phoenix industrial property",
                650_000m,
                CurrencyCode.USD,
                new DateOnly(2026, 4, 1)));

        result.IsSuccess.Should().BeTrue();
        savedEventType.Should().Be("loan.collateral-added");
        savedServicing.Should().NotBeNull();
        savedServicing!.Collateral.Should().ContainSingle(collateral =>
            collateral.Description == "Phoenix industrial property" &&
            collateral.EstimatedValue == 650_000m);
        savedServicing.ServicingRevision.Should().Be(8);
        savedServicing.RevisionHistory.Should().ContainSingle(revision =>
            revision.RevisionNumber == 8 &&
            revision.RevisionSourceType == "CollateralAdded");
        result.Value.Should().BeEquivalentTo(savedServicing);
    }

    [Fact]
    public async Task PostDailyAccrualAsync_BlocksLedgerProjectionWithoutSecurityMasterReference()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var contract = BuildContract(loanId, includeSecurityMasterReference: false);
        var servicing = BuildServicing(loanId);

        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));

        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var act = () => service.PostDailyAccrualAsync(
            loanId,
            new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));

        await act.Should().ThrowAsync<DirectLendingCommandException>()
            .WithMessage("*requires a Security Master reference before posting*");
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default);
    }

    [Fact]
    public async Task CreateLoanAsync_WithSecurityMasterReferenceRequirement_ShouldRejectNewDurableLoanWithoutSecurityId()
    {
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions
            {
                CurrentEventSchemaVersion = 3,
                RequireSecurityMasterReferenceForDurableWrites = true
            });
        var contract = BuildContract(Guid.NewGuid(), includeSecurityMasterReference: false);

        var result = await service.CreateLoanAsync(new CreateLoanRequest(
            Guid.NewGuid(),
            contract.FacilityName,
            contract.Borrower,
            contract.EffectiveDate,
            contract.CurrentTerms));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Message.Should().Contain("Security Master reference");
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default);
    }

    [Fact]
    public async Task ChargePrepaymentPenaltyAsync_RejectsStalePrincipalBasisWithoutPersisting()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, BuildContract(loanId), BuildServicing(loanId)));
        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var result = await service.ChargePrepaymentPenaltyAsync(
            loanId,
            new ChargePrepaymentPenaltyRequest(400_000m, new DateOnly(2026, 3, 24), "stale-basis"));

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be(DirectLendingErrorCode.ConcurrencyConflict);
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default,
            default);
    }

    [Fact]
    public async Task CreateLoanAsync_CommitsThroughOutboxWithoutPostCommitAssetOperationsCall()
    {
        var loanId = Guid.NewGuid();
        var contract = BuildContract(loanId);
        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var assetOperations = Substitute.For<IAssetOperationsCommandService>();
        assetOperations.UpsertProjectionAsync(
                Arg.Any<AssetOperationsProjectionDto>(),
                Arg.Any<AssetOperationsWriteApprovalDto>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<AssetOperationsDetailDto>>(_ => throw new IOException("asset operations unavailable"));
        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            Substitute.For<IDirectLendingQueryService>(),
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 },
            assetOperations);

        var result = await service.CreateLoanAsync(new CreateLoanRequest(
            loanId,
            contract.FacilityName,
            contract.Borrower,
            contract.EffectiveDate,
            contract.CurrentTerms));

        result.IsSuccess.Should().BeTrue();
        await stateStore.ReceivedWithAnyArgs(1).SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default);
        await assetOperations.DidNotReceiveWithAnyArgs().UpsertProjectionAsync(default!, default!, default);
    }


    [Fact]
    public async Task PostDailyAccrualAsync_RejectsForgedSecurityMasterReferenceMissingFromAuthoritativeStore()
    {
        var loanId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var baselineContract = BuildContract(loanId);
        var contract = baselineContract with
        {
            CurrentTerms = baselineContract.CurrentTerms with
            {
                SecurityMasterReference = new DirectLendingSecurityMasterReferenceDto(
                    SecurityId: Guid.Parse("11111111-2222-3333-4444-555555555555"),
                    Symbol: "FORGEDTERM26",
                    Provenance: "source:attacker;approved:true",
                    ApprovalReference: "sm-approval:attacker-controlled-ticket",
                    LedgerMappingReference: "ledger-map:forgedterm26-direct-lending",
                    Status: "Active")
            }
        };
        var servicing = BuildServicing(loanId);

        var stateStore = Substitute.For<IDirectLendingStateStore>();
        var queryService = Substitute.For<IDirectLendingQueryService>();
        queryService.LoadAggregateAsync(loanId, Arg.Any<CancellationToken>())
            .Returns(new PersistedDirectLendingState(loanId, 7, contract, servicing));

        var service = new PostgresDirectLendingCommandService(
            stateStore,
            Substitute.For<IDirectLendingOperationsStore>(),
            queryService,
            new LoanAccountingProjector(BuildLedgerJournalStore(), new AccountingPolicyService(), BuildSecurityMasterQueryService()),
            new DirectLendingOptions { CurrentEventSchemaVersion = 3 });

        var act = () => service.PostDailyAccrualAsync(
            loanId,
            new PostDailyAccrualRequest(new DateOnly(2026, 3, 24)));

        await act.Should().ThrowAsync<DirectLendingCommandException>()
            .WithMessage("*no authoritative record exists*");
        await stateStore.DidNotReceiveWithAnyArgs().SaveAsync(
            default,
            default,
            default,
            default!,
            default!,
            default!,
            default,
            default,
            default!,
            default!,
            default,
            default,
            default);
    }

    private static ILedgerJournalStore BuildLedgerJournalStore(string status = "Open")
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.ListPeriodsAsync(
                null,
                null,
                null,
                null,
                Arg.Any<CancellationToken>())
            .Returns(
            [
                new LedgerAccountingPeriod(
                    PeriodId: Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
                    LedgerBookId: Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
                    FiscalYear: 2026,
                    PeriodNo: 3,
                    Label: "2026-P03",
                    StartDate: new DateOnly(2026, 3, 1),
                    EndDate: new DateOnly(2026, 3, 31),
                    Status: status,
                    OpenedAt: DateTimeOffset.Parse("2026-03-01T00:00:00Z"),
                    ClosedAt: null,
                    Version: 1)
            ]);

        return store;
    }

    private static Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService BuildSecurityMasterQueryService()
    {
        var service = Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
        service.GetByIdAsync(Guid.Parse("99999999-9999-9999-9999-999999999999"), Arg.Any<CancellationToken>())
            .Returns(BuildSecurityMasterDetail());
        return service;
    }

    private static SecurityDetailDto BuildSecurityMasterDetail() =>
        new(
            SecurityId: Guid.Parse("99999999-9999-9999-9999-999999999999"),
            AssetClass: "CustomAsset",
            Status: SecurityStatusDto.Active,
            DisplayName: "Northwind Senior Term Loan",
            Currency: "USD",
            CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Northwind Senior Term Loan", currency = "USD" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { facility = "Northwind" }),
            Identifiers:
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.InternalCode,
                    "NWTERM26",
                    IsPrimary: true,
                    ValidFrom: DateTimeOffset.Parse("2026-03-22T00:00:00Z"))
            ],
            Aliases: [],
            Version: 4,
            EffectiveFrom: DateTimeOffset.Parse("2026-03-22T00:00:00Z"),
            EffectiveTo: null);

    private static LoanContractDetailDto BuildContract(Guid loanId, bool includeSecurityMasterReference = true)
    {
        var terms = new DirectLendingTermsDto(
            OriginationDate: new DateOnly(2026, 3, 22),
            MaturityDate: new DateOnly(2029, 3, 22),
            CommitmentAmount: 1_000_000m,
            BaseCurrency: CurrencyCode.USD,
            RateTypeKind: RateTypeKind.Fixed,
            FixedAnnualRate: 0.08m,
            InterestIndexName: null,
            SpreadBps: null,
            FloorRate: null,
            CapRate: null,
            DayCountBasis: DayCountBasis.Act360,
            PaymentFrequency: PaymentFrequency.Monthly,
            AmortizationType: AmortizationType.InterestOnly,
            CommitmentFeeRate: 0.0025m,
            DefaultRateSpreadBps: null,
            PrepaymentAllowed: true,
            CovenantsJson: null,
            SecurityMasterReference: includeSecurityMasterReference
                ? new DirectLendingSecurityMasterReferenceDto(
                    SecurityId: Guid.Parse("99999999-9999-9999-9999-999999999999"),
                    Symbol: "NWTERM26",
                    Provenance: "source:security-master;definition:loan-facility",
                    ApprovalReference: "sm-approval:nwterm26-controller",
                    LedgerMappingReference: "ledger-map:nwterm26-direct-lending",
                    Status: "Active")
                : null);

        return new LoanContractDetailDto(
            LoanId: loanId,
            FacilityName: "Northwind Senior Term Loan",
            Borrower: new BorrowerInfoDto(Guid.NewGuid(), "Northwind Holdings", Guid.NewGuid()),
            Status: LoanStatus.Active,
            EffectiveDate: new DateOnly(2026, 3, 22),
            ActivationDate: new DateOnly(2026, 3, 22),
            CloseDate: null,
            CurrentTermsVersion: 1,
            CurrentTerms: terms,
            TermsVersions:
            [
                new LoanTermsVersionDto(
                    VersionNumber: 1,
                    TermsHash: "terms-v1",
                    Terms: terms,
                    SourceAction: "loan.created",
                    AmendmentReason: null,
                    RecordedAt: DateTimeOffset.Parse("2026-03-22T00:00:00Z"))
            ]);
    }

    private static LoanServicingStateDto BuildServicing(Guid loanId) =>
        new(
            LoanId: loanId,
            Status: LoanStatus.Active,
            CurrentCommitment: 1_000_000m,
            TotalDrawn: 500_000m,
            AvailableToDraw: 500_000m,
            Balances: new OutstandingBalancesDto(
                PrincipalOutstanding: 500_000m,
                InterestAccruedUnpaid: 0m,
                CommitmentFeeAccruedUnpaid: 0m,
                FeesAccruedUnpaid: 0m,
                PenaltyAccruedUnpaid: 0m),
            DrawdownLots: [],
            CurrentRateReset: null,
            LastAccrualDate: new DateOnly(2026, 3, 23),
            LastPaymentDate: null,
            ServicingRevision: 7,
            RevisionHistory: [],
            AccrualEntries: []);
}

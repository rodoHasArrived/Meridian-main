using Meridian.Tests.TestSupport;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.FinancialOperations.Consolidation;
using Meridian.Ledger;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Intercompany;

public sealed class IntercompanyBalanceScheduleTests
{
    [Fact]
    public async Task PostedReciprocalBalances_AreDerivedFromBothBooks_AndSourceChangesAlterHash()
    {
        var fixture = Fixture();
        var balanced = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.True(balanced.IsReady);
        Assert.Equal(2, balanced.Rows.Count);
        Assert.Equal(0m, balanced.Rows.Sum(row => row.TransactionSignedBalance));
        fixture.TargetRecords.Clear();
        var broken = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.True(broken.IsMappingComplete);
        Assert.False(broken.IsBalanced);
        Assert.NotEqual(balanced.ContentHash, broken.ContentHash);
    }

    [Fact]
    public async Task MissingLegacyAttribution_IsVisibleAndCannotBeReplacedByAgreementTerms()
    {
        var fixture = Fixture(legacy: true);
        var result = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.False(result.IsMappingComplete);
        Assert.Contains(result.Issues, issue => issue.Code == "UnmappedLegacyIntercompany");
        Assert.Equal(100m, Assert.Single(result.Rows).TransactionSignedBalance);
        fixture.SourceRecords.Clear();
        var empty = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.Empty(empty.Rows);
        Assert.True(empty.IsReady);
    }

    [Fact]
    public async Task DifferentApprovedRevisions_DoNotClearReciprocalBreakEvenWhenGrossAmountsNetToZero()
    {
        var fixture = Fixture(differentApprovedRevisions: true);
        var result = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA,
            IntercompanyProposalTestData.Date);
        Assert.True(result.IsMappingComplete);
        Assert.Equal(0m, result.Rows.Sum(row => row.TransactionSignedBalance));
        Assert.Equal(2, result.Rows.Select(row => row.AccountingArrangementRevisionId).Distinct().Count());
        Assert.False(result.IsBalanced);
        Assert.Contains(result.Issues, issue => issue.Code == "IntercompanyReciprocalBalanceMismatch");
    }

    [Fact]
    public async Task MissingOrForeignScope_CannotProduceReadySchedule()
    {
        var fixture = Fixture();
        Assert.False((await fixture.Service.GetAsync(null, "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date)).Available);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.GetAsync("tenant-b", "company-a", "source-fund",
            IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date));
    }

    [Fact]
    public async Task CanonicalLegacyNameWithoutChartRoleOrBinding_IsUnmappedExposureInsteadOfZero()
    {
        var fixture = Fixture(legacy: true, canonicalWithoutMetadata: true);
        Assert.Equal(ConsolidationService.ReceivableAccount, fixture.SourceRecords[0].Entry.Lines[0].Account.Name);
        Assert.Null(fixture.SourceRecords[0].Entry.Lines[0].Dimensions);
        var result = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund",
            IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.False(result.IsReady);
        Assert.False(result.IsMappingComplete);
        Assert.Equal(100m, Assert.Single(result.Rows).TransactionSignedBalance);
        Assert.False(result.Rows[0].MappingVerified);
        Assert.Contains(result.Issues, issue => issue.Code == "UnmappedLegacyIntercompany");
    }

    [Fact]
    public async Task ApprovedLegacySidecars_ResolvePostedBalancesWithoutRewritingJournals()
    {
        var fixture = Fixture(legacy: true, attributedLegacy: true);
        var result = await fixture.Service.GetAsync("tenant-a", "company-a", "source-fund", IntercompanyProposalTestData.BookA, IntercompanyProposalTestData.Date);
        Assert.True(result.IsReady);
        Assert.Equal(2, result.LegacyAttributionIds.Count);
        Assert.All(result.Rows, row => Assert.True(row.MappingVerified));
        Assert.Null(fixture.SourceRecords[0].Entry.Lines[0].Dimensions!.AccountingArrangementId);
        Assert.Null(fixture.TargetRecords[0].Entry.Lines[0].Dimensions!.AccountingArrangementId);
    }

    internal static IntercompanyBalanceScheduleService ReadySchedule(string fund, Guid book, string tenant = "tenant-a", string company = "company-a")
        => Fixture(sourceFund: fund, sourceBookId: book, tenant: tenant, company: company).Service;

    private static ScheduleFixture Fixture(bool legacy = false, string sourceFund = "source-fund", Guid? sourceBookId = null, string tenant = "tenant-a", string company = "company-a", bool attributedLegacy = false,
        bool canonicalWithoutMetadata = false, bool differentApprovedRevisions = false)
    {
        var sourceBook = new LedgerBookRecord(sourceBookId ?? IntercompanyProposalTestData.BookA, sourceFund, IntercompanyProposalTestData.EntityA,
            FundStructureNodeKindDto.Entity, "Source", "USD", IntercompanyProposalTestData.Now, IntercompanyProposalTestData.Now);
        var targetBook = IntercompanyProposalTestData.TargetBook();
        var sourceChart = new ChartOfAccountsNodeDto("a-receivable", "Assets:Due from B", "Assets:Due from B", "Asset", IntercompanyRole: IntercompanyAccountRoleDto.Receivable);
        var targetChart = IntercompanyProposalTestData.Chart().Single(x => x.NodeId == "b-payable");
        IntercompanyAccountBindingDto Binding(LedgerBookRecord book, ChartOfAccountsNodeDto chart) => new(Guid.NewGuid(), Guid.NewGuid(), 1,
            book.LedgerBookId, chart.NodeId, chart.IntercompanyRole!.Value, chart.Path, chart.AccountName, chart.AccountType,
            new(2026, 1, 1), null, [], tenant, company, "reviewer", IntercompanyProposalTestData.Now, "Synthetic mapping");
        var sourceBinding = Binding(sourceBook, sourceChart);
        var targetBinding = Binding(targetBook, targetChart);
        LedgerJournalEntryRecord Record(LedgerBookRecord book, ChartOfAccountsNodeDto chart, IntercompanyAccountBindingDto binding, bool debit)
        {
            var id = Guid.NewGuid();
            var dimensions = new LedgerLineDimensionSet(EntityId: book.FundStructureNodeId.ToString("D"),
                CounterpartyId: (debit ? IntercompanyProposalTestData.EntityB : IntercompanyProposalTestData.EntityA).ToString("D"))
            {
                ChartAccountNodeId = chart.NodeId,
                AccountBindingRevisionId = legacy ? null : binding.RevisionId.ToString("D"),
                IntercompanyAgreementId = legacy ? null : IntercompanyProposalTestData.Agreement().CanonicalAgreementId,
                IntercompanyAgreementVersion = legacy ? null : IntercompanyProposalTestData.Agreement().CanonicalAgreementVersion,
                AccountingArrangementId = legacy ? null : IntercompanyProposalTestData.AccountingArrangementId.ToString("D"),
                AccountingArrangementRevisionId = legacy ? null : IntercompanyProposalTestData.RevisionId.ToString("D")
            };
            var entry = new JournalEntry(id, IntercompanyProposalTestData.Now, "Posted original facts",
                [new(Guid.NewGuid(), id, IntercompanyProposalTestData.Now,
                    new(canonicalWithoutMetadata ? debit ? ConsolidationService.ReceivableAccount : ConsolidationService.PayableAccount : chart.AccountName,
                        debit ? LedgerAccountType.Asset : LedgerAccountType.Liability),
                    debit ? 100m : 0m, debit ? 0m : 100m, "Posted original facts", canonicalWithoutMetadata ? null : dimensions),
                 new(Guid.NewGuid(), id, IntercompanyProposalTestData.Now, new("Assets:Cash", LedgerAccountType.Asset),
                     debit ? 0m : 100m, debit ? 100m : 0m, "Posted original facts")],
                new JournalEntryMetadata(EffectiveDate: IntercompanyProposalTestData.Date));
            return new(entry, book.LedgerBookId, Guid.NewGuid(), null, null, 1, IntercompanyProposalTestData.Now);
        }
        var sourceRecords = new List<LedgerJournalEntryRecord> { Record(sourceBook, sourceChart, sourceBinding, true) };
        var targetRecords = new List<LedgerJournalEntryRecord> { Record(targetBook, targetChart, targetBinding, false) };
        var journals = Substitute.For<ILedgerJournalStore>();
        journals.GetLedgerBookAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var book = callInfo.ArgAt<Guid>(0); return Task.FromResult<LedgerBookRecord?>(book == sourceBook.LedgerBookId ? sourceBook : targetBook); });
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0);
                return Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(
                (query.LedgerBookId == sourceBook.LedgerBookId ? sourceRecords : targetRecords).ToArray());
            });
        var bindings = Substitute.For<IIntercompanyAccountBindingStore>();
        bindings.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>()).Returns(EmptyLedgerAuthorityLease.Instance);
        bindings.HistoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(callInfo => { var book = callInfo.ArgAt<Guid>(0); return Task.FromResult<IReadOnlyList<IntercompanyAccountBindingDto>>(canonicalWithoutMetadata ? [] : book == sourceBook.LedgerBookId ? [sourceBinding] : [targetBinding]); });
        var configuration = Substitute.For<IAccountingConfigurationStore>();
        configuration.GetAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), tenant, company)
            .Returns(callInfo =>
            {
                var fund = callInfo.ArgAt<string>(0);
                var book = callInfo.ArgAt<Guid?>(1);
                var scopeTenant = callInfo.ArgAt<string?>(3);
                var scopeCompany = callInfo.ArgAt<string?>(4);
                return Task.FromResult<AccountingConfigurationWorkspaceDto?>(
                new(fund, book, AccountingConfigurationStatusDto.Active, "v1", IntercompanyProposalTestData.Now, [],
                    canonicalWithoutMetadata ? [] : book == sourceBook.LedgerBookId ? [sourceChart] : [targetChart], [], [], [], []));
            });
        var ownership = Substitute.For<IFundProfileTenancyRegistry>();
        ownership.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(callInfo => { var fund = callInfo.ArgAt<string>(0); return Task.FromResult<FundProfileOwnership?>(new(fund, tenant, company)); });
        var agreements = Substitute.For<IIntercompanyAccountingArrangementStore>();
        agreements.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>()).Returns(EmptyLedgerAuthorityLease.Instance);
        agreements.GetAsync(tenant, IntercompanyProposalTestData.AccountingArrangementId, Arg.Any<CancellationToken>())
            .Returns(new IntercompanyAccountingArrangementHistoryDto([new(Guid.NewGuid(), "synthetic", IntercompanyAccountingArrangementActionDto.Approve,
                "reviewer", IntercompanyProposalTestData.Now, "Synthetic approval", IntercompanyProposalTestData.Agreement().Arrangement with { PartyMappings = [new(IntercompanyProposalTestData.EntityA, sourceBook.LedgerBookId, "a-receivable", "a-payable", "a-cash"), new(IntercompanyProposalTestData.EntityB, targetBook.LedgerBookId, "b-receivable", "b-payable", "b-cash")] })]));
        var agreementService = IntercompanyArrangementTestData.Service(agreements, IntercompanyProposalTestData.Agreement());
        if (differentApprovedRevisions)
        {
            var boundary = new DateTimeOffset(IntercompanyProposalTestData.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var original = IntercompanyProposalTestData.Agreement();
            original = original with { Arrangement = original.Arrangement with { EffectiveTo = boundary } };
            var successor = original with
            {
                Arrangement = original.Arrangement with
                {
                    RevisionId = Guid.NewGuid(),
                    RevisionNumber = 2,
                    Version = 6,
                    CanonicalAgreementVersion = 2,
                    CanonicalPayloadHash = new string('b', 64),
                    EffectiveFrom = boundary,
                    EffectiveTo = null,
                    SupersedesRevisionId = original.RevisionId
                },
                LegalRevision = original.LegalRevision with
                {
                    AgreementVersion = 2,
                    PredecessorAgreementVersion = 1,
                    BaseAgreementVersion = 1,
                    Action = IntercompanyAgreementActionDto.Amend,
                    PayloadHash = new string('b', 64),
                    Terms = original.LegalRevision.Terms with { EffectiveFrom = IntercompanyProposalTestData.Date },
                    ApprovedAtUtc = boundary
                }
            };
            agreements.GetAsync(tenant, original.ArrangementId, Arg.Any<CancellationToken>())
                .Returns(new IntercompanyAccountingArrangementHistoryDto([
                    new(Guid.NewGuid(), "first", IntercompanyAccountingArrangementActionDto.Approve, "reviewer", original.EffectiveFrom, "Approved", original.Arrangement),
                    new(Guid.NewGuid(), "second", IntercompanyAccountingArrangementActionDto.Approve, "reviewer", boundary, "Approved successor", successor.Arrangement)]));
            var legal = IntercompanyArrangementTestData.LegalAuthority(original);
            legal.GetEffectiveRevisionAsync(tenant, successor.Arrangement.CanonicalReference,
                Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(successor.LegalRevision);
            agreementService = new(agreements, Substitute.For<IIntercompanyAccountingArrangementScopeAuthority>(), legal);
            var sourceEntry = sourceRecords[0].Entry;
            sourceRecords[0] = sourceRecords[0] with
            {
                Entry = new(sourceEntry.JournalEntryId, sourceEntry.Timestamp, sourceEntry.Description,
                sourceEntry.Lines, sourceEntry.Metadata with { EffectiveDate = IntercompanyProposalTestData.Date.AddDays(-1) })
            };
            var targetEntry = targetRecords[0].Entry;
            targetRecords[0] = targetRecords[0] with
            {
                Entry = new(targetEntry.JournalEntryId, targetEntry.Timestamp, targetEntry.Description,
                targetEntry.Lines.Select(line => new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp, line.Account,
                    line.Debit, line.Credit, line.Description, line.Dimensions is { } dimensions ? dimensions with
                    { AccountingArrangementRevisionId = successor.RevisionId.ToString("D"), IntercompanyAgreementVersion = 2 } : null, line.Currency)).ToArray(), targetEntry.Metadata)
            };
        }
        var sidecars = Substitute.For<ILegacyIntercompanyAttributionStore>();
        sidecars.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>()).Returns(EmptyLedgerAuthorityLease.Instance);
        LegacyIntercompanyAttributionDto Attribution(LedgerBookRecord book, LedgerJournalEntryRecord record, IntercompanyAccountBindingDto binding)
            => new(Guid.NewGuid(), 1, book.LedgerBookId, record.Entry.JournalEntryId, record.Entry.Lines[0].EntryId,
                LegacyIntercompanyAttributionRules.SourceDigest(book, record, record.Entry.Lines[0]),
                IntercompanyProposalTestData.AccountingArrangementId, IntercompanyProposalTestData.RevisionId, binding.RevisionId,
                binding.ChartAccountNodeId, "legacy-transaction", "preparer", "reviewer", IntercompanyProposalTestData.Now,
                "retained-migration-evidence", tenant, company)
            {
                IntercompanyAgreementId = IntercompanyProposalTestData.Agreement().CanonicalAgreementId,
                IntercompanyAgreementVersion = IntercompanyProposalTestData.Agreement().CanonicalAgreementVersion,
                IntercompanyAgreementPayloadHash = IntercompanyProposalTestData.Agreement().CanonicalPayloadHash
            };
        var sourceAttribution = Attribution(sourceBook, sourceRecords[0], sourceBinding);
        var targetAttribution = Attribution(targetBook, targetRecords[0], targetBinding);
        sidecars.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(callInfo => { var book = callInfo.ArgAt<Guid>(0); return Task.FromResult<IReadOnlyList<LegacyIntercompanyAttributionDto>>(book == sourceBook.LedgerBookId ? [sourceAttribution] : [targetAttribution]); });
        return new(new(journals, agreementService, bindings, configuration, ownership, agreements,
            attributedLegacy ? sidecars : null), sourceRecords, targetRecords);
    }
    private sealed record ScheduleFixture(IntercompanyBalanceScheduleService Service, List<LedgerJournalEntryRecord> SourceRecords,
        List<LedgerJournalEntryRecord> TargetRecords);
}

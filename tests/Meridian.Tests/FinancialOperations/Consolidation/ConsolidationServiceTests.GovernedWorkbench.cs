using Meridian.Tests.TestSupport;
using Meridian.Storage.FundStructure;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Consolidation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit.Abstractions;
using System.Diagnostics;

namespace Meridian.Tests.FinancialOperations.Consolidation;

public sealed partial class ConsolidationServiceTests
{
    private readonly ITestOutputHelper _governedOutput;
    public ConsolidationServiceTests(ITestOutputHelper output) => _governedOutput = output;

    [Theory]
    [InlineData("w10-v2", 10)]
    [InlineData("w10-v3", 3)]
    [InlineData("w10-v3", 10)]
    [InlineData("w10-v4", 3)]
    [InlineData("w10-v4", 10)]
    public async Task MultiEntityWorkbench_EveryDirectedGroupPostsOnceAndRetainsEveryBookVersion(string version, int entityCount)
    {
        var fixture = await GovernedWorkbench(version);
        var directedGroups = 2 * (entityCount - 2) + 1;
        var graph = Fixture.Graph();
        var sequence = 3L;
        fixture.Bindings.Add(SourceBinding(Fixture.FirstBookId, IntercompanyAccountRoleDto.Payable));
        for (var index = 2; index < entityCount; index++)
        {
            var entity = Guid.NewGuid();
            var book = Guid.NewGuid();
            graph = graph with
            {
                Entities = [.. graph.Entities, graph.Entities[0] with { EntityId = entity }],
                Nodes = [.. graph.Nodes, graph.Nodes.First(x => x.NodeId == Fixture.FirstId) with { NodeId = entity }],
                OwnershipLinks = [.. graph.OwnershipLinks, graph.OwnershipLinks.First(x => x.ChildNodeId == Fixture.FirstId) with
                    { OwnershipLinkId = Guid.NewGuid(), ChildNodeId = entity }]
            };
            fixture.Engine.Records[book] = [];
            fixture.Engine.Store.ListLedgerBooksAsync(Fixture.Profile, entity, FundStructureNodeKindDto.Entity, Arg.Any<CancellationToken>())
                .Returns([new LedgerBookRecord(book, Fixture.Profile, entity, FundStructureNodeKindDto.Entity, "Scale member", "USD", Fixture.Time, Fixture.Time)]);
            fixture.Bindings.Add(SourceBinding(book, IntercompanyAccountRoleDto.Receivable));
            fixture.Bindings.Add(SourceBinding(book, IntercompanyAccountRoleDto.Payable));
            var toFirst = 30m + index;
            var fromFirst = 10m + index;
            fixture.Engine.AddSource(book, entity, sequence++, (ConsolidationService.ReceivableAccount, toFirst, Fixture.FirstId.ToString("D")), ("Equity:Opening", -toFirst, null));
            fixture.Engine.AddSource(Fixture.FirstBookId, Fixture.FirstId, sequence++, ("Assets:Cash", toFirst, null), (ConsolidationService.PayableAccount, -toFirst, entity.ToString("D")));
            fixture.Engine.AddSource(Fixture.FirstBookId, Fixture.FirstId, sequence++, (ConsolidationService.ReceivableAccount, fromFirst, entity.ToString("D")), ("Equity:Opening", -fromFirst, null));
            fixture.Engine.AddSource(book, entity, sequence++, ("Assets:Cash", fromFirst, null), (ConsolidationService.PayableAccount, -fromFirst, Fixture.FirstId.ToString("D")));
        }
        fixture.Engine.Structure.GetOrganizationStructureAsync(Arg.Any<Meridian.Contracts.FundStructure.OrganizationStructureQuery>(), Arg.Any<CancellationToken>()).Returns(graph);
        var elapsed = Stopwatch.StartNew();
        var pending = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Equal(entityCount, pending.EntityIds.Count);
        Assert.Equal(directedGroups, pending.Matches.Count);
        var draft = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(pending.Drafts).JournalEntryId))!;
        var evidence = ConsolidationService.ReadEvidence(draft.ConsolidationEvidenceJson)!;
        Assert.Equal(entityCount + 1, evidence.BookVersions.Count);
        Assert.Equal(version, evidence.RuleVersion);
        var unchanged = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Equal(draft.JournalEntryId, Assert.Single(unchanged.Drafts).JournalEntryId);
        await ApproveAndPost(fixture.Workbench, draft);
        var after = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Single(fixture.Writes);
        Assert.Equal(directedGroups, after.Matches.Count);
        Assert.All(after.Balances, x => Assert.Equal(0m, x.ProposedEliminations));
        Assert.Equal(20m, Assert.Single(after.Balances, x => x.AccountPath == "Assets:Related Due From").ConsolidatedBalance);
        _governedOutput.WriteLine($"Observed {version}: {entityCount} entities, {entityCount + 1} books and {directedGroups} directed groups across draft/review/post/rerun in {elapsed.Elapsed.TotalMilliseconds:F1} ms; synthetic in-process observation, not a load or PostgreSQL contention certification.");

        IntercompanyAccountBindingDto SourceBinding(Guid book, IntercompanyAccountRoleDto role)
        {
            var ar = role == IntercompanyAccountRoleDto.Receivable;
            var name = ar ? ConsolidationService.ReceivableAccount : ConsolidationService.PayableAccount;
            return new(Guid.NewGuid(), Guid.NewGuid(), 1, book, role.ToString(), role, name, name, ar ? "Asset" : "Liability",
                Fixture.Date.AddYears(-1), null, [], "tenant-test", "company-test", "maker", Fixture.Time, "Synthetic scale mapping");
        }
    }

    [Theory]
    [InlineData("w10-v2")]
    [InlineData("w10-v3")]
    [InlineData("w10-v4")]
    public async Task GovernedWorkbench_ReviewPostAndRerunRetainExactRuleAndDistinctAccountNames(string version)
    {
        var fixture = await GovernedWorkbench(version);
        var view = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        var draft = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(view.Drafts).JournalEntryId))!;
        await ApproveAndPost(fixture.Workbench, draft);
        var write = Assert.Single(fixture.Writes);
        Assert.Equal(version, write.RuleVersion);
        var evidence = ConsolidationService.ReadEvidence(write.Entry.Metadata.Tags![ConsolidationService.EvidenceTag])!;
        Assert.Equal(version, evidence.RuleVersion);
        Assert.Equal(evidence.RulePackReference, write.PostingCommand!.RulePackReference);
        Assert.Contains(write.Entry.Lines, line => line.Account.Name == "Related-party receivables");
        Assert.DoesNotContain(write.Entry.Lines, line => line.Account.Name == "Assets:Related Due From");
        Assert.All(write.Entry.Lines, line => Assert.False(string.IsNullOrWhiteSpace(line.Dimensions?.AccountBindingRevisionId)));
        var rerun = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Single(fixture.Writes);
        Assert.All(rerun.Balances, balance => Assert.Equal(0m, balance.ProposedEliminations));
        Assert.Equal(20m, Assert.Single(rerun.Balances, balance => balance.AccountPath == "Assets:Related Due From").ConsolidatedBalance);
    }

    [Fact]
    public async Task V4_WorkbenchPostsBothGovernedTreatmentsAndLaterCorrectionOnlyMovesRemainingDelta()
    {
        var fixture = await GovernedWorkbench("w10-v4", withIncome: true);
        var pending = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        var draft = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(pending.Drafts).JournalEntryId))!;
        Assert.Equal(6, draft.Lines.Count);
        await ApproveAndPost(fixture.Workbench, draft);
        var first = Assert.Single(fixture.Writes);
        var proof = ConsolidationService.ReadEvidence(first.Entry.Metadata.Tags![ConsolidationService.EvidenceTag])!;
        Assert.Contains(proof.ParticipatingRules!, rule => rule.RuleId == ConsolidationService.RevenueExpenseRuleId && rule.RuleVersion == "w10-v4");
        var actual = await fixture.Bridge.GetAsync(fixture.Request, null, null);
        Assert.Equal(0m, Assert.Single(actual.Balances, balance => balance.AccountPath == "Revenue:Group Fees").ConsolidatedBalance);
        Assert.Equal(0m, Assert.Single(actual.Balances, balance => balance.AccountPath == "Expense:Group Fees").ConsolidatedBalance);
        fixture.Engine.AddSource(Fixture.SecondBookId, Fixture.SecondId, 6,
            ("Assets:Cash", 10m, null), (ConsolidationService.PayableAccount, -10m, Fixture.FirstId.ToString("D")));
        var changed = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        var correctionId = Assert.Single(changed.Drafts, row => row.Status == "Draft").JournalEntryId;
        var correction = (await fixture.Drafts.GetAsync(Fixture.Profile, correctionId))!;
        Assert.All(correction.Lines, line => Assert.Equal(10m, line.Amount));
        await ApproveAndPost(fixture.Workbench, correction);
        Assert.Equal(first.Entry.JournalEntryId, fixture.Writes[1].SourceJournalEntryId);
        Assert.Equal(LedgerPostingKindDto.Adjustment, fixture.Writes[1].PostingKind);
        Assert.Equal("w10-v4", fixture.Writes[1].RuleVersion);
        var final = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        Assert.Equal(2, fixture.Writes.Count);
        Assert.All(final.Balances, balance => Assert.Equal(0m, balance.ProposedEliminations));
    }

    [Fact]
    public async Task V4_EachFeeTransactionIsEliminatedAgainstItsOwnPostedBalanceOnly()
    {
        var fixture = await GovernedWorkbench("w10-v4", withIncome: true);
        var pending = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);
        await ApproveAndPost(fixture.Workbench, (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(pending.Drafts).JournalEntryId))!);
        // Transaction one (25) is now eliminated. Two (40) is posted by both parties; three (60) only by the creditor.
        AddFee(Fixture.FirstBookId, "fee-transaction-two", 40m, 10);
        AddFee(Fixture.SecondBookId, "fee-transaction-two", 40m, 11);
        AddFee(Fixture.FirstBookId, "fee-transaction-three", 60m, 12);

        var changed = await fixture.Bridge.CreateDraftAsync(fixture.Request, "maker", null, null);

        var correction = (await fixture.Drafts.GetAsync(Fixture.Profile, Assert.Single(changed.Drafts, row => row.Status == "Draft").JournalEntryId))!;
        Assert.Equal(4, correction.Lines.Count);
        Assert.All(correction.Lines, line => Assert.Equal(40m, line.Amount));
        Assert.Equal(["fee-transaction-two", "fee-transaction-two"], correction.Lines
            .Where(line => line.AccountPath is "Revenue:Group Fees" or "Expense:Group Fees").Select(line => line.Dimensions!.IntercompanyTransactionId));
        await ApproveAndPost(fixture.Workbench, correction);
        var settled = await fixture.Bridge.GetAsync(fixture.Request, null, null);
        Assert.All(settled.Balances, balance => Assert.Equal(0m, balance.ProposedEliminations));
        // Only the one-sided transaction stays in consolidated revenue.
        Assert.Equal(60m, Assert.Single(settled.Balances, balance => balance.AccountPath == "Revenue:Group Fees").ConsolidatedBalance);
        Assert.Equal(0m, Assert.Single(settled.Balances, balance => balance.AccountPath == "Expense:Group Fees").ConsolidatedBalance);

        void AddFee(Guid book, string transaction, decimal amount, long sequence)
        {
            var original = fixture.Engine.Records[book].Single(record => record.Entry.Description == "Synthetic fee"
                && record.Entry.Lines[0].Dimensions!.IntercompanyTransactionId == "fee-transaction-one");
            var id = Guid.NewGuid();
            fixture.Engine.Records[book].Add(original with
            {
                GlobalSequence = sequence,
                Entry = new(id, original.Entry.Timestamp, "Synthetic fee", original.Entry.Lines.Select(line => new LedgerEntry(Guid.NewGuid(), id,
                    line.Timestamp, line.Account, line.Debit == 0m ? 0m : amount, line.Credit == 0m ? 0m : amount, line.Description,
                    line.Dimensions! with { IntercompanyTransactionId = transaction }, line.Currency)).ToArray(), original.Entry.Metadata)
            });
        }
    }

    private static async Task<GovernedWorkbenchFixture> GovernedWorkbench(string version, bool withIncome = false)
    {
        var rates = new ConsolidationFxRateSetDto(Guid.NewGuid(), 1, "tenant-test", "company-test",
            [new(Guid.NewGuid(), "EUR", "USD", Fixture.Date, 1.1m, ConsolidationFxRateKindDto.Closing, "evidence:approved-closing")],
            "evidence:approved-rates", "maker", "reviewer", Fixture.Time);
        var policy = new ConsolidationFxPolicyDto("group-fx", "v1", "USD", 2,
            TranslationReserveAccount: "Equity:Group Translation");
        var context = new ConsolidationFxContextDto(new(Fixture.OverlayBookId, 1, "tenant-test", "company-test",
            Fixture.Date.AddYears(-1), null, rates.RateSetId, 1, policy, "reviewer", Fixture.Time), rates);
        var fx = Substitute.For<IConsolidationFxAuthority>();
        fx.ResolveAsync(Fixture.OverlayBookId, Fixture.Date, Arg.Any<CancellationToken>()).Returns(context);
        var arrangement = IntercompanyArrangementTestData.Create(Guid.Parse("aaaaaaaa-1234-1234-1234-123456789012"),
            Fixture.OrganizationId, IntercompanyAccountingTemplateKindDto.ManagementFee, Fixture.FirstId, Fixture.SecondId, "USD",
            [new(Fixture.FirstId, Fixture.FirstBookId, "Receivable", "Payable", RevenueAccountNodeId: "Revenue", ExpenseAccountNodeId: "Expense"),
             new(Fixture.SecondId, Fixture.SecondBookId, "Receivable", "Payable", RevenueAccountNodeId: "Revenue", ExpenseAccountNodeId: "Expense")],
            Guid.Parse("bbbbbbbb-1234-1234-1234-123456789012"), Fixture.Time.AddYears(-1));
        var arrangementStore = Substitute.For<IIntercompanyAccountingArrangementStore>();
        arrangementStore.GetAsync("tenant-test", arrangement.ArrangementId, Arg.Any<CancellationToken>())
            .Returns(new IntercompanyAccountingArrangementHistoryDto([new(Guid.NewGuid(), "approval", IntercompanyAccountingArrangementActionDto.Approve,
                "reviewer", Fixture.Time, "Reviewed fee mapping", arrangement.Arrangement)]));
        var (engine, service, bindings) = await ConsolidationGovernedServiceTests.Governed(version: version, fxAuthority: fx,
            arrangements: IntercompanyArrangementTestData.Service(arrangementStore, arrangement));
        var arIndex = bindings.FindIndex(x => x.LedgerBookId == Fixture.OverlayBookId && x.Role == IntercompanyAccountRoleDto.Receivable);
        bindings[arIndex] = bindings[arIndex] with { AccountName = "Related-party receivables" };
        bindings.Add(Output(IntercompanyAccountRoleDto.TranslationReserve, "Equity:Group Translation", "Equity"));
        if (version is "w10-v4" or "w10-v5")
        {
            bindings.Add(Output(IntercompanyAccountRoleDto.Revenue, "Revenue:Group Fees", "Revenue"));
            bindings.Add(Output(IntercompanyAccountRoleDto.Expense, "Expense:Group Fees", "Expense"));
        }
        if (withIncome)
        {
            bindings.Add(Output(IntercompanyAccountRoleDto.Revenue, "Revenue:IC Fees", "Revenue") with { LedgerBookId = Fixture.FirstBookId });
            bindings.Add(Output(IntercompanyAccountRoleDto.Expense, "Expense:IC Fees", "Expense") with { LedgerBookId = Fixture.SecondBookId });
            AddIncome(true);
            AddIncome(false);
        }
        var calculation = await service.CalculateAsync(new(Fixture.OrganizationId, Fixture.RootId, Fixture.OverlayBookId, Fixture.PeriodId, Fixture.Date));
        var writes = new List<LedgerJournalEntryWrite>();
        engine.Store.GetByAggregateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var id = callInfo.ArgAt<Guid>(0); return (IReadOnlyList<LedgerJournalEntryRecord>)engine.Records[id].ToArray(); });
        engine.Store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var raw = callInfo.ArgAt<LedgerJournalEntryWrite>(0);
                var write = AccountingPostingCommandValidator.NormalizeAndValidate(raw);
                LedgerPeriodPostingGuard.Validate(write, calculation.Period);
                writes.Add(write);
                engine.Records[Fixture.OverlayBookId].Add(new(write.Entry, write.AggregateId, write.PeriodId,
                    write.CommandId, write.CorrelationId, engine.Records.Values.SelectMany(x => x).Max(x => x.GlobalSequence) + 1,
                    Fixture.Time, write.AccountingBasis, write.AccountingPolicyId, write.AccountingPolicyVersion,
                    write.RuleId, write.RuleVersion, write.SourceEventId, write.SourceJournalEntryId, write.PostingKind, write.AdjustmentApproval));
                return Task.CompletedTask;
            });
        var audit = new InMemoryAccountingActionAuditStore();
        var configuration = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), audit);
        foreach (var binding in bindings.Where(x => x.LedgerBookId == Fixture.OverlayBookId))
            await configuration.UpsertChartNodeAsync(new(Fixture.Profile,
                new ChartOfAccountsNodeDto(binding.ChartAccountNodeId, binding.AccountPath, binding.AccountName, binding.AccountType)
                { IntercompanyRole = binding.Role }, "maker"));
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, audit,
            journalStore: engine.Store, consolidationGuard: service);
        return new(engine, drafts, workbench, new(service, drafts, workbench, configuration), calculation.Request, writes, bindings);

        IntercompanyAccountBindingDto Output(IntercompanyAccountRoleDto role, string path, string type)
            => new(Guid.NewGuid(), Guid.NewGuid(), 1, Fixture.OverlayBookId, role.ToString(), role, path, path, type,
                Fixture.Date.AddYears(-1), null, [], "tenant-test", "company-test", "maker", Fixture.Time, "Synthetic governed role");
        void AddIncome(bool creditor)
        {
            var book = creditor ? Fixture.FirstBookId : Fixture.SecondBookId;
            var entity = creditor ? Fixture.FirstId : Fixture.SecondId;
            var cp = creditor ? Fixture.SecondId : Fixture.FirstId;
            var id = Guid.NewGuid();
            var role = creditor ? IntercompanyAccountRoleDto.Revenue : IntercompanyAccountRoleDto.Expense;
            var binding = bindings.Single(x => x.LedgerBookId == book && x.Role == role);
            var monetary = bindings.Single(x => x.LedgerBookId == book && x.Role == (creditor ? IntercompanyAccountRoleDto.Receivable : IntercompanyAccountRoleDto.Payable));
            var dimensions = new LedgerLineDimensionSet(EntityId: entity.ToString("D"), CounterpartyId: cp.ToString("D"))
            {
                IntercompanyAgreementId = arrangement.CanonicalAgreementId,
                IntercompanyAgreementVersion = arrangement.CanonicalAgreementVersion,
                AccountingArrangementId = "aaaaaaaa-1234-1234-1234-123456789012",
                AccountingArrangementRevisionId = "bbbbbbbb-1234-1234-1234-123456789012",
                IntercompanyTransactionId = "fee-transaction-one"
            };
            var lines = new[]
            {
                new LedgerEntry(Guid.NewGuid(), id, Fixture.Time, new(monetary.AccountName, creditor ? LedgerAccountType.Asset : LedgerAccountType.Liability),
                    creditor ? 25m : 0m, creditor ? 0m : 25m, "Synthetic fee", dimensions with
                    { ChartAccountNodeId = monetary.ChartAccountNodeId, AccountBindingRevisionId = monetary.RevisionId.ToString("D") }),
                new LedgerEntry(Guid.NewGuid(), id, Fixture.Time, new(binding.AccountName, creditor ? LedgerAccountType.Revenue : LedgerAccountType.Expense),
                    creditor ? 0m : 25m, creditor ? 25m : 0m, "Synthetic fee", dimensions with
                    { ChartAccountNodeId = binding.ChartAccountNodeId, AccountBindingRevisionId = binding.RevisionId.ToString("D") })
            };
            engine.Records[book].Add(new(new(id, Fixture.Time, "Synthetic fee", lines, new(EffectiveDate: Fixture.Date)),
                book, Guid.NewGuid(), null, null, creditor ? 3 : 4, Fixture.Time));
        }
    }

    private sealed record GovernedWorkbenchFixture(Fixture Engine, InMemoryManualJournalEntryDraftStore Drafts,
        ManualJournalEntryWorkbenchService Workbench, ConsolidationWorkbenchService Bridge, ConsolidationRequestDto Request,
        List<LedgerJournalEntryWrite> Writes, List<IntercompanyAccountBindingDto> Bindings);
}

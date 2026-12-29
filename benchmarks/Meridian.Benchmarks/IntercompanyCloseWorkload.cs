using System.Reflection;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Consolidation;
using Meridian.FinancialOperations.Intercompany;
using Meridian.FinancialOperations.Ledger;
using Meridian.Ledger;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// One hub entity trading with <c>counterparties</c> affiliates through one approved arrangement each.
/// Every intercompany journal is posted in both books. One in five retains a reviewed legacy attribution
/// instead of arrangement pins, and one in ten is reversed by an exact inverse. The hub also holds the
/// same number of ordinary journals. The arrangement store is the shipped in-memory store, which
/// deserializes and re-verifies the retained hash chain on every read as the durable stores do.
/// </summary>
public sealed class IntercompanyCloseWorkload
{
    public const string Tenant = "tenant-bench";
    public const string Company = "company-bench";
    private const string Fund = "fund-bench";
    private const string Receivable = "Assets:Intercompany Receivable";
    private const string Payable = "Liabilities:Intercompany Payable";
    private const string Revenue = "Revenue:Intercompany Fees";
    private const string Expense = "Expense:Intercompany Fees";
    private const string Reserve = "Equity:Group Translation";
    private static readonly DateOnly AsOfDate = new(2026, 6, 30);
    private static readonly DateTimeOffset PostedAt = new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Since = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Random _random = new(42);
    private readonly Dictionary<Guid, LedgerBookRecord> _books = [];
    private readonly Dictionary<Guid, List<LedgerJournalEntryRecord>> _records = [];
    private readonly Dictionary<Guid, List<IntercompanyAccountBindingDto>> _bindings = [];
    private readonly Dictionary<Guid, List<LegacyIntercompanyAttributionDto>> _attributions = [];
    private readonly Dictionary<Guid, IntercompanyAgreementRevisionDto> _legal = [];
    private readonly List<ChartOfAccountsNodeDto> _chart = [];
    private readonly List<Guid> _entities = [];
    private readonly ILedgerJournalStore _journals;
    private long _sequence;
    private Guid _hubBook;
    private Guid _eliminationBook;
    private Guid _organization;
    private Guid _root;
    private Guid _period;

    private IntercompanyCloseWorkload() => _journals = Fake<ILedgerJournalStore>(ReadJournals);

    public IntercompanyBalanceScheduleService Schedule { get; private set; } = null!;
    public ConsolidationService Consolidation { get; private set; } = null!;
    public ConsolidationRequestDto ConsolidationRequest => new(_organization, _root, _eliminationBook, _period, AsOfDate);

    /// <summary>Retained arrangement histories and legal revisions read since the last reset.</summary>
    public int ArrangementReads { get; private set; }
    public int LegalReads { get; private set; }

    public void ResetReads() => (ArrangementReads, LegalReads) = (0, 0);

    public Task<IntercompanyBalanceScheduleDto> ReadScheduleAsync()
        => Schedule.GetAsync(Tenant, Company, null, _hubBook, AsOfDate);

    /// <param name="arrangementStore">Replaces the in-memory store, for example with a PostgreSQL store.</param>
    public static async Task<IntercompanyCloseWorkload> CreateAsync(int journals, int counterparties, int feeTransactions = 0,
        IIntercompanyAccountingArrangementStore? arrangementStore = null)
    {
        var workload = new IntercompanyCloseWorkload();
        await workload.BuildAsync(journals, counterparties, feeTransactions,
            arrangementStore ?? new InMemoryIntercompanyAccountingArrangementStore()).ConfigureAwait(false);
        return workload;
    }

    private async Task BuildAsync(int journals, int counterparties, int feeTransactions, IIntercompanyAccountingArrangementStore store)
    {
        (_organization, _root, _period, _eliminationBook) = (NextGuid(), NextGuid(), NextGuid(), NextGuid());
        for (var index = 0; index < 200; index++)
            _chart.Add(new($"node-{index}", $"Expense:Ordinary {index}", $"Expense:Ordinary {index}", "Expense"));
        AddChart(IntercompanyAccountRoleDto.Receivable, Receivable, "Asset");
        AddChart(IntercompanyAccountRoleDto.Payable, Payable, "Liability");
        AddChart(IntercompanyAccountRoleDto.Revenue, Revenue, "Revenue");
        AddChart(IntercompanyAccountRoleDto.Expense, Expense, "Expense");

        var hub = AddEntity();
        _hubBook = _books.Values.Single().LedgerBookId;
        var arrangements = new List<ResolvedIntercompanyAccountingArrangementDto>();
        var affiliateBooks = new List<Guid>();
        for (var index = 0; index < counterparties; index++)
        {
            var affiliate = AddEntity();
            affiliateBooks.Add(_books.Values.Last().LedgerBookId);
            arrangements.Add(await ApproveAsync(store, hub, affiliate, _hubBook, affiliateBooks[index], index).ConfigureAwait(false));
        }

        for (var index = 0; index < journals; index++)
        {
            var side = index % counterparties;
            var arrangement = arrangements[side];
            var date = AsOfDate.AddDays(-(index / counterparties % 60));
            var amount = 100m + index % 997 + 0.01m * (index % 100);
            var legacy = index % 5 == 0;
            var reversed = index % 10 == 3;
            Post(_hubBook, hub, _entities[side + 1], arrangement, date, Receivable, LedgerAccountType.Asset, amount, legacy, reversed, null);
            Post(affiliateBooks[side], _entities[side + 1], hub, arrangement, date, Payable, LedgerAccountType.Liability, -amount, legacy, reversed, null);
            Append(_hubBook, date, [Line(new($"Expense:Ordinary {index % 200}", LedgerAccountType.Expense), 25m, new(EntityId: hub.ToString("D"))),
                Line(new("Assets:Cash", LedgerAccountType.Asset), -25m, new(EntityId: hub.ToString("D")))]);
        }
        for (var index = 0; index < feeTransactions; index++)
        {
            var side = index % counterparties;
            var date = AsOfDate.AddDays(-(index / counterparties % 60));
            Post(_hubBook, hub, _entities[side + 1], arrangements[side], date, Revenue, LedgerAccountType.Revenue, -75m, false, false, $"fee-{index}");
            Post(affiliateBooks[side], _entities[side + 1], hub, arrangements[side], date, Expense, LedgerAccountType.Expense, 75m, false, false, $"fee-{index}");
        }
        Compose(store);
        await ComposeConsolidationAsync().ConfigureAwait(false);
    }

    /// <summary>Posts the elimination proposed now, so the next calculation reads a populated elimination book.</summary>
    public async Task PostEliminationAsync()
    {
        var calculation = await Consolidation.CalculateAsync(ConsolidationRequest).ConfigureAwait(false);
        var draft = await Consolidation.BuildDraftAsync(calculation, "maker", Tenant, Company).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The workload must propose an elimination.");
        var id = draft.JournalEntryId;
        var types = calculation.Evidence.AccountBindings!.Where(x => x.LedgerBookId == _eliminationBook)
            .ToDictionary(x => x.AccountPath, x => Enum.Parse<LedgerAccountType>(x.AccountType));
        var lines = draft.Lines.Select(line => new LedgerEntry(NextGuid(), id, PostedAt, new(line.AccountPath, types[line.AccountPath]),
            line.Side == AccountingTemplateLineSideDto.Debit ? line.Amount : 0m,
            line.Side == AccountingTemplateLineSideDto.Credit ? line.Amount : 0m, "Elimination",
            new LedgerLineDimensionSet(EntityId: line.EntityId, CounterpartyId: line.Dimensions!.CounterpartyId)
            {
                AccountingArrangementId = line.Dimensions.AccountingArrangementId,
                AccountingArrangementRevisionId = line.Dimensions.AccountingArrangementRevisionId,
                ChartAccountNodeId = line.Dimensions.ChartAccountNodeId,
                AccountBindingRevisionId = line.Dimensions.AccountBindingRevisionId,
                IntercompanyTransactionId = line.Dimensions.IntercompanyTransactionId
            })).ToArray();
        _records[_eliminationBook].Add(new(new JournalEntry(id, PostedAt, "Elimination", lines,
                new JournalEntryMetadata(EffectiveDate: AsOfDate, Tags: new Dictionary<string, string>
                {
                    [ConsolidationService.EvidenceTag] = draft.ConsolidationEvidenceJson!,
                    [ConsolidationService.DigestTag] = draft.ConsolidationEvidenceDigest!
                })), _eliminationBook, _period, null, null, ++_sequence, PostedAt));
    }

    private void Compose(IIntercompanyAccountingArrangementStore store)
    {
        var owners = Fake<IFundProfileTenancyRegistry>((_, args) =>
            Task.FromResult<FundProfileOwnership?>(new((string)args[0]!, Tenant, Company)));
        var configuration = Fake<IAccountingConfigurationStore>((_, args) => Task.FromResult<AccountingConfigurationWorkspaceDto?>(
            new((string)args[0]!, (Guid?)args[1], AccountingConfigurationStatusDto.Active, "v1", PostedAt, [], _chart, [], [], [], [])));
        var counted = Fake<IIntercompanyAccountingArrangementStore>((name, args) =>
        {
            if (name == nameof(IIntercompanyAccountingArrangementStore.AcquireAuthorityLeaseAsync))
                return store.AcquireAuthorityLeaseAsync((CancellationToken)args[0]!);
            ArrangementReads++;
            return store.GetAsync((string)args[0]!, (Guid)args[1]!, (CancellationToken)args[2]!);
        });
        var legal = Fake<IIntercompanyAccountingArrangementLegalAuthority>((_, args) =>
        {
            LegalReads++;
            return Task.FromResult(_legal[((IntercompanyCanonicalAgreementReferenceDto)args[1]!).AgreementId]);
        });
        Arrangements = new(counted, Fake<IIntercompanyAccountingArrangementScopeAuthority>(static (name, _) => throw new NotSupportedException(name)), legal);
        BindingStore = Fake<IIntercompanyAccountBindingStore>((name, args) => name switch
        {
            nameof(IIntercompanyAccountBindingStore.AcquireAuthorityLeaseAsync) => Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance),
            _ => Task.FromResult<IReadOnlyList<IntercompanyAccountBindingDto>>(_bindings[(Guid)args[0]!])
        });
        AttributionStore = Fake<ILegacyIntercompanyAttributionStore>((name, args) =>
            name == nameof(ILegacyIntercompanyAttributionStore.AcquireAuthorityLeaseAsync)
                ? Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance)
                : Task.FromResult<IReadOnlyList<LegacyIntercompanyAttributionDto>>(_attributions.GetValueOrDefault((Guid)args[0]!) ?? []));
        Schedule = new(_journals, Arrangements, BindingStore, configuration, owners, counted, AttributionStore);
    }

    private IntercompanyAccountingArrangementService Arrangements { get; set; } = null!;
    private IIntercompanyAccountBindingStore BindingStore { get; set; } = null!;
    private ILegacyIntercompanyAttributionStore AttributionStore { get; set; } = null!;

    private async Task ComposeConsolidationAsync()
    {
        const string version = "w10-v4";
        _books[_eliminationBook] = new(_eliminationBook, Fund, _root, FundStructureNodeKindDto.Fund, "Eliminations", "USD", Since, Since,
            AccountingPolicyId: "governed-bench", AccountingPolicyVersion: version);
        _records[_eliminationBook] = [];
        _bindings[_eliminationBook] = [Binding(_eliminationBook, IntercompanyAccountRoleDto.Receivable, Receivable, "Asset"),
            Binding(_eliminationBook, IntercompanyAccountRoleDto.Payable, Payable, "Liability"),
            Binding(_eliminationBook, IntercompanyAccountRoleDto.Revenue, Revenue, "Revenue"),
            Binding(_eliminationBook, IntercompanyAccountRoleDto.Expense, Expense, "Expense"),
            Binding(_eliminationBook, IntercompanyAccountRoleDto.TranslationReserve, Reserve, "Equity")];
        var policies = new AccountingPolicyService();
        AccountingPolicyRuleDto Rule(string id) => new(id, AccountingTreatmentKindDto.ConsolidationElimination, version,
            RequiresEvidence: true, RequiresApproval: true, AllowsAutoPosting: false);
        await policies.CreatePolicyAsync(new(AccountingBasisKindDto.Primary, "governed-bench", version, "Benchmark policy",
            new DateOnly(1900, 1, 1), RulePack: new("governed-bench.rules", version,
                [Rule(ConsolidationService.RuleId), Rule(ConsolidationService.RevenueExpenseRuleId)]))).ConfigureAwait(false);
        var rates = new ConsolidationFxRateSetDto(NextGuid(), 1, Tenant, Company,
            [new(NextGuid(), "EUR", "USD", AsOfDate, 1.1m, ConsolidationFxRateKindDto.Closing, "evidence:closing")],
            "evidence:rates", "maker", "reviewer", PostedAt);
        var context = new ConsolidationFxContextDto(new(_eliminationBook, 1, Tenant, Company, AsOfDate.AddYears(-1), null,
            rates.RateSetId, 1, new("group-fx", "v1", "USD", 2, TranslationReserveAccount: Reserve), "reviewer", PostedAt), rates);
        var structure = Fake<IFundStructureService>((_, _) => Task.FromResult(Graph()));
        Consolidation = new(new(structure), _journals, policies,
            new AccountingJournalDraftService(policies, new AccountingBasisProjectionService(policies)), BindingStore,
            Fake<IConsolidationFxAuthority>((_, _) => Task.FromResult(context)), AttributionStore, arrangements: Arrangements);
    }

    private OrganizationStructureGraphDto Graph()
    {
        var business = new Guid("22222222-2222-2222-2222-222222222222");
        FundStructureNodeDto Node(Guid id, FundStructureNodeKindDto kind) => new(id, kind, "CODE", "Name", null, true, Since, null);
        OwnershipLinkDto Link(Guid parent, Guid child, OwnershipRelationshipTypeDto type = OwnershipRelationshipTypeDto.Owns)
            => new(parent == _root ? child : parent, parent, child, type, 100m, true, Since, null, null);
        return new([new(_organization, "ORG", "Group", "USD", true, Since, null, [business])],
            [new(business, _organization, BusinessKindDto.FundManager, "BUS", "Business", "USD", true, Since, null, [], [_root], [])],
            [], [new(_root, business, "FUND", "Root", "USD", true, Since, null, [], [], _entities, [], [])], [], [],
            _entities.Select(id => new LegalEntitySummaryDto(id, LegalEntityTypeDto.Vehicle, "CODE", "Entity", "US", "USD", true, Since, null)).ToArray(),
            [], [], [Node(_organization, FundStructureNodeKindDto.Organization), Node(business, FundStructureNodeKindDto.Business),
                Node(_root, FundStructureNodeKindDto.Fund), .. _entities.Select(id => Node(id, FundStructureNodeKindDto.Entity))],
            [Link(_organization, business), Link(business, _root, OwnershipRelationshipTypeDto.Operates), .. _entities.Select(id => Link(_root, id))], []);
    }

    private object? ReadJournals(string name, object?[] args) => name switch
    {
        nameof(ILedgerJournalStore.GetLedgerBookAsync) => Task.FromResult(_books.GetValueOrDefault((Guid)args[0]!)),
        nameof(ILedgerJournalStore.QueryAsync) => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(
            _records[((LedgerJournalEntryQuery)args[0]!).LedgerBookId!.Value].ToArray()),
        nameof(ILedgerJournalStore.GetPeriodAsync) => Task.FromResult<LedgerAccountingPeriod?>(new(_period, _eliminationBook, 2026, 6, "June",
            new DateOnly(2026, 6, 1), AsOfDate, "Open", PostedAt, null, 0)),
        nameof(ILedgerJournalStore.ListLedgerBooksAsync) => Task.FromResult<IReadOnlyList<LedgerBookRecord>>(
            _books.Values.Where(book => args[1] is not Guid node || book.FundStructureNodeId == node).ToArray()),
        _ => throw new NotSupportedException(name)
    };

    private void Post(Guid book, Guid entity, Guid counterparty, ResolvedIntercompanyAccountingArrangementDto arrangement, DateOnly date,
        string account, LedgerAccountType type, decimal signed, bool legacy, bool reversed, string? transaction)
    {
        var binding = _bindings[book].Single(item => item.AccountName == account);
        var dimensions = new LedgerLineDimensionSet(EntityId: entity.ToString("D"), CounterpartyId: counterparty.ToString("D"))
        { ChartAccountNodeId = binding.ChartAccountNodeId, IntercompanyTransactionId = transaction };
        if (!legacy)
            dimensions = dimensions with
            {
                AccountBindingRevisionId = binding.RevisionId.ToString("D"),
                AccountingArrangementId = arrangement.ArrangementId.ToString("D"),
                AccountingArrangementRevisionId = arrangement.RevisionId.ToString("D"),
                IntercompanyAgreementId = arrangement.CanonicalAgreementId,
                IntercompanyAgreementVersion = arrangement.CanonicalAgreementVersion
            };
        var cash = new LedgerLineDimensionSet(EntityId: entity.ToString("D"));
        var record = Append(book, date, [Line(new(account, type), signed, dimensions), Line(new("Assets:Cash", LedgerAccountType.Asset), -signed, cash)]);
        if (reversed)
            Append(book, date, [Line(new(account, type), -signed, dimensions), Line(new("Assets:Cash", LedgerAccountType.Asset), signed, cash)],
                record.Entry.JournalEntryId);
        if (!legacy)
            return;
        if (!_attributions.TryGetValue(book, out var facts))
            _attributions[book] = facts = [];
        facts.Add(new(NextGuid(), 1, book, record.Entry.JournalEntryId, record.Entry.Lines[0].EntryId,
            LegacyIntercompanyAttributionRules.SourceDigest(_books[book], record, record.Entry.Lines[0]), arrangement.ArrangementId,
            arrangement.RevisionId, binding.RevisionId, binding.ChartAccountNodeId, "legacy-transaction", "preparer", "reviewer", PostedAt,
            "evidence:legacy", Tenant, Company)
        {
            IntercompanyAgreementId = arrangement.CanonicalAgreementId,
            IntercompanyAgreementVersion = arrangement.CanonicalAgreementVersion,
            IntercompanyAgreementPayloadHash = arrangement.CanonicalPayloadHash
        });
    }

    private readonly record struct DraftLine(LedgerAccount Account, decimal Signed, LedgerLineDimensionSet Dimensions);
    private static DraftLine Line(LedgerAccount account, decimal signed, LedgerLineDimensionSet dimensions) => new(account, signed, dimensions);

    private LedgerJournalEntryRecord Append(Guid book, DateOnly date, DraftLine[] lines, Guid? source = null)
    {
        var id = NextGuid();
        var entry = new JournalEntry(id, PostedAt, "Synthetic", lines.Select(line => new LedgerEntry(NextGuid(), id, PostedAt, line.Account,
            Math.Max(line.Signed, 0m), Math.Max(-line.Signed, 0m), "Synthetic", line.Dimensions)).ToArray(), new JournalEntryMetadata(EffectiveDate: date));
        var record = new LedgerJournalEntryRecord(entry, book, _period, null, null, ++_sequence, PostedAt, SourceJournalEntryId: source);
        _records[book].Add(record);
        return record;
    }

    private Guid AddEntity()
    {
        var (entity, book) = (NextGuid(), NextGuid());
        _entities.Add(entity);
        _books[book] = new(book, Fund, entity, FundStructureNodeKindDto.Entity, "Entity book", "USD", Since, Since);
        _records[book] = [];
        _bindings[book] = [Binding(book, IntercompanyAccountRoleDto.Receivable, Receivable, "Asset"),
            Binding(book, IntercompanyAccountRoleDto.Payable, Payable, "Liability"),
            Binding(book, IntercompanyAccountRoleDto.Revenue, Revenue, "Revenue"),
            Binding(book, IntercompanyAccountRoleDto.Expense, Expense, "Expense")];
        return entity;
    }

    private void AddChart(IntercompanyAccountRoleDto role, string name, string type)
        => _chart.Add(new(role.ToString(), name, name, type, IntercompanyRole: role));

    private IntercompanyAccountBindingDto Binding(Guid book, IntercompanyAccountRoleDto role, string name, string type)
        => new(NextGuid(), NextGuid(), 1, book, role.ToString(), role, name, name, type, new(2025, 1, 1), null, [], Tenant, Company,
            "reviewer", Since, "Synthetic mapping");

    private async Task<ResolvedIntercompanyAccountingArrangementDto> ApproveAsync(IIntercompanyAccountingArrangementStore store,
        Guid one, Guid two, Guid bookOne, Guid bookTwo, int index)
    {
        var legal = new IntercompanyAgreementRevisionDto(NextGuid(), 1, null, null, IntercompanyAgreementActionDto.Activate,
            new($"agreement-{index}", $"Agreement {index}", one, "Hub", two, "Affiliate", IntercompanyAgreementTypeDto.CostShare, "USD",
                DateOnly.FromDateTime(Since.UtcDateTime), null, new(ScheduleDescription: "Monthly", SettlementDays: 30)),
            NextGuid(), new string('a', 64), ["preparer"], "submitter", "reviewer", Since, "Synthetic terms");
        _legal[legal.AgreementId] = legal;
        var approved = new IntercompanyAccountingArrangementDto(NextGuid(), _organization, $"arrangement-{index}",
            IntercompanyAccountingTemplateKindDto.ManagementFee, legal.AgreementId, 1, legal.PayloadHash, Since, null, NextGuid(), 1, 3,
            IntercompanyAccountingArrangementStatusDto.Approved, [Mapping(one, bookOne), Mapping(two, bookTwo)],
            "preparer", Since, "reviewer", Since, "reviewer", Since);
        var draft = approved with { Version = 1, Status = IntercompanyAccountingArrangementStatusDto.Draft, ApprovedBy = null, ApprovedAt = null };
        IntercompanyAccountingArrangementEventDto Event(IntercompanyAccountingArrangementActionDto action, IntercompanyAccountingArrangementDto snapshot)
            => new(NextGuid(), new string('d', 64), action, "reviewer", Since, null, snapshot);
        await store.AppendAsync(Tenant, 0, Event(IntercompanyAccountingArrangementActionDto.Create, draft)).ConfigureAwait(false);
        await store.AppendAsync(Tenant, 1, Event(IntercompanyAccountingArrangementActionDto.Submit,
            draft with { Version = 2, Status = IntercompanyAccountingArrangementStatusDto.Submitted })).ConfigureAwait(false);
        await store.AppendAsync(Tenant, 2, Event(IntercompanyAccountingArrangementActionDto.Approve, approved)).ConfigureAwait(false);
        return new(approved, legal);

        static IntercompanyPartyMappingDto Mapping(Guid entity, Guid book) => new(entity, book, "Receivable", "Payable",
            RevenueAccountNodeId: "Revenue", ExpenseAccountNodeId: "Expense");
    }

    private Guid NextGuid()
    {
        Span<byte> bytes = stackalloc byte[16];
        _random.NextBytes(bytes);
        return new Guid(bytes);
    }

    private static T Fake<T>(Func<string, object?[], object?> handler) where T : class
    {
        var proxy = DispatchProxy.Create<T, DelegatingProxy>();
        ((DelegatingProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    /// <summary>Answers interface members from a delegate; unhandled members throw through the delegate.</summary>
    public class DelegatingProxy : DispatchProxy
    {
        internal Func<string, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!.Name, args ?? []);
    }
}

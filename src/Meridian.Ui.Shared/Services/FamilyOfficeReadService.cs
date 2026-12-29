using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Application.FundStructure;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Assembles the cross-surface single-family-office read model from existing structure,
/// account, portfolio, ledger, and reconciliation seams.
/// </summary>
public sealed partial class FamilyOfficeReadService
{
    private const string EmptyStateGuidance = "Configure a FamilyOffice client and link its entities, funds, accounts, ownership percentages, statements, valuations, and evidence before using the family-office workstation.";
    private static readonly DateOnly FallbackAsOfDate = new(1970, 1, 1);

    private readonly IFundStructureService? _fundStructureService;
    private readonly IFundAccountService? _fundAccountService;
    private readonly StrategyRunReadService? _strategyRunReadService;
    private readonly TimeProvider _timeProvider;
    private readonly IPrivateCapitalLifecycleSource? _privateCapitalSource;
    private readonly HouseholdBrokerageAccountReader? _brokerageAccounts;
    private readonly IAccountReturnHistorySource? _returnHistory;
    private readonly RecordedPositionReader? _observedPositions;

    public FamilyOfficeReadService(
        IFundStructureService? fundStructureService,
        IFundAccountService? fundAccountService,
        StrategyRunReadService? strategyRunReadService = null,
        TimeProvider? timeProvider = null,
        IPrivateCapitalLifecycleSource? privateCapitalSource = null,
        HouseholdBrokerageAccountReader? brokerageAccounts = null,
        IAccountReturnHistorySource? returnHistory = null,
        RecordedPositionReader? observedPositions = null)
    {
        _fundStructureService = fundStructureService;
        _fundAccountService = fundAccountService;
        _strategyRunReadService = strategyRunReadService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _privateCapitalSource = privateCapitalSource;
        _brokerageAccounts = brokerageAccounts;
        _returnHistory = returnHistory;
        _observedPositions = observedPositions;
    }

    public async Task<FamilyOfficeOverviewDto> GetOverviewAsync(CancellationToken ct = default, Guid? familyOfficeId = null,
        DateOnly? ownershipAsOf = null)
    {
        var generatedAt = _timeProvider.GetUtcNow();
        if (_fundStructureService is null)
        {
            return BuildEmptyOverview(generatedAt, ["Family-office structure service is not registered."]);
        }

        var today = DateOnly.FromDateTime(generatedAt.UtcDateTime);
        if (ownershipAsOf > today)
            throw new ArgumentOutOfRangeException(nameof(ownershipAsOf), "Ownership structure date cannot be in the future.");
        var structureAt = ownershipAsOf is { } requested && requested < today
            ? new DateTimeOffset(requested.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)) : generatedAt;
        var graph = await _fundStructureService
            .GetOrganizationStructureAsync(new OrganizationStructureQuery(ActiveOnly: true, AsOf: generatedAt), ct)
            .ConfigureAwait(false);

        var familyClients = graph.Clients
            .Where(static client => client.ClientSegmentKind is ClientSegmentKind.FamilyOffice or ClientSegmentKind.IndividualInvestor)
            .OrderBy(static client => client.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (familyClients.Length == 0)
        {
            return BuildEmptyOverview(generatedAt, ["No FamilyOffice or IndividualInvestor client segment is configured in the fund-structure graph."]);
        }

        var choices = familyClients.Select(static client => new FamilyOfficeClientOptionDto(client.ClientId.ToString("D"), client.Name)).ToArray();
        var familyClient = familyOfficeId.HasValue
            ? familyClients.FirstOrDefault(client => client.ClientId == familyOfficeId.Value)
            : SelectDefaultClient(familyClients);
        if (familyClient is null)
            return BuildEmptyOverview(generatedAt, [familyOfficeId.HasValue
                ? "The selected family office is unavailable in the current authorized scope."
                : "Select a family office before reading its ownership and balances."]) with
            { AvailableClients = choices };

        var warnings = new List<string>();
        if (ownershipAsOf is not null)
            warnings.Add("Ownership structure uses the selected effective date; financial balances retain their independently supplied as-of and valuation dates.");

        var asOfDate = DateOnly.FromDateTime(generatedAt.UtcDateTime);
        var relevant = SelectRelevantGraph(graph, familyClient, warnings);
        var entities = BuildEntities(relevant, warnings);
        var ownershipGraph = BuildOwnershipGraph(relevant, asOfDate);
        if (ownershipAsOf is not null)
        {
            var historicalGraph = await _fundStructureService.GetOrganizationStructureAsync(
                new OrganizationStructureQuery(ActiveOnly: false, AsOf: structureAt), ct).ConfigureAwait(false);
            var historicalClient = historicalGraph.Clients.FirstOrDefault(client => client.ClientId == familyClient.ClientId);
            if (historicalClient is not null)
                ownershipGraph = BuildOwnershipGraph(SelectRelevantGraph(historicalGraph, historicalClient, warnings), ownershipAsOf.Value);
            else
            {
                ownershipGraph = new FamilyOwnershipGraphDto(ownershipAsOf.Value, [], [], []);
                warnings.Add("The selected family-office identity has no ownership structure at the selected date; financial population remains current.");
            }
        }
        if (ownershipGraph.Edges.Any(edge => !ownershipGraph.Nodes.Any(node => node.NodeId == edge.SourceNodeId)
            || !ownershipGraph.Nodes.Any(node => node.NodeId == edge.TargetNodeId)))
            warnings.Add("One or more ownership relationships reach a node outside the available family-office structure; the legal path is incomplete.");
        var evidenceLinks = BuildStructureEvidenceLinks(relevant, asOfDate);
        var brokerage = await ReadBrokerageAccountsAsync(relevant.Accounts, warnings, ct).ConfigureAwait(false);
        var accountContexts = (await BuildAccountContextsAsync(relevant.Accounts, brokerage, generatedAt, ct).ConfigureAwait(false))
            .Select(context => context with
            {
                HasDuplicateLink = brokerage.Duplicates.Contains(context.Account.AccountId),
                IsPaper = context.IsPaper || brokerage.Paper.Contains(context.Account.AccountId)
            })
            .ToArray();
        if (relevant.Accounts.Count > 0 && accountContexts.Length == 0)
        {
            warnings.Add("Family-office accounts are linked, but the fund-account read service is unavailable, so balances, cash, liabilities, reconciliation, and evidence completeness cannot be assembled.");
        }

        var accounts = accountContexts.Select(static context => context.Summary).ToArray();
        var publicAssets = BuildPublicAssets(accountContexts, familyClient.BaseCurrency, warnings);
        var privateAssets = BuildPrivateAssets(relevant, asOfDate, warnings);
        var source = _privateCapitalSource is null
            ? new PrivateCapitalLifecycleRead([], [], ["No retained private-capital lifecycle source is registered; balances are unavailable."], IsAvailable: false)
            : await _privateCapitalSource.ReadAsync(familyClient.ClientId.ToString("D"),
                entities.Select(static entity => entity.EntityId).ToHashSet(StringComparer.Ordinal), asOfDate, generatedAt, ct,
                historicalEntityScope: async (date, token) =>
                {
                    var historicalAt = date < today
                        ? new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc)) : generatedAt;
                    var historical = await _fundStructureService.GetOrganizationStructureAsync(
                        new OrganizationStructureQuery(ActiveOnly: false, AsOf: historicalAt), token).ConfigureAwait(false);
                    // The structure service applies current identity/tenant authorization even for
                    // historical reads. A source's family label never grants historical membership.
                    var client = historical.Clients.FirstOrDefault(value => value.ClientId == familyClient.ClientId);
                    return client is null ? new HashSet<string>(StringComparer.Ordinal)
                        : BuildEntities(SelectRelevantGraph(historical, client, []), [])
                            .Select(static entity => entity.EntityId).ToHashSet(StringComparer.Ordinal);
                }).ConfigureAwait(false);
        warnings.AddRange(source.Warnings);
        var commitments = BuildCommitments(relevant, asOfDate, source.Commitments, warnings);
        // Paper accounts need no evidence or reconciliation, so they never hold back the real household.
        var realAccounts = accountContexts.Where(static context => !context.IsPaper).Select(static context => context.Summary).ToArray();
        var paperIds = accountContexts.Where(static context => context.IsPaper).Select(static context => context.Summary.AccountId).ToHashSet(StringComparer.Ordinal);
        AddEvidenceAndReconciliationWarnings(realAccounts,
            publicAssets.Where(asset => asset.AccountId is null || !paperIds.Contains(asset.AccountId)).ToArray(),
            privateAssets, commitments, warnings);
        var balanceSheet = BuildBalanceSheet(familyClient, accountContexts, privateAssets, commitments, source.IsAvailable, warnings, generatedAt, asOfDate);
        if (!brokerage.IsChecked)
            balanceSheet = balanceSheet with { EvidenceCompleteness = "Partial" };
        var coverage = BuildAccountCoverage(graph, relevant, accountContexts, brokerage, familyClient.BaseCurrency, today, warnings);
        var readiness = BuildReadiness(warnings, evidenceLinks, generatedAt, realAccounts, entities.Count, balanceSheet);

        return new FamilyOfficeOverviewDto(
            FamilyOfficeId: familyClient.ClientId.ToString("D"),
            DisplayName: familyClient.Name,
            BaseCurrency: familyClient.BaseCurrency,
            AsOfDate: asOfDate,
            BalanceSheet: balanceSheet,
            Entities: entities,
            OwnershipGraph: ownershipGraph,
            Accounts: accounts,
            PublicAssets: publicAssets,
            PrivateAssets: privateAssets,
            CapitalCommitments: commitments,
            RecentCapitalActivity: source.Activities,
            Readiness: readiness,
            EvidenceLinks: evidenceLinks,
            AvailableClients: choices,
            AccountCoverage: coverage);
    }

    public async Task<FamilyOfficeBalanceSheetResponseDto> GetBalanceSheetAsync(CancellationToken ct = default, Guid? familyOfficeId = null)
    {
        var overview = await GetOverviewAsync(ct, familyOfficeId).ConfigureAwait(false);
        return new FamilyOfficeBalanceSheetResponseDto(overview.BalanceSheet, BuildEndpointState(overview));
    }

    public async Task<FamilyOfficeEntitiesResponseDto> GetEntitiesAsync(CancellationToken ct = default, Guid? familyOfficeId = null)
    {
        var overview = await GetOverviewAsync(ct, familyOfficeId).ConfigureAwait(false);
        return new FamilyOfficeEntitiesResponseDto(overview.Entities, BuildEndpointState(overview));
    }

    public async Task<FamilyOfficeOwnershipGraphResponseDto> GetOwnershipGraphAsync(CancellationToken ct = default, Guid? familyOfficeId = null)
    {
        var overview = await GetOverviewAsync(ct, familyOfficeId).ConfigureAwait(false);
        return new FamilyOfficeOwnershipGraphResponseDto(overview.OwnershipGraph, BuildEndpointState(overview));
    }

    private static FamilyOfficeEndpointStateDto BuildEndpointState(FamilyOfficeOverviewDto overview)
    {
        var isEmpty = overview.Entities.Count == 0;
        return new FamilyOfficeEndpointStateDto(
            IsEmpty: isEmpty,
            EmptyStateGuidance: isEmpty ? EmptyStateGuidance : null,
            Warnings: overview.Readiness.Blockers,
            GeneratedAtUtc: overview.Readiness.GeneratedAtUtc);
    }

    private FamilyOfficeOverviewDto BuildEmptyOverview(DateTimeOffset generatedAt, IReadOnlyList<string> warnings)
    {
        var asOfDate = DateOnly.FromDateTime(generatedAt.UtcDateTime);
        var stateEvidence = new FamilyOfficeEvidenceLinkDto(
            EvidenceId: "family-office-empty-state",
            SourceSystem: "fund-structure",
            SourceDocumentId: null,
            Label: "Family-office configuration is missing",
            EvidenceType: "configuration-guidance",
            Route: "/settings/fund-structure",
            CapturedAtUtc: generatedAt,
            AsOfDate: asOfDate,
            ValuationDate: null,
            CompletenessStatus: "Missing");

        var balanceSheet = new FamilyBalanceSheetDto(
            FamilyOfficeId: "family-office-unconfigured",
            BaseCurrency: "USD",
            TotalAssets: 0m,
            TotalLiabilities: 0m,
            NetWorth: 0m,
            LiquidAssets: 0m,
            MarketableSecurities: 0m,
            PrivateAssets: 0m,
            RealAssets: 0m,
            CashAndEquivalents: 0m,
            UnfundedCommitments: 0m,
            SourceSystem: "empty-state",
            SourceDocumentId: null,
            AsOfDate: asOfDate,
            ValuationDate: null,
            EvidenceCompleteness: "Missing",
            ReconciliationStatus: "NotConfigured",
            LastReviewedBy: null,
            LastReviewedAtUtc: null);

        var readiness = new FamilyOfficeReadinessDto(
            Status: "NotConfigured",
            EvidenceCompleteness: "Missing",
            ReconciliationStatus: "NotConfigured",
            OpenExceptionCount: warnings.Count,
            ItemsNeedingReviewCount: warnings.Count,
            GeneratedAtUtc: generatedAt,
            LastReviewedBy: null,
            LastReviewedAtUtc: null,
            Blockers: [EmptyStateGuidance, .. warnings],
            EvidenceLinks: [stateEvidence]);

        return new FamilyOfficeOverviewDto(
            FamilyOfficeId: "family-office-unconfigured",
            DisplayName: "Family office setup required",
            BaseCurrency: "USD",
            AsOfDate: asOfDate,
            BalanceSheet: balanceSheet,
            Entities: [],
            OwnershipGraph: new FamilyOwnershipGraphDto(asOfDate, [], [], [stateEvidence]),
            Accounts: [],
            PublicAssets: [],
            PrivateAssets: [],
            CapitalCommitments: [],
            RecentCapitalActivity: [],
            Readiness: readiness,
            EvidenceLinks: [stateEvidence]);
    }

    private static RelevantFamilyGraph SelectRelevantGraph(OrganizationStructureGraphDto graph, ClientSummaryDto familyClient, List<string> warnings)
    {
        var clientId = familyClient.ClientId;
        var business = graph.Businesses.FirstOrDefault(b => b.BusinessId == familyClient.BusinessId);
        // Client membership is explicit and shallow. A legal Client -> Portfolio link
        // remains relevant when the portfolio's sole operating parent is a fund/sleeve/
        // vehicle. Neither a shared business nor arbitrary Owns reachability grants scope.
        var directPortfolioIds = familyClient.InvestmentPortfolioIds.ToHashSet();
        directPortfolioIds.UnionWith(graph.OwnershipLinks.Where(link => link.ParentNodeId == clientId
            && link.RelationshipType == OwnershipRelationshipTypeDto.Owns).Select(static link => link.ChildNodeId));
        var portfolios = graph.InvestmentPortfolios.Where(portfolio => portfolio.ClientId == clientId
            || directPortfolioIds.Contains(portfolio.InvestmentPortfolioId)).ToArray();
        var portfolioIds = portfolios.Select(static portfolio => portfolio.InvestmentPortfolioId).ToHashSet();

        // A shared entity/fund is context, never authority to collect all of its accounts.
        var accountIds = portfolios.SelectMany(static portfolio => portfolio.AccountIds).ToHashSet();
        accountIds.UnionWith(graph.OwnershipLinks.Where(link => portfolioIds.Contains(link.ParentNodeId)
            && link.RelationshipType is OwnershipRelationshipTypeDto.Operates
                or OwnershipRelationshipTypeDto.CustodiesFor or OwnershipRelationshipTypeDto.ClearsFor)
            .Select(static link => link.ChildNodeId));
        var accounts = graph.Accounts.Where(account => accountIds.Contains(account.AccountId)
            || (Guid.TryParse(account.PortfolioId, out var portfolioId) && portfolioIds.Contains(portfolioId)))
            .OrderBy(static account => account.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        accountIds = accounts.Select(static account => account.AccountId).ToHashSet();

        // Resolve only the selected portfolios' retained structural parents. These nodes
        // explain legal paths without adding their other portfolios, entities or accounts.
        var vehicleIds = portfolios.Select(static portfolio => portfolio.VehicleId).OfType<Guid>()
            .Concat(accounts.Select(static account => account.VehicleId).OfType<Guid>()).ToHashSet();
        vehicleIds.UnionWith(graph.Vehicles.Where(vehicle => vehicle.InvestmentPortfolioIds.Any(portfolioIds.Contains))
            .Select(static vehicle => vehicle.VehicleId));
        vehicleIds.UnionWith(graph.OwnershipLinks.Where(link => portfolioIds.Contains(link.ChildNodeId)
            && link.RelationshipType == OwnershipRelationshipTypeDto.Owns
            && graph.Vehicles.Any(vehicle => vehicle.VehicleId == link.ParentNodeId)).Select(static link => link.ParentNodeId));
        var vehicles = graph.Vehicles.Where(vehicle => vehicleIds.Contains(vehicle.VehicleId)).ToArray();
        var sleeveIds = portfolios.Select(static portfolio => portfolio.SleeveId).OfType<Guid>()
            .Concat(accounts.Select(static account => account.SleeveId).OfType<Guid>()).ToHashSet();
        sleeveIds.UnionWith(graph.Sleeves.Where(sleeve => sleeve.InvestmentPortfolioIds.Any(portfolioIds.Contains))
            .Select(static sleeve => sleeve.SleeveId));
        sleeveIds.UnionWith(graph.OwnershipLinks.Where(link => portfolioIds.Contains(link.ChildNodeId)
            && link.RelationshipType == OwnershipRelationshipTypeDto.AllocatesTo
            && graph.Sleeves.Any(sleeve => sleeve.SleeveId == link.ParentNodeId)).Select(static link => link.ParentNodeId));
        var sleeves = graph.Sleeves.Where(sleeve => sleeveIds.Contains(sleeve.SleeveId)).ToArray();
        var fundIds = portfolios.Select(static portfolio => portfolio.FundId).OfType<Guid>()
            .Concat(accounts.Select(static account => account.FundId).OfType<Guid>())
            .Concat(vehicles.Select(static vehicle => vehicle.FundId))
            .Concat(sleeves.Select(static sleeve => sleeve.FundId)).ToHashSet();
        fundIds.UnionWith(graph.Funds.Where(fund => fund.InvestmentPortfolioIds.Any(portfolioIds.Contains))
            .Select(static fund => fund.FundId));
        fundIds.UnionWith(graph.OwnershipLinks.Where(link => portfolioIds.Contains(link.ChildNodeId)
            && link.RelationshipType == OwnershipRelationshipTypeDto.AllocatesTo
            && graph.Funds.Any(fund => fund.FundId == link.ParentNodeId)).Select(static link => link.ParentNodeId));
        var funds = graph.Funds.Where(fund => fundIds.Contains(fund.FundId)).ToArray();
        var entityIds = portfolios.Select(static portfolio => portfolio.EntityId).OfType<Guid>()
            .Concat(accounts.Select(static account => account.EntityId).OfType<Guid>())
            .Concat(vehicles.Select(static vehicle => vehicle.LegalEntityId)).ToHashSet();
        var entities = graph.Entities.Where(entity => entityIds.Contains(entity.EntityId)).ToArray();
        var nodeIds = new HashSet<Guid>([clientId]);
        if (business is not null)
            nodeIds.Add(business.BusinessId);
        nodeIds.UnionWith(funds.Select(static fund => fund.FundId));
        nodeIds.UnionWith(sleeves.Select(static sleeve => sleeve.SleeveId));
        nodeIds.UnionWith(vehicles.Select(static vehicle => vehicle.VehicleId));
        nodeIds.UnionWith(portfolioIds);
        nodeIds.UnionWith(entities.Select(static entity => entity.EntityId));
        nodeIds.UnionWith(accountIds);
        if (accounts.Length > 0)
            warnings.Add("Balances are unweighted source values for explicitly associated accounts; legal ownership percentages do not establish economic exposure.");

        if (graph.OwnershipLinks.Any(link => nodeIds.Contains(link.ParentNodeId) != nodeIds.Contains(link.ChildNodeId)))
            warnings.Add("Some ownership paths stop at the boundary of this client scope; unavailable counterparties are not disclosed.");
        var links = graph.OwnershipLinks
            .Where(link => nodeIds.Contains(link.ParentNodeId) && nodeIds.Contains(link.ChildNodeId))
            .OrderBy(static link => link.EffectiveFrom)
            .ThenBy(static link => link.OwnershipLinkId)
            .ToArray();
        var assignments = graph.Assignments.Where(assignment => nodeIds.Contains(assignment.NodeId)).ToArray();

        return new RelevantFamilyGraph(familyClient, business, funds, sleeves, vehicles, entities, portfolios, accounts, links, assignments);
    }

    private static IReadOnlyList<FamilyEntityDto> BuildEntities(RelevantFamilyGraph graph, List<string> warnings)
    {
        var linksByChild = graph.OwnershipLinks
            .GroupBy(static link => link.ChildNodeId)
            .ToDictionary(static group => group.Key, static group => group.First());
        var entities = new List<FamilyEntityDto>();

        AddEntity(graph.Client.ClientId, graph.Client.Name, "FamilyOfficeClient", null, null, graph.Client.BaseCurrency, graph.Business?.BusinessId, null, false, graph.Client.EffectiveFrom);
        if (graph.Business is not null)
        {
            AddEntity(graph.Business.BusinessId, graph.Business.Name, graph.Business.BusinessKind.ToString(), null, null, graph.Business.BaseCurrency, graph.Business.OrganizationId, null, true, graph.Business.EffectiveFrom);
        }

        foreach (var fund in graph.Funds)
        {
            AddEntity(fund.FundId, fund.Name, "Fund", null, null, fund.BaseCurrency, fund.BusinessId, linksByChild.GetValueOrDefault(fund.FundId)?.OwnershipPercent, true, fund.EffectiveFrom);
        }

        foreach (var entity in graph.LegalEntities)
        {
            AddEntity(entity.EntityId, entity.Name, entity.EntityType.ToString(), entity.Jurisdiction, null, entity.BaseCurrency, linksByChild.GetValueOrDefault(entity.EntityId)?.ParentNodeId, linksByChild.GetValueOrDefault(entity.EntityId)?.OwnershipPercent, false, entity.EffectiveFrom);
        }

        foreach (var account in graph.Accounts)
        {
            AddEntity(account.AccountId, account.DisplayName, $"Account:{account.AccountType}", null, null, account.BaseCurrency, account.EntityId ?? account.FundId, linksByChild.GetValueOrDefault(account.AccountId)?.OwnershipPercent, false, account.EffectiveFrom);
        }

        if (entities.Any(static entity => entity.ParentEntityId is not null && entity.OwnershipPercent is null))
        {
            warnings.Add("One or more entity ownership mappings are missing ownership percentages.");
        }

        return entities
            .OrderBy(static entity => entity.EntityType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entity => entity.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        void AddEntity(Guid id, string name, string type, string? jurisdiction, string? taxResidency, string currency, Guid? parentId, decimal? ownership, bool operating, DateTimeOffset effectiveFrom)
        {
            entities.Add(new FamilyEntityDto(
                EntityId: id.ToString("D"),
                DisplayName: name,
                EntityType: type,
                Jurisdiction: jurisdiction,
                TaxResidency: taxResidency,
                BaseCurrency: currency,
                ParentEntityId: parentId?.ToString("D"),
                OwnershipPercent: ownership,
                IsOperatingEntity: operating,
                EvidenceLinks:
                [
                    new FamilyOfficeEvidenceLinkDto(
                        EvidenceId: $"fund-structure:{id:D}",
                        SourceSystem: "fund-structure",
                        SourceDocumentId: null,
                        Label: $"{type} structure record effective {effectiveFrom:yyyy-MM-dd}",
                        EvidenceType: "structure-record",
                        Route: "/settings/fund-structure",
                        CapturedAtUtc: effectiveFrom,
                        AsOfDate: DateOnly.FromDateTime(effectiveFrom.UtcDateTime),
                        ValuationDate: null,
                        CompletenessStatus: "Complete")
                ]));
        }
    }

    private async Task<IReadOnlyList<AccountContext>> BuildAccountContextsAsync(
        IReadOnlyList<AccountSummaryDto> accounts, BrokerageCoverage brokerage, DateTimeOffset generatedAt, CancellationToken ct)
    {
        var contexts = new List<AccountContext>(accounts.Count);
        if (_fundAccountService is null)
        {
            return contexts;
        }

        var retainedResults = await _fundAccountService.GetReconciliationResultsForAccountsAsync(
            accounts.Select(account => account.AccountId).ToArray(), ct: ct).ConfigureAwait(false);
        var resultsByRun = retainedResults.ToLookup(result => result.ReconciliationRunId);
        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await _fundAccountService.GetLatestBalanceSnapshotAsync(account.AccountId, ct).ConfigureAwait(false);
            var reconciliationRuns = await _fundAccountService.GetReconciliationRunsAsync(account.AccountId, ct).ConfigureAwait(false);
            var reconciliationResults = reconciliationRuns.SelectMany(run => resultsByRun[run.ReconciliationRunId]).ToArray();
            var readiness = await _fundAccountService.GetReadinessAsync(account.AccountId, ct).ConfigureAwait(false);
            StrategyRunDetail? runDetail = null;
            if (_strategyRunReadService is not null && !string.IsNullOrWhiteSpace(account.RunId))
            {
                runDetail = await _strategyRunReadService.GetRunDetailAsync(account.RunId, ct).ConfigureAwait(false);
                // Simulated positions never complete a real balance.
                if (snapshot is not null && runDetail is not null && IsSimulated(runDetail))
                    runDetail = null;
            }

            var statementCheck = await ReadStatementCheckAsync(account.AccountId, reconciliationRuns, resultsByRun, ct).ConfigureAwait(false);
            contexts.Add(BuildAccountContext(account, snapshot, reconciliationRuns, reconciliationResults, readiness, runDetail, generatedAt, statementCheck) with
            {
                Holdings = await ReadHeldPositionsAsync(account, snapshot, brokerage, ct).ConfigureAwait(false)
            });
        }

        return contexts;
    }

    private static bool IsSimulated(StrategyRunDetail run) => run.Summary.Mode != StrategyRunMode.Live;

    private static AccountContext BuildAccountContext(
        AccountSummaryDto account,
        AccountBalanceSnapshotDto? snapshot,
        IReadOnlyList<AccountReconciliationRunDto> reconciliationRuns,
        IReadOnlyList<AccountReconciliationResultDto> reconciliationResults,
        AccountReadinessSnapshotDto? readiness,
        StrategyRunDetail? runDetail,
        DateTimeOffset generatedAt,
        StatementCheck? statementCheck)
    {
        var asOfDate = snapshot?.AsOfDate ?? (runDetail?.Portfolio is not null ? DateOnly.FromDateTime(runDetail.Portfolio.AsOf.UtcDateTime) : DateOnly.FromDateTime(generatedAt.UtcDateTime));
        var runPortfolio = runDetail?.Portfolio;
        var runCurrency = string.IsNullOrWhiteSpace(runPortfolio?.LedgerCurrency) ? account.BaseCurrency : runPortfolio.LedgerCurrency;
        var currency = TreasuryCashBasis.NormalizeCurrency(snapshot is null ? runCurrency : snapshot.Currency ?? account.BaseCurrency);
        // A run may complete a snapshot that lacks a securities value only when both are in one currency.
        var runSecurities = TreasuryCashBasis.NormalizeCurrency(runCurrency) == currency ? runPortfolio?.LongMarketValue : null;
        var cash = snapshot?.CashBalance ?? runPortfolio?.Cash ?? 0m;
        var reportedSecurities = snapshot?.SecuritiesMarketValue ?? runSecurities;
        var marketValue = reportedSecurities ?? 0m;
        var accrued = snapshot?.AccruedInterest ?? 0m;
        // Run equity already nets short positions; cash plus long value alone would count short-sale
        // proceeds as wealth.
        var securitiesFromRun = snapshot?.SecuritiesMarketValue is null && runSecurities is not null;
        var totalEquity = snapshot is null && runPortfolio is not null
            ? runPortfolio.TotalEquity
            : cash + marketValue + accrued + (snapshot?.PendingSettlement ?? 0m)
                + (securitiesFromRun ? runPortfolio!.ShortMarketValue : 0m);
        var lacksBalance = snapshot is null && runPortfolio is null;
        var lacksSecurities = !lacksBalance && reportedSecurities is null && account.AccountType != AccountTypeDto.Bank;
        var reconciliationStatus = ResolveReconciliationStatus(reconciliationRuns, reconciliationResults, statementCheck);
        var evidenceCompleteness = ResolveEvidenceCompleteness(snapshot?.ExternalReference, readiness);
        if (lacksSecurities && evidenceCompleteness == "Complete")
        {
            evidenceCompleteness = "Partial";
        }

        var source = snapshot?.Source ?? (runDetail?.Portfolio is null ? "fund-account" : "portfolio-read-service");

        var summary = new FamilyAccountSummaryDto(
            AccountId: account.AccountId.ToString("D"),
            EntityId: (account.EntityId ?? account.FundId ?? account.AccountId).ToString("D"),
            DisplayName: account.DisplayName,
            AccountType: account.AccountType.ToString(),
            Custodian: account.Institution,
            ProviderAccountId: account.CustodianDetails?.SubAccountNumber ?? account.BankDetails?.AccountNumber,
            Currency: currency,
            CashBalance: cash,
            MarketValue: marketValue,
            AccruedIncome: accrued,
            TotalEquity: totalEquity,
            SourceSystem: source,
            SourceDocumentId: snapshot?.ExternalReference,
            AsOfDate: asOfDate,
            ValuationDate: snapshot?.AsOfDate,
            EvidenceCompleteness: evidenceCompleteness,
            ReconciliationStatus: reconciliationStatus,
            LastReviewedBy: null,
            LastReviewedAtUtc: null);

        return new AccountContext(account, summary, snapshot, reconciliationRuns, reconciliationResults, readiness, runDetail,
            lacksBalance, lacksSecurities, securitiesFromRun, IsPaper: runDetail is not null && IsSimulated(runDetail))
        { StatementCheck = statementCheck };
    }

    private static IReadOnlyList<FamilyAssetSummaryDto> BuildPublicAssets(
        IReadOnlyList<AccountContext> accounts,
        string baseCurrency,
        List<string> warnings)
    {
        var assets = new List<FamilyAssetSummaryDto>();
        var netWorth = ReportingCurrencyScope.Split(accounts.Where(static account => !account.IsLeftOut), baseCurrency, static account => account.Summary.Currency)
            .Included.Sum(static account => account.Summary.TotalEquity);
        decimal? ShareOfNetWorth(decimal marketValue, string currency)
            => netWorth > 0m && TreasuryCashBasis.NormalizeCurrency(currency) == TreasuryCashBasis.NormalizeCurrency(baseCurrency)
                ? Percent(marketValue, netWorth)
                : null;

        foreach (var account in accounts)
        {
            // An account left out of the total has no share of it.
            decimal? Share(decimal marketValue, string currency)
                => account.IsLeftOut ? null : ShareOfNetWorth(marketValue, currency);

            // What the institution reported beside the balance describes it better than a strategy run does.
            if (account.Holdings.Count > 0)
            {
                assets.AddRange(BuildHeldAssets(account, Share));
                continue;
            }

            var portfolio = account.RunDetail?.Portfolio;
            if (portfolio is null)
            {
                if (account.Summary.MarketValue != 0m)
                {
                    assets.Add(new FamilyAssetSummaryDto(
                        AssetId: $"account-securities:{account.Account.AccountId:D}",
                        EntityId: account.Summary.EntityId,
                        AccountId: account.Summary.AccountId,
                        DisplayName: $"{account.Summary.DisplayName} marketable securities",
                        AssetClass: "MarketableSecurities",
                        Symbol: null,
                        Currency: account.Summary.Currency,
                        Quantity: 1m,
                        MarketValue: account.Summary.MarketValue,
                        // Only a reported gain establishes cost; without one, cost is unknown rather
                        // than equal to value.
                        CostBasis: account.Summary.MarketValue - account.Snapshot?.UnrealizedPnl,
                        UnrealizedGainLoss: account.Snapshot?.UnrealizedPnl,
                        PercentOfNetWorth: Share(account.Summary.MarketValue, account.Summary.Currency),
                        SourceSystem: account.Summary.SourceSystem,
                        SourceDocumentId: account.Summary.SourceDocumentId,
                        AsOfDate: account.Summary.AsOfDate,
                        ValuationDate: account.Summary.ValuationDate,
                        EvidenceCompleteness: account.Summary.EvidenceCompleteness,
                        ReconciliationStatus: account.Summary.ReconciliationStatus,
                        LastReviewedBy: null,
                        LastReviewedAtUtc: null));
                }

                continue;
            }

            foreach (var position in portfolio.Positions)
            {
                var quantity = position.ExactQuantity ?? position.Quantity;
                // Signed cost: a short holding is an obligation, so its value is negative and grows
                // more negative as the price rises.
                var costBasis = SignedCostBasis(portfolio, position, quantity);
                var marketValue = costBasis + position.UnrealizedPnl;
                var currency = string.IsNullOrWhiteSpace(portfolio.LedgerCurrency)
                    ? account.Account.BaseCurrency
                    : TreasuryCashBasis.NormalizeCurrency(portfolio.LedgerCurrency);
                assets.Add(new FamilyAssetSummaryDto(
                    AssetId: $"position:{portfolio.RunId}:{position.Symbol}",
                    EntityId: account.Summary.EntityId,
                    AccountId: account.Summary.AccountId,
                    DisplayName: position.Security?.DisplayName ?? position.Symbol,
                    AssetClass: position.Security?.AssetClass ?? "PublicSecurity",
                    Symbol: position.Symbol,
                    Currency: currency,
                    Quantity: quantity,
                    MarketValue: marketValue,
                    CostBasis: costBasis,
                    UnrealizedGainLoss: position.UnrealizedPnl,
                    PercentOfNetWorth: Share(marketValue, currency),
                    SourceSystem: "portfolio-read-service",
                    SourceDocumentId: portfolio.RunId,
                    AsOfDate: DateOnly.FromDateTime(portfolio.AsOf.UtcDateTime),
                    ValuationDate: DateOnly.FromDateTime(portfolio.AsOf.UtcDateTime),
                    EvidenceCompleteness: position.Security is null ? "Partial" : "Complete",
                    ReconciliationStatus: account.Summary.ReconciliationStatus,
                    LastReviewedBy: null,
                    LastReviewedAtUtc: null));
            }
        }

        if (accounts.Any(static account => account.Summary.MarketValue > 0m) && assets.Count == 0)
        {
            warnings.Add("Account market values exist but no portfolio position read model is available for asset-level drilldown.");
        }

        var paper = accounts.Where(static account => account.IsPaper).Select(static account => account.Summary.AccountId).ToHashSet(StringComparer.Ordinal);
        var unexplained = assets.Count(asset => asset.AssetClass == UnmatchedValueClass && !paper.Contains(asset.AccountId!));
        if (unexplained > 0)
            warnings.Add($"{unexplained} account(s) hold a securities value that their listed positions do not add up to; each difference is listed as its own line.");

        return assets.OrderByDescending(static asset => asset.MarketValue).ToArray();
    }

    /// <summary>
    /// Position cost with the sign of the holding. Retained open lots are preferred because they carry
    /// the contract multiplier and the percentage-of-par convention; average cost per unit does not.
    /// </summary>
    private static decimal SignedCostBasis(PortfolioSummary portfolio, PortfolioPositionSummary position, decimal quantity)
    {
        var lots = portfolio.AccountingPositions
            .Where(row => string.Equals(row.Symbol, position.Symbol, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return lots.Length > 0
            && lots.All(static row => row.MonetaryBasis.HasValue)
            && lots.Sum(static row => row.Quantity ?? 0m) == quantity
                ? lots.Sum(static row => row.IsShort ? -Math.Abs(row.MonetaryBasis!.Value) : row.MonetaryBasis!.Value)
                : quantity * position.AverageCostBasis;
    }

    private static IReadOnlyList<PrivateAssetSummaryDto> BuildPrivateAssets(RelevantFamilyGraph graph, DateOnly asOfDate, List<string> warnings)
    {
        var privateAssignments = graph.Assignments
            .Where(static assignment => assignment.AssignmentType.Equals("PrivateAssetMark", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (privateAssignments.Length == 0)
        {
            warnings.Add("No private asset marks are configured for the family-office entity graph.");
            return [];
        }

        return privateAssignments.Select(assignment => new PrivateAssetSummaryDto(
            PrivateAssetId: assignment.AssignmentId.ToString("D"),
            EntityId: assignment.NodeId.ToString("D"),
            DisplayName: assignment.AssignmentReference,
            AssetType: "PrivateAsset",
            Currency: graph.Client.BaseCurrency,
            CurrentValue: 0m,
            CommitmentAmount: null,
            CalledCapital: null,
            DistributedCapital: null,
            ValuationMethod: "AssignmentReference",
            SourceSystem: "fund-structure-assignment",
            SourceDocumentId: assignment.AssignmentReference,
            AsOfDate: asOfDate,
            ValuationDate: null,
            EvidenceCompleteness: "Partial",
            ReconciliationStatus: "NotReconciled",
            LastReviewedBy: null,
            LastReviewedAtUtc: null)).ToArray();
    }

    private static IReadOnlyList<CapitalCommitmentDto> BuildCommitments(RelevantFamilyGraph graph, DateOnly asOfDate,
        IReadOnlyList<CapitalCommitmentDto> retained, List<string> warnings)
    {
        var commitmentAssignments = graph.Assignments
            .Where(static assignment => assignment.AssignmentType.Equals("CapitalCommitment", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (commitmentAssignments.Length == 0)
        {
            if (retained.Count == 0)
                warnings.Add("No unfunded commitment source is configured for the family-office entity graph.");
            return retained;
        }

        var retainedIds = retained.Select(static row => row.CommitmentId).ToHashSet(StringComparer.Ordinal);
        var unavailable = commitmentAssignments.Where(assignment => !retainedIds.Contains(assignment.AssignmentId.ToString("D")))
            .Select(assignment => new CapitalCommitmentDto(
            CommitmentId: assignment.AssignmentId.ToString("D"),
            EntityId: assignment.NodeId.ToString("D"),
            VehicleName: assignment.AssignmentReference,
            Strategy: "PrivateMarkets",
            Currency: graph.Client.BaseCurrency,
            CommitmentAmount: 0m,
            CalledAmount: 0m,
            UnfundedAmount: 0m,
            DistributedAmount: 0m,
            CurrentNav: 0m,
            VintageYear: null,
            SourceSystem: "fund-structure-assignment",
            SourceDocumentId: assignment.AssignmentReference,
            AsOfDate: asOfDate,
            ValuationDate: null,
            EvidenceCompleteness: "Missing",
            ReconciliationStatus: "NotReconciled",
            LastReviewedBy: null,
            LastReviewedAtUtc: null,
            BalancesAvailable: false,
            BalanceStatus: "Unavailable")).ToArray();
        if (unavailable.Length > 0)
            warnings.Add("One or more capital commitment assignments have no retained balances; displayed placeholders are unavailable, not zero.");
        return retained.Concat(unavailable).ToArray();
    }

    private static void AddEvidenceAndReconciliationWarnings(
        IReadOnlyList<FamilyAccountSummaryDto> accounts,
        IReadOnlyList<FamilyAssetSummaryDto> publicAssets,
        IReadOnlyList<PrivateAssetSummaryDto> privateAssets,
        IReadOnlyList<CapitalCommitmentDto> commitments,
        List<string> warnings)
    {
        if (accounts.Any(static account => !account.ReconciliationStatus.Equals("Reconciled", StringComparison.OrdinalIgnoreCase))
            || publicAssets.Any(static asset => !asset.ReconciliationStatus.Equals("Reconciled", StringComparison.OrdinalIgnoreCase))
            || privateAssets.Any(static asset => !asset.ReconciliationStatus.Equals("Reconciled", StringComparison.OrdinalIgnoreCase))
            || commitments.Any(static commitment => !commitment.ReconciliationStatus.Equals("Reconciled", StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add("One or more family-office values are unreconciled or have open reconciliation breaks.");
        }

        if (accounts.Any(static account => !account.EvidenceCompleteness.Equals("Complete", StringComparison.OrdinalIgnoreCase))
            || publicAssets.Any(static asset => !asset.EvidenceCompleteness.Equals("Complete", StringComparison.OrdinalIgnoreCase))
            || privateAssets.Any(static asset => !asset.EvidenceCompleteness.Equals("Complete", StringComparison.OrdinalIgnoreCase))
            || commitments.Any(static commitment => !commitment.EvidenceCompleteness.Equals("Complete", StringComparison.OrdinalIgnoreCase)))
        {
            warnings.Add("One or more balances, asset marks, liabilities, commitments, or reconciliations are missing complete evidence.");
        }
    }

    private static FamilyBalanceSheetDto BuildBalanceSheet(
        ClientSummaryDto familyClient,
        IReadOnlyList<AccountContext> accounts,
        IReadOnlyList<PrivateAssetSummaryDto> privateAssets,
        IReadOnlyList<CapitalCommitmentDto> commitments,
        bool privateCapitalSourceAvailable,
        List<string> warnings,
        DateTimeOffset generatedAt,
        DateOnly asOfDate)
    {
        // Links that may name one external account are counted neither once nor twice until resolved.
        // Paper money is not part of the household, so leaving it out does not make the total partial.
        var countable = accounts.Where(static account => !account.IsLeftOut).ToArray();
        var currencyScope = ReportingCurrencyScope.Split(countable, familyClient.BaseCurrency, static account => account.Summary.Currency);
        var included = currencyScope.Included;
        var cash = included.Sum(static account => account.Summary.CashBalance);
        var securities = included.Sum(static account => account.Summary.MarketValue);
        // Ledger liabilities follow the run's ledger currency, which can differ from the currency of
        // the account's balance snapshot.
        var liabilityScope = ReportingCurrencyScope.Split(
            countable.Where(static account => account.RunDetail?.Ledger is not null || account.SecuritiesFromRun),
            familyClient.BaseCurrency,
            static account => string.IsNullOrWhiteSpace(account.RunDetail!.Portfolio?.LedgerCurrency)
                ? account.Account.BaseCurrency
                : account.RunDetail.Portfolio.LedgerCurrency);
        static decimal Liability(AccountContext account)
        {
            var ledger = account.RunDetail!.Ledger;
            var recorded = ledger?.LiabilityBalance ?? 0m;
            if (!account.SecuritiesFromRun)
                return recorded;

            // Securities taken from a run are its long holdings only. The ledger carries what is owed on
            // short holdings at sale proceeds, so that amount is replaced by their current value.
            var shortAtProceeds = ledger?.TrialBalance
                .Where(static line => line.AccountType.Equals(nameof(LedgerAccountType.Liability), StringComparison.OrdinalIgnoreCase)
                    && line.AccountName.Equals(LedgerAccounts.ShortSecuritiesPayableAccountName, StringComparison.OrdinalIgnoreCase))
                .Sum(static line => line.Balance) ?? 0m;
            return recorded - shortAtProceeds + Math.Abs(account.RunDetail.Portfolio!.ShortMarketValue);
        }

        var otherCurrencyBalances = currencyScope.OtherCurrencies.Keys
            .Union(liabilityScope.OtherCurrencies.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency =>
            {
                var held = currencyScope.OtherCurrencies.GetValueOrDefault(currency) ?? [];
                return new FamilyCurrencyBalanceDto(
                    currency,
                    held.Count,
                    held.Sum(static account => account.Summary.CashBalance),
                    held.Sum(static account => account.Summary.MarketValue),
                    held.Sum(static account => account.Summary.AccruedIncome),
                    liabilityScope.OtherCurrencies.GetValueOrDefault(currency)?.Sum(Liability) ?? 0m);
            })
            .ToArray();
        if (otherCurrencyBalances.Length > 0)
            warnings.Add($"Household totals cover {familyClient.BaseCurrency} only. Balances held in {string.Join(", ", otherCurrencyBalances.Select(static row => row.Currency))} are not converted and are listed separately.");
        if (currencyScope.Undeclared.Count > 0)
            warnings.Add("One or more account balances declare no currency and are left out of household totals.");
        var lacksBalance = countable.Count(static account => account.LacksBalance);
        if (lacksBalance > 0)
            warnings.Add($"{lacksBalance} account(s) have no retained balance; their value is unknown and is not included in household totals.");
        var lacksSecurities = countable.Count(static account => account.LacksSecuritiesValue);
        if (lacksSecurities > 0)
            warnings.Add($"{lacksSecurities} account(s) reported cash without a securities value; household totals include their cash only.");
        var coversEveryAccount = countable.Length == accounts.Count(static account => !account.IsPaper) && otherCurrencyBalances.Length == 0 && currencyScope.Undeclared.Count == 0
            && liabilityScope.Undeclared.Count == 0 && lacksBalance == 0 && lacksSecurities == 0;
        var hasUnmappedLifecycleBalances = commitments.Any(static commitment => commitment.BalancesAvailable);
        if (commitments.Any(commitment => commitment.BalancesAvailable && !commitment.Currency.Equals(familyClient.BaseCurrency, StringComparison.Ordinal)))
            warnings.Add("Private-capital balances in other currencies are excluded from household scalar totals; inspect currency-separated lifecycle rows.");
        if (hasUnmappedLifecycleBalances)
            warnings.Add("Retained private-capital lifecycle balances remain outside consolidated totals until explicit reconciliation and representation mapping prevents duplicate counting; inspect the separately reported lifecycle rows.");
        var privateValue = privateAssets.Sum(static asset => asset.CurrentValue);
        var liabilities = liabilityScope.Included.Sum(Liability);
        var totalAssets = cash + securities + included.Sum(static account => account.Summary.AccruedIncome) + privateValue;
        var latestAsOf = countable.Select(static account => account.Summary.AsOfDate).DefaultIfEmpty(asOfDate).Max();
        if (countable.Any(account => IsStale(account.Summary, DateOnly.FromDateTime(generatedAt.UtcDateTime))))
        {
            warnings.Add("One or more account or asset values are stale compared with the current workstation date.");
        }


        return new FamilyBalanceSheetDto(
            FamilyOfficeId: familyClient.ClientId.ToString("D"),
            BaseCurrency: familyClient.BaseCurrency,
            TotalAssets: totalAssets,
            TotalLiabilities: liabilities,
            NetWorth: totalAssets - liabilities,
            LiquidAssets: cash + securities,
            MarketableSecurities: securities,
            PrivateAssets: privateValue,
            RealAssets: 0m,
            CashAndEquivalents: cash,
            UnfundedCommitments: 0m,
            SourceSystem: "family-office-read-service",
            SourceDocumentId: null,
            AsOfDate: latestAsOf,
            ValuationDate: latestAsOf == FallbackAsOfDate ? null : latestAsOf,
            EvidenceCompleteness: coversEveryAccount && privateCapitalSourceAvailable && !hasUnmappedLifecycleBalances
                && accounts.All(static account => account.IsPaper || account.Summary.EvidenceCompleteness == "Complete")
                && privateAssets.All(static asset => asset.EvidenceCompleteness == "Complete")
                && commitments.All(commitment => commitment.BalancesAvailable && commitment.EvidenceCompleteness == "Complete"
                    && commitment.Currency.Equals(familyClient.BaseCurrency, StringComparison.Ordinal)) ? "Complete" : "Partial",
            ReconciliationStatus: privateCapitalSourceAvailable && !hasUnmappedLifecycleBalances
                && accounts.All(static account => account.IsPaper || account.Summary.ReconciliationStatus == "Reconciled")
                && privateAssets.All(static asset => asset.ReconciliationStatus == "Reconciled")
                && commitments.All(static commitment => commitment.BalancesAvailable && commitment.ReconciliationStatus == "Reconciled") ? "Reconciled" : "NeedsReview",
            LastReviewedBy: null,
            LastReviewedAtUtc: null,
            OtherCurrencyBalances: otherCurrencyBalances);
    }

    private static FamilyOwnershipGraphDto BuildOwnershipGraph(RelevantFamilyGraph graph, DateOnly asOfDate)
    {
        var nodes = new List<FamilyOwnershipNodeDto>
        {
            new(graph.Client.ClientId.ToString("D"), graph.Client.Name, "FamilyOfficeClient", graph.Client.ClientId.ToString("D"), null, graph.Client.BaseCurrency)
        };
        if (graph.Business is not null)
        {
            nodes.Add(new FamilyOwnershipNodeDto(graph.Business.BusinessId.ToString("D"), graph.Business.Name, graph.Business.BusinessKind.ToString(), graph.Business.BusinessId.ToString("D"), null, graph.Business.BaseCurrency));
        }
        nodes.AddRange(graph.Funds.Select(static fund => new FamilyOwnershipNodeDto(fund.FundId.ToString("D"), fund.Name, "Fund", fund.FundId.ToString("D"), null, fund.BaseCurrency)));
        nodes.AddRange(graph.Sleeves.Select(static sleeve => new FamilyOwnershipNodeDto(sleeve.SleeveId.ToString("D"), sleeve.Name, "Sleeve", null, null, null)));
        nodes.AddRange(graph.Vehicles.Select(static vehicle => new FamilyOwnershipNodeDto(vehicle.VehicleId.ToString("D"), vehicle.Name, "Vehicle", vehicle.LegalEntityId.ToString("D"), null, vehicle.BaseCurrency)));
        nodes.AddRange(graph.LegalEntities.Select(static entity => new FamilyOwnershipNodeDto(entity.EntityId.ToString("D"), entity.Name, entity.EntityType.ToString(), entity.EntityId.ToString("D"), entity.Jurisdiction, entity.BaseCurrency)));
        nodes.AddRange(graph.Accounts.Select(static account => new FamilyOwnershipNodeDto(account.AccountId.ToString("D"), account.DisplayName, $"Account:{account.AccountType}", account.AccountId.ToString("D"), null, account.BaseCurrency)));
        nodes.AddRange(graph.Portfolios.Select(static portfolio => new FamilyOwnershipNodeDto(portfolio.InvestmentPortfolioId.ToString("D"), portfolio.Name, "InvestmentPortfolio", portfolio.EntityId?.ToString("D"), null, portfolio.BaseCurrency)));

        var edges = graph.OwnershipLinks.Select(static link => new FamilyOwnershipEdgeDto(
            EdgeId: link.OwnershipLinkId.ToString("D"),
            SourceNodeId: link.ParentNodeId.ToString("D"),
            TargetNodeId: link.ChildNodeId.ToString("D"),
            RelationshipType: link.RelationshipType.ToString(),
            OwnershipPercent: link.OwnershipPercent,
            EffectiveFrom: DateOnly.FromDateTime(link.EffectiveFrom.UtcDateTime),
            EffectiveTo: link.EffectiveTo is null ? null : DateOnly.FromDateTime(link.EffectiveTo.Value.UtcDateTime),
            SourceDocumentId: null,
            Notes: link.Notes)).ToArray();

        return new FamilyOwnershipGraphDto(asOfDate, nodes.DistinctBy(static node => node.NodeId).ToArray(), edges, BuildStructureEvidenceLinks(graph, asOfDate));
    }

    private static IReadOnlyList<FamilyOfficeEvidenceLinkDto> BuildStructureEvidenceLinks(RelevantFamilyGraph graph, DateOnly asOfDate)
        =>
        [
            new FamilyOfficeEvidenceLinkDto(
                EvidenceId: $"fund-structure-family-office:{graph.Client.ClientId:D}",
                SourceSystem: "fund-structure",
                SourceDocumentId: null,
                Label: "Family-office structure graph",
                EvidenceType: "structure-graph",
                Route: "/settings/fund-structure",
                CapturedAtUtc: graph.Client.EffectiveFrom,
                AsOfDate: asOfDate,
                ValuationDate: null,
                CompletenessStatus: graph.OwnershipLinks.All(static link => link.OwnershipPercent.HasValue) ? "Complete" : "Partial")
        ];

    private static FamilyOfficeReadinessDto BuildReadiness(
        IReadOnlyList<string> warnings,
        IReadOnlyList<FamilyOfficeEvidenceLinkDto> evidenceLinks,
        DateTimeOffset generatedAt,
        IReadOnlyList<FamilyAccountSummaryDto> accounts,
        int entityCount,
        FamilyBalanceSheetDto balanceSheet)
    {
        var distinctWarnings = warnings.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static warning => warning, StringComparer.OrdinalIgnoreCase).ToArray();
        var status = entityCount == 0 ? "NotConfigured" : distinctWarnings.Length == 0 ? "Ready" : "Degraded";
        return new FamilyOfficeReadinessDto(
            Status: status,
            EvidenceCompleteness: balanceSheet.EvidenceCompleteness,
            ReconciliationStatus: balanceSheet.ReconciliationStatus,
            OpenExceptionCount: accounts.Count(static account => account.ReconciliationStatus != "Reconciled"),
            ItemsNeedingReviewCount: distinctWarnings.Length,
            GeneratedAtUtc: generatedAt,
            LastReviewedBy: null,
            LastReviewedAtUtc: null,
            Blockers: distinctWarnings,
            EvidenceLinks: evidenceLinks);
    }

    private static string ResolveReconciliationStatus(
        IReadOnlyList<AccountReconciliationRunDto> runs, IReadOnlyList<AccountReconciliationResultDto> results, StatementCheck? statementCheck)
    {
        if (results.Any(static result => result.IsOpenBreak))
        {
            return "OpenBreaks";
        }

        // Once a statement date has been declared, that check decides. A later sync compares nothing with the statement.
        if (statementCheck is not null)
        {
            return statementCheck.Status == StatementTieOutStatus.Matches ? "Reconciled" : "NotReconciled";
        }

        var latest = runs.OrderByDescending(static run => run.RequestedAt).FirstOrDefault();
        if (latest is null)
        {
            return "NotReconciled";
        }

        var latestResults = results.Where(result => result.ReconciliationRunId == latest.ReconciliationRunId).ToArray();
        return latestResults.Length > 0 && latestResults.All(static result => result.IsMatch)
            && (latest.Status.Equals("Matched", StringComparison.OrdinalIgnoreCase)
                || latest.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase))
            ? "Reconciled"
            : latest.Status;
    }

    private static string ResolveEvidenceCompleteness(string? sourceDocumentId, AccountReadinessSnapshotDto? readiness)
    {
        if (readiness is { IsReady: false })
        {
            return "Partial";
        }

        return string.IsNullOrWhiteSpace(sourceDocumentId) ? "Missing" : "Complete";
    }

    private static decimal Percent(decimal value, decimal total) => total == 0m ? 0m : decimal.Round(value / total * 100m, 4);

    private sealed record RelevantFamilyGraph(
        ClientSummaryDto Client,
        BusinessSummaryDto? Business,
        IReadOnlyList<FundSummaryDto> Funds,
        IReadOnlyList<SleeveSummaryDto> Sleeves,
        IReadOnlyList<VehicleSummaryDto> Vehicles,
        IReadOnlyList<LegalEntitySummaryDto> LegalEntities,
        IReadOnlyList<InvestmentPortfolioSummaryDto> Portfolios,
        IReadOnlyList<AccountSummaryDto> Accounts,
        IReadOnlyList<OwnershipLinkDto> OwnershipLinks,
        IReadOnlyList<FundStructureAssignmentDto> Assignments);

    private sealed record AccountContext(
        AccountSummaryDto Account,
        FamilyAccountSummaryDto Summary,
        AccountBalanceSnapshotDto? Snapshot,
        IReadOnlyList<AccountReconciliationRunDto> ReconciliationRuns,
        IReadOnlyList<AccountReconciliationResultDto> ReconciliationResults,
        AccountReadinessSnapshotDto? Readiness,
        StrategyRunDetail? RunDetail,
        bool LacksBalance,
        bool LacksSecuritiesValue,
        bool SecuritiesFromRun,
        bool HasDuplicateLink = false,
        bool IsPaper = false)
    {
        public bool IsLeftOut => HasDuplicateLink || IsPaper;

        /// <summary>Positions reported with the snapshot itself; empty when none can be tied to it.</summary>
        public IReadOnlyList<HeldPosition> Holdings { get; init; } = [];

        public StatementCheck? StatementCheck { get; init; }
    }
}

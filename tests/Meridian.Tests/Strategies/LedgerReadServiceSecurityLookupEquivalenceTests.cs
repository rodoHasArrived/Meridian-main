using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Xunit;
using LedgerAccount = Meridian.Ledger.LedgerAccount;
using LedgerAccountType = Meridian.Ledger.LedgerAccountType;
using LedgerImpl = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Proves the indexed security-lookup request build in <see cref="LedgerReadService"/> sends exactly
/// the requests the previous per-line scan of every accounting position sent, in the same order,
/// and that preparing bounded batches of identities resolves every trial-balance line the same way
/// as reading each identity alone.
/// </summary>
/// <remarks>
/// <see cref="ReferenceLookupRequests"/> is the unchanged pre-index request build. Seeded
/// populations mix native trade journals (which carry retained identity authority) with symbols
/// and financial account ids that differ only by case or surrounding whitespace, missing
/// accounts, repeated and conflicting security ids, <see cref="Guid.Empty"/>, an as-of cut, and
/// lookups that miss so the symbol fallback runs.
/// </remarks>
public sealed class LedgerReadServiceSecurityLookupEquivalenceTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
    private static readonly string[] Symbols = ["AAA", "aaa", "BBB", " CCC", "DDD", "eee", "EEE"];
    private static readonly string?[] Accounts = ["acct-A", "ACCT-a", "acct-B", " acct-C "];

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public async Task NativePositions_RequestsMatchPerLineScan(int seed, bool asOf)
    {
        var entry = NativeRun(seed);
        await AssertEquivalentAsync(entry, asOf ? Start.AddHours(60) : null);
    }

    [Theory]
    [InlineData(21, false)]
    [InlineData(22, true)]
    [InlineData(23, false)]
    [InlineData(24, true)]
    public async Task MetadataOnlyRun_RequestsMatchPerLineScan(int seed, bool asOf)
    {
        var entry = MetadataRun(seed);
        await AssertEquivalentAsync(entry, asOf ? Start.AddHours(40) : null);
    }

    [Fact]
    public async Task BuildSummaryAsync_PreparesBoundedGroupsOfLedgerIdentities()
    {
        var ledger = new LedgerImpl();
        var cash = new LedgerAccount("Cash", LedgerAccountType.Asset);
        var ids = Enumerable.Range(0, 258).ToDictionary(index => $"Ticker{index}", index => IdFor(index));
        foreach (var (symbol, id) in ids)
        {
            var gains = new LedgerAccount("Gains", LedgerAccountType.Revenue, Symbol: symbol);
            ledger.PostLines(Start, "close-run", [(cash, 100m, 0m), (gains, 0m, 100m)],
                new JournalEntryMetadata(Symbol: symbol, SecurityId: id));
        }

        var lookup = new RecordingLookup(batch: true);
        var summary = await new LedgerReadService(lookup).BuildSummaryAsync(Entry(ledger));

        lookup.PreparedGroups.Select(static group => group.Length).Should().Equal(256, 2);
        lookup.PreparedGroups.SelectMany(static group => group).Should().BeEquivalentTo(ids.Values);
        lookup.UnpreparedIdReads.Should().Be(0);
        summary!.TrialBalance.Where(static line => line.Symbol is not null)
            .Should().OnlyContain(line => line.Security!.SecurityId == ids[line.Symbol!]);
    }

    private static async Task AssertEquivalentAsync(StrategyRunEntry entry, DateTimeOffset? asOf)
    {
        var baseSummary = asOf is { } cut
            ? new LedgerReadService().BuildSummary(entry, cut)!
            : new LedgerReadService().BuildSummary(entry)!;
        var expectedRequests = ReferenceLookupRequests(entry, baseSummary.TrialBalance, asOf, baseSummary.AccountingPositions)
            .Values
            .Where(static request => !(request.Source == "native-ledger-accounting" && request.SecurityId is null))
            .ToArray();
        expectedRequests.Should().NotBeEmpty();

        var single = new RecordingLookup(batch: false);
        var batched = new RecordingLookup(batch: true);
        var singleSummary = await Build(new LedgerReadService(single));
        var batchedSummary = await Build(new LedgerReadService(batched));

        single.CanonicalRequests.Should().Equal(expectedRequests);
        batched.CanonicalRequests.Should().Equal(expectedRequests);
        batchedSummary.Should().BeEquivalentTo(singleSummary, options => options.WithStrictOrdering());
        singleSummary!.SecurityResolvedCount.Should().BeGreaterThan(0);

        Task<LedgerSummary?> Build(LedgerReadService service)
            => asOf is { } at ? service.BuildSummaryAsync(entry, at) : service.BuildSummaryAsync(entry);
    }

    private static StrategyRunEntry NativeRun(int seed)
    {
        var random = new Random(seed);
        var ledger = new LedgerImpl(LedgerPolicy.Trading());
        // Each position keeps one identity mode, so most positions have a single retained id and
        // the rest cover missing, empty, conflicting and unresolvable identities.
        var modes = new Dictionary<(string, string), int>();
        for (var index = 0; index < 120; index++)
        {
            var symbol = Symbols[random.Next(Symbols.Length)];
            var account = Accounts[random.Next(Accounts.Length)]!;
            if (!modes.TryGetValue((symbol, account), out var mode))
                modes[(symbol, account)] = mode = random.Next(8);
            Guid? securityId = mode switch
            {
                0 => null,
                1 => Guid.Empty,
                2 => IdFor(random.Next(40)),
                3 => MissingId(Array.IndexOf(Symbols, symbol)),
                _ => IdFor(Array.IndexOf(Symbols, symbol))
            };
            SecurityTradePosting[] legs = [new(SecurityTradePostingKind.OpenLong, 1m + random.Next(20), 100m + random.Next(900))];
            var metadata = SecurityTradePositionEvidence.WithPostings(
                new(Symbol: symbol, FinancialAccountId: account, SecurityId: securityId, Institution: random.Next(3) == 0 ? "XNAS" : null),
                legs, SecurityLotUnitKind.Shares, 1m);
            ledger.PostLines(Start.AddHours(index), $"Synthetic trade {symbol}", legs.SelectMany(leg =>
                SecurityTradePostingProjector.Project(leg, LedgerSecurityKey.From(metadata.SecurityId, symbol), account)).ToArray(), metadata);
        }

        return Entry(ledger);
    }

    private static StrategyRunEntry MetadataRun(int seed)
    {
        var random = new Random(seed);
        var ledger = new LedgerImpl();
        var cash = new LedgerAccount("Cash", LedgerAccountType.Asset);
        for (var index = 0; index < 80; index++)
        {
            var symbol = Symbols[random.Next(Symbols.Length)];
            var account = Accounts[random.Next(Accounts.Length)] is { } id && random.Next(4) != 0 ? id : null;
            var gains = new LedgerAccount("Trading Gains", LedgerAccountType.Revenue, Symbol: symbol, FinancialAccountId: account);
            Guid? securityId = random.Next(5) switch
            {
                0 => null,
                1 => IdFor(random.Next(40)),
                2 => MissingId(Array.IndexOf(Symbols, symbol)),
                _ => IdFor(Array.IndexOf(Symbols, symbol))
            };
            ledger.PostLines(Start.AddHours(index), "close", [(cash, 10m, 0m), (gains, 0m, 10m)],
                new JournalEntryMetadata(Symbol: symbol, SecurityId: securityId, FinancialAccountId: account,
                    Institution: random.Next(3) == 0 ? "XNYS" : null));
        }

        return Entry(ledger);
    }

    private static Guid IdFor(int index)
        => new(index + 1, 0x5EC0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)(index % 251)]);

    /// <summary>An id the recording lookup does not hold, so the request takes its fallback.</summary>
    private static Guid MissingId(int index)
        => new(index + 1, 0x5EC0, 0, [0, 0, 0, 0, 0, 0, 0, 0xFF]);

    private static StrategyRunEntry Entry(LedgerImpl ledger)
    {
        var end = Start.AddDays(10);
        var request = new BacktestRequest(DateOnly.FromDateTime(Start.UtcDateTime), DateOnly.FromDateTime(end.UtcDateTime),
            Symbols: ["AAA"], InitialCash: 100_000m, DataRoot: "./data");
        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m, FinalEquity: 100_000m, GrossPnl: 0m, NetPnl: 0m,
            TotalReturn: 0m, AnnualizedReturn: 0m, SharpeRatio: 0, SortinoRatio: 0, CalmarRatio: 0,
            MaxDrawdown: 0m, MaxDrawdownPercent: 0m, MaxDrawdownRecoveryDays: 0, ProfitFactor: 0,
            WinRate: 0, TotalTrades: 0, WinningTrades: 0, LosingTrades: 0, TotalCommissions: 0m,
            TotalMarginInterest: 0m, TotalShortRebates: 0m, Xirr: 0,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());
        var result = new BacktestResult(request, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AAA" },
            [], [], [], metrics, ledger, TimeSpan.FromMinutes(1), ledger.Journal.Count);
        return new StrategyRunEntry("ledger-lookup-equivalence", "strategy", "Strategy", RunType.Backtest, Start, end, result);
    }

    /// <summary>The pre-index <c>LedgerReadService.BuildLookupRequests</c>, kept verbatim as the oracle.</summary>
    private static IReadOnlyDictionary<string, SecurityReferenceLookupRequest> ReferenceLookupRequests(
        StrategyRunEntry entry,
        IReadOnlyList<LedgerTrialBalanceLine> trialBalance,
        DateTimeOffset? asOf = null,
        IReadOnlyList<StrategyPositionAccountingEvidence>? accountingPositions = null)
    {
        var metadataByKey = entry.Metrics?.Ledger?.Journal
            .Where(item => !asOf.HasValue || item.Timestamp <= asOf.Value)
            .Where(static item => !string.IsNullOrWhiteSpace(item.Metadata.Symbol))
            .GroupBy(
                static item => ComposeLineKey(item.Metadata.Symbol!, item.Metadata.FinancialAccountId),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group =>
                {
                    var securityIds = group
                        .Select(static item => item.Metadata.SecurityId)
                        .Where(static id => id.HasValue)
                        .Select(static id => id!.Value)
                        .Distinct()
                        .ToArray();
                    var native = group.Any(static item => item.Metadata.Tags?.ContainsKey(SecurityTradePositionEvidence.VersionTag) == true);
                    var nativeIds = group.Where(static item => item.Metadata.Tags?.ContainsKey(SecurityTradePositionEvidence.VersionTag) == true)
                        .Select(static item => item.Metadata.SecurityId).Distinct().ToArray();
                    var venues = group
                        .Select(static item => item.Metadata.Institution)
                        .Where(static venue => !string.IsNullOrWhiteSpace(venue))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    return (
                        SecurityId: native ? nativeIds.Length == 1 && nativeIds[0] != Guid.Empty ? nativeIds[0] : null
                            : securityIds.Length == 1 ? securityIds[0] : (Guid?)null,
                        HasRetainedIdentityAuthority: native,
                        Venue: venues.Length == 1 ? venues[0] : null);
                },
                StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, (Guid? SecurityId, bool HasRetainedIdentityAuthority, string? Venue)>(StringComparer.OrdinalIgnoreCase);

        return trialBalance
            .Where(static line => !string.IsNullOrWhiteSpace(line.Symbol))
            .GroupBy(static line => ComposeLineKey(line.Symbol!, line.FinancialAccountId), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                group =>
                {
                    var representative = group.First();
                    var key = group.Key;
                    var meta = metadataByKey.GetValueOrDefault(key);
                    var ids = (accountingPositions ?? []).Where(position =>
                            string.Equals(ComposeLineKey(position.Symbol, position.FinancialAccountId), key, StringComparison.OrdinalIgnoreCase))
                        .Select(static position => position.SecurityId).Distinct().ToArray();
                    return new SecurityReferenceLookupRequest(
                        SecurityId: meta.HasRetainedIdentityAuthority && ids.Length > 0
                            ? ids.Length == 1 && ids[0] != Guid.Empty ? ids[0] : null : meta.SecurityId,
                        IdentifierKind: SecurityIdentifierKind.Ticker.ToString(),
                        IdentifierValue: representative.Symbol,
                        Symbol: representative.Symbol,
                        Venue: meta.Venue ?? representative.FinancialAccountId,
                        Source: meta.HasRetainedIdentityAuthority ? "native-ledger-accounting"
                            : meta.SecurityId is null ? "ledger-trial-balance" : "ledger-journal-metadata");
                },
                StringComparer.OrdinalIgnoreCase);
    }

    private static string ComposeLineKey(string symbol, string? financialAccountId)
        => string.IsNullOrWhiteSpace(financialAccountId)
            ? symbol.Trim()
            : $"{symbol.Trim()}::{financialAccountId.Trim()}";

    /// <summary>
    /// Deterministic lookup: an id resolves unless it is a <see cref="MissingId"/>, and a symbol
    /// resolves unless it starts with 'e'. Records every canonical request it receives and,
    /// in batch mode, each prepared group. The prepared lookup answers exactly as an unprepared one.
    /// </summary>
    private sealed class RecordingLookup : IBatchSecurityReferenceLookup
    {
        private readonly bool _batch;
        private readonly RecordingLookup? _root;

        public RecordingLookup(bool batch) => _batch = batch;

        private RecordingLookup(RecordingLookup root)
        {
            _root = root;
            _batch = false;
        }

        public List<SecurityReferenceLookupRequest> CanonicalRequests { get; } = [];
        public List<Guid[]> PreparedGroups { get; } = [];
        public int UnpreparedIdReads { get; private set; }

        public Task<ISecurityReferenceLookup> PrepareAsync(IReadOnlyCollection<Guid> securityIds, CancellationToken ct)
        {
            if (!_batch)
                return Task.FromResult<ISecurityReferenceLookup>(this);
            PreparedGroups.Add(securityIds.ToArray());
            return Task.FromResult<ISecurityReferenceLookup>(new RecordingLookup(this));
        }

        public Task<WorkstationSecurityReference?> GetByCanonicalAsync(SecurityReferenceLookupRequest request, CancellationToken ct = default)
        {
            var root = _root ?? this;
            root.CanonicalRequests.Add(request);
            if (request.SecurityId is { } id)
            {
                if (_root is null)
                    UnpreparedIdReads++;
                if (id.ToByteArray()[15] != 0xFF)
                    return Task.FromResult<WorkstationSecurityReference?>(Reference(id, request.Symbol));
            }

            return Symbol(request.Symbol);
        }

        public Task<WorkstationSecurityReference?> GetBySymbolAsync(string symbol, CancellationToken ct = default)
            => Symbol(symbol);

        private static Task<WorkstationSecurityReference?> Symbol(string? symbol)
            => Task.FromResult<WorkstationSecurityReference?>(
                string.IsNullOrWhiteSpace(symbol) || symbol.TrimStart().StartsWith('e')
                    ? null
                    : Reference(IdFor(200 + Array.FindIndex(Symbols, candidate => candidate == symbol)), symbol));

        private static WorkstationSecurityReference Reference(Guid id, string? symbol)
            => new(id, symbol ?? "unknown", "Equity", "USD", SecurityStatusDto.Active, symbol);
    }
}

using System.Reflection;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;

namespace Meridian.Benchmarks;

/// <summary>
/// Real production security-coverage and classification preparation, with synthetic read models.
/// Binds private entry points once; the timed operation includes both consumer calls, fresh
/// request-local index construction, all validation calls and complete result construction.
/// This stage excludes ledger loading, database I/O, persistence and the rest of reconciliation.
/// </summary>
internal sealed class ReconciliationSecurityPopulationWorkload
{
    private readonly Fixture _fixture;
    private readonly CountingGate _gate = new();
    private readonly Func<StrategyRunDetail, string, CancellationToken, Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>>> _coverage;
    private readonly Func<StrategyRunDetail, IReadOnlyDictionary<string, SecurityClassificationSummaryDto>> _classifications;

    public ReconciliationSecurityPopulationWorkload(int positions, string shape = "matched", int? accountingRows = null)
    {
        if (positions is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(positions), "Display populations must be between 1 and 10,000.");
        var retainedRows = accountingRows ?? (shape == "matched" ? positions : 10_000);
        if (retainedRows is < 1 or > 10_000)
            throw new ArgumentOutOfRangeException(nameof(accountingRows), "Accounting populations must be between 1 and 10,000.");
        if (shape == "matched" && retainedRows != positions)
            throw new ArgumentException("Matched fixtures require equal display and accounting populations.", nameof(accountingRows));
        _fixture = shape switch
        {
            "matched" => Fixture.Matched(positions),
            "edge" => Fixture.EdgeCases(),
            "portfolio-early" or "portfolio-late" or "portfolio-missing" => Fixture.SkewedPortfolio(positions, retainedRows, shape),
            "ledger-one" when positions == 1 => Fixture.SingleLedgerRow(retainedRows),
            _ => throw new ArgumentException("Unknown shape, or ledger-one requested with positions other than 1.", nameof(shape))
        };
        var service = new ReconciliationRunService(
            new StrategyRunReadService(new StrategyRunStore(), new PortfolioReadService(), new LedgerReadService()),
            new ReconciliationProjectionService(), new InMemoryReconciliationRunRepository(),
            securityValidationGate: _gate);
        _coverage = typeof(ReconciliationRunService)
            .GetMethod("BuildSecurityCoverageIssuesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<StrategyRunDetail, string, CancellationToken, Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>>>>(service);
        _classifications = typeof(ReconciliationRunService)
            .GetMethod("BuildSecurityClassifications", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<StrategyRunDetail, IReadOnlyDictionary<string, SecurityClassificationSummaryDto>>>();
    }

    public string Shape => _fixture.Name;
    public ReconciliationSecurityPopulationSize Population => new(
        _fixture.Detail.Portfolio?.Positions.Count ?? 0,
        _fixture.Detail.Portfolio?.AccountingPositions.Count ?? 0,
        _fixture.Detail.Ledger?.TrialBalance.Count ?? 0,
        _fixture.Detail.Ledger?.AccountingPositions.Count ?? 0);
    public int SecurityCalls => _gate.SecurityCalls;
    public int SymbolCalls => _gate.SymbolCalls;
    public void ResetCounters() => _gate.Reset(capture: false);

    public async Task<Preparation> RunAsync()
    {
        var issues = await _coverage(_fixture.Detail, "synthetic-reconciliation", CancellationToken.None);
        var map = _classifications(_fixture.Detail);
        return new(issues, map);
    }

    public void AssertPopulation(Preparation result)
    {
        if (result.Coverage.Count != _fixture.ExpectedIssues
            || result.Classifications.Count != _fixture.ExpectedClassifications
            || _gate.SecurityCalls != _fixture.ExpectedSecurityCalls
            || _gate.SymbolCalls != _fixture.ExpectedSymbolCalls)
            throw new InvalidOperationException($"Independent fixture assertion failed for {_fixture.Name}.");
    }

    public async Task<ReconciliationSecurityPopulationProof> ValidateAsync()
    {
        _gate.Reset(capture: true);
        var result = await RunAsync();
        AssertPopulation(result);
        var json = JsonSerializer.Serialize(new { result.Coverage, result.Classifications, _gate.Calls });
        var proof = new ReconciliationSecurityPopulationProof(_fixture.Name, result.Coverage.Count,
            result.Classifications.Count, _gate.SecurityCalls, _gate.SymbolCalls,
            Sha256Digest.ComputeUtf8(json),
            Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(_gate.Calls)),
            _fixture.Name == "edge" ? json : null);
        _gate.Reset(capture: false);
        return proof;
    }

    public sealed record Preparation(IReadOnlyList<ReconciliationSecurityCoverageIssueDto> Coverage,
        IReadOnlyDictionary<string, SecurityClassificationSummaryDto> Classifications);

    private sealed record Fixture(string Name, StrategyRunDetail Detail, int ExpectedIssues, int ExpectedClassifications,
        int ExpectedSecurityCalls, int ExpectedSymbolCalls)
    {
        private static readonly DateTimeOffset At = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        internal static Fixture Matched(int count)
        {
            if (count is < 1 or > 10_000)
                throw new ArgumentOutOfRangeException(nameof(count));
            var positions = new PortfolioPositionSummary[count];
            var portfolioAccounting = new StrategyPositionAccountingEvidence[count];
            var ledgerAccounting = new StrategyPositionAccountingEvidence[count];
            var trial = new LedgerTrialBalanceLine[count];
            for (var i = 0; i < count; i++)
            {
                var symbol = "S" + i.ToString("D6");
                var caseSymbol = (i & 1) == 0 ? symbol : symbol.ToLowerInvariant();
                var account = "Account" + (i % 8);
                var id = Id(i + 1);
                var security = Security(id, symbol);
                positions[i] = new(symbol, 10, 100m, 0m, 0m, false, security);
                portfolioAccounting[i] = new(caseSymbol, account, id, false, 10m, 1000m, "Shares", 1m, "USD");
                ledgerAccounting[i] = portfolioAccounting[i] with { FinancialAccountId = account.ToLowerInvariant() };
                trial[i] = new("Securities", "Asset", symbol, account, 1000m, 1, security);
            }
            return new("matched-" + count, DetailOf(positions, portfolioAccounting, trial, ledgerAccounting), 0, count, 2 * count, 0);
        }

        internal static Fixture SkewedPortfolio(int displayed, int accountingRows, string shape)
        {
            if (displayed > accountingRows)
                throw new ArgumentException("Skew fixtures require display population no larger than accounting population.");
            var retained = AccountingRows(accountingRows);
            var start = shape == "portfolio-early" ? 0 : shape == "portfolio-late" ? accountingRows - displayed : accountingRows;
            var positions = Enumerable.Range(start, displayed).Select(i =>
            {
                var symbol = "S" + i.ToString("D6");
                return new PortfolioPositionSummary(symbol, 10, 100m, 0m, 0m, false, Security(Id(i + 1), symbol));
            }).ToArray();
            var expectedClasses = shape == "portfolio-missing" ? 0 : displayed;
            return new($"{shape}-{displayed}-of-{accountingRows}",
                DetailOf(positions, retained, [], [], includeLedger: false), 0, expectedClasses, accountingRows, 0);
        }

        internal static Fixture SingleLedgerRow(int accountingRows)
        {
            var retained = AccountingRows(accountingRows);
            var last = retained[^1];
            var trial = new[] { new LedgerTrialBalanceLine("Securities", "Asset", last.Symbol.ToUpperInvariant(),
                last.FinancialAccountId?.ToLowerInvariant(), 1000m, 1, Security(last.SecurityId!.Value, last.Symbol)) };
            return new($"ledger-one-of-{accountingRows}",
                DetailOf([], [], trial, retained, includePortfolio: false), 0, 1, 1, 0);
        }

        private static StrategyPositionAccountingEvidence[] AccountingRows(int count)
            => Enumerable.Range(0, count).Select(i =>
            {
                var symbol = "S" + i.ToString("D6");
                return new StrategyPositionAccountingEvidence((i & 1) == 0 ? symbol : symbol.ToLowerInvariant(),
                    "Account" + i % 8, Id(i + 1), false, 10m, 1000m, "Shares", 1m, "USD");
            }).ToArray();

        internal static Fixture EdgeCases()
        {
            // Original matching does not trim. Null/empty accounts are distinct. Native
            // ambiguous/null IDs do not become ticker lookups. Either unit field qualifies.
            var positions = new[] { "Case", "Spaced", "NULL-ID", "AMBIG", "UNIT", "MULT", "UNRETAINED" }
                .Select(symbol => new PortfolioPositionSummary(symbol, 1, 10m, 0m, 0m, false,
                    symbol == "Case" ? Security(Id(1), symbol) : null)).ToArray();
            var retained = new[] {
                Native("case", "A", Id(1)), Native(" Spaced ", "A", Id(2)),
                Native("NULL-ID", null, null), Native("AMBIG", "", Id(4)),
                Native("UNIT", "A", Id(5)) with { Multiplier = null },
                Native("MULT", "A", Id(6)) with { QuantityUnit = null }
            };
            var trial = new[] {
                new LedgerTrialBalanceLine("Securities", "Asset", "CASE", "a", 10m, 1, Security(Id(1), "CASE")),
                new LedgerTrialBalanceLine("Securities", "Asset", "NULL-ID", null, 10m, 1),
                new LedgerTrialBalanceLine("Securities", "Asset", "AMBIG", "", 10m, 1),
                new LedgerTrialBalanceLine("Securities", "Asset", "UNIT", "a", 10m, 1),
                new LedgerTrialBalanceLine("Securities", "Asset", "MULT", "a", 10m, 1),
                new LedgerTrialBalanceLine("Securities", "Asset", "LEGACY", "A", 10m, 1),
                new LedgerTrialBalanceLine("Securities", "Asset", "NULL-ID", "", 10m, 1)
            };
            var ledger = new[] {
                Native("case", "A", Id(1)), Native("NULL-ID", null, null),
                Native("AMBIG", "", Id(4)), Native("ambig", "", Id(40)),
                Native("UNIT", "A", Id(5)) with { Multiplier = null },
                Native("MULT", "A", Id(6)) with { QuantityUnit = null },
                Native("LEGACY", "A", Id(7)) with { QuantityUnit = null, Multiplier = null },
                Native("CASE", "foreign", Id(99))
            };
            // Four unresolved displayed retained portfolio symbols; five distinct ledger issues
            // (the two NULL-ID rows share the preexisting diagnostic key). Five native portfolio
            // calls + three native ledger calls; two exact legacy symbol calls.
            return new("edge", DetailOf(positions, retained, trial, ledger), 9, 1, 8, 2);
        }

        private static StrategyPositionAccountingEvidence Native(string symbol, string? account, Guid? id)
            => new(symbol, account, id, false, 1m, 10m, "Shares", 1m, "USD");

        private static StrategyRunDetail DetailOf(IReadOnlyList<PortfolioPositionSummary> positions,
            IReadOnlyList<StrategyPositionAccountingEvidence> portfolioAccounting,
            IReadOnlyList<LedgerTrialBalanceLine> trial, IReadOnlyList<StrategyPositionAccountingEvidence> ledgerAccounting,
            bool includePortfolio = true, bool includeLedger = true)
        {
            var portfolio = new PortfolioSummary("synthetic", "synthetic", At, 100m, 1000m, 0m, 1000m, 1000m,
                1100m, 0m, 0m, 0m, null, positions)
            { AccountingPositions = portfolioAccounting, HasRetainedAccountingPositionPopulation = true, LedgerCurrency = "USD" };
            var ledger = new LedgerSummary("synthetic", "synthetic", At, 1, 2, 1100m, 0m, 1100m, 0m, 0m, trial, [])
            { AccountingPositions = ledgerAccounting };
            var summary = new StrategyRunSummary("synthetic", "synthetic", "synthetic", StrategyRunMode.Backtest,
                StrategyRunEngine.MeridianNative, StrategyRunStatus.Completed, At, At, null, null, "synthetic", "synthetic",
                0m, 0m, 1100m, 0, At);
            return new(summary, new Dictionary<string, string>(), includePortfolio ? portfolio : null, includeLedger ? ledger : null);
        }

        private static WorkstationSecurityReference Security(Guid id, string symbol)
            => new(id, symbol, "Equity", "USD", SecurityStatusDto.Active, symbol);
        private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
    }

    private sealed class CountingGate : ISecurityValidationGateService
    {
        private static readonly Task<SecurityValidationGateResultDto> Result = Task.FromResult(new SecurityValidationGateResultDto(
            SecurityValidationWorkflowDto.ReconciliationBreakIntake, null, null, true, false,
            new SecurityValidationReportDto(Guid.Empty, "Security", new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero), false, 0, 0, []), null));
        private bool _capture;
        public int SecurityCalls { get; private set; }
        public int SymbolCalls { get; private set; }
        public List<string> Calls { get; } = [];
        public void Reset(bool capture) { _capture = capture; SecurityCalls = SymbolCalls = 0; Calls.Clear(); }
        public Task<SecurityValidationGateResultDto> ValidateSymbolAsync(string symbol, SecurityValidationWorkflowDto workflow,
            string? workflowReference = null, string? actor = null, bool persistSnapshot = false, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SymbolCalls++;
            if (_capture)
                Calls.Add("symbol:" + symbol);
            return Result;
        }
        public Task<SecurityValidationGateResultDto> ValidateSecurityAsync(Guid securityId, SecurityValidationWorkflowDto workflow,
            string? workflowReference = null, string? actor = null, bool persistSnapshot = false, string? symbol = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            SecurityCalls++;
            if (_capture)
                Calls.Add("id:" + securityId + ":" + symbol);
            return Result;
        }
    }
}

internal sealed record ReconciliationSecurityPopulationSize(int Positions, int PortfolioAccountingRows,
    int TrialBalanceRows, int LedgerAccountingRows);

internal sealed record ReconciliationSecurityPopulationProof(string Name, int IssueCount,
    int ClassificationCount, int SecurityCalls, int SymbolCalls, string OutputSha256, string CallSequenceSha256, string? Output);


using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Holds the indexed reconciliation position checks and first-observation continuity to the
/// scan-based implementations they replaced, kept verbatim below as oracles.
/// </summary>
/// <remarks>
/// The populations are seeded and deliberately awkward: duplicate scopes on either side, case and
/// whitespace variants of symbols, accounts and check ids, unscoped rows, closed rows, missing
/// evidence, legacy breaks without scope or correlation keys, several bank entities, tied creation
/// times and repeated reconciliation run ids.
/// </remarks>
public sealed class ReconciliationRunProjectionEquivalenceTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);
    private static readonly string?[] Accounts = ["book-a", "BOOK-A", " book-a ", "book-b", null, "book-c"];
    private static readonly string[] Symbols = ["AAA", "aaa", " AAA ", "BBB", "Ccc", "ddd", "EEE", "fff"];
    private static readonly Guid[] Securities = [new("00000000-0000-0000-0000-000000000001"), new("00000000-0000-0000-0000-000000000002")];

    [Theory]
    [InlineData(1, 40)]
    [InlineData(2, 120)]
    [InlineData(3, 400)]
    [InlineData(4, 40)]
    [InlineData(5, 120)]
    [InlineData(6, 400)]
    [InlineData(7, 1_000)]
    [InlineData(8, 0)]
    public void BuildPositionChecks_MatchesTheScanBasedProjection(int seed, int scopes)
    {
        var random = new Random(seed);
        var expected = new List<StrategyPositionAccountingEvidence>();
        var actual = new List<StrategyPositionAccountingEvidence>();
        for (var scope = 0; scope < scopes; scope++)
        {
            var account = Accounts[random.Next(Accounts.Length)];
            var symbol = random.Next(4) == 0 ? Symbols[random.Next(Symbols.Length)] : $"S{scope:D4}";
            var isShort = random.Next(5) == 0;
            var baseRow = new StrategyPositionAccountingEvidence(symbol, account, Securities[0], isShort,
                random.Next(4) == 0 ? 0m : 10m + scope, random.Next(4) == 0 ? 0m : 100m + scope * 0.5m, "Shares", 1m, "USD");
            AddRows(expected, baseRow, random);
            AddRows(actual, baseRow, random);
        }

        // Unscoped (null-account) rows and rows only one side holds are part of the population above.
        var inputs = new ReconciliationNormalizedInputs(
            new(At, 0m, 0m, []) { AccountingPositions = expected },
            new(random.Next(6) == 0 ? At.AddMinutes(30) : At, 0m, 0m, []) { AccountingPositions = actual }, [], []);
        var request = new ReconciliationRunRequest("equivalence", MaxAsOfDriftMinutes: random.Next(2) == 0 ? 5 : 60)
        {
            QuantityTolerance = random.Next(2) == 0 ? 0m : 1m,
            BasisAmountTolerance = random.Next(2) == 0 ? 0.01m : 0.5m
        };

        var indexed = new ReconciliationProjectionService().BuildPositionChecks(inputs, request);
        var legacy = LegacyBuildPositionChecks(inputs, request);

        indexed.Should().Equal(legacy);
        if (scopes > 0)
            indexed.Should().NotBeEmpty();
    }

    [Fact]
    public void BuildPositionChecks_EmptyAndMissingPopulationsMatchTheScanBasedProjection()
    {
        var request = new ReconciliationRunRequest("equivalence");
        var row = new StrategyPositionAccountingEvidence("AAA", "book", Securities[0], false, 1m, 1m, "Shares", 1m, "USD");
        foreach (var inputs in new[]
                 {
                     new ReconciliationNormalizedInputs(null, null, [], []),
                     new ReconciliationNormalizedInputs(new(At, 0m, 0m, []) { AccountingPositions = [row] }, null, [], []),
                     new ReconciliationNormalizedInputs(null, new(At, 0m, 0m, []) { AccountingPositions = [row, row with { Symbol = "aaa" }] }, [], [])
                 })
        {
            new ReconciliationProjectionService().BuildPositionChecks(inputs, request)
                .Should().Equal(LegacyBuildPositionChecks(inputs, request));
        }
    }

    [Theory]
    [InlineData(11, 3, 12)]
    [InlineData(12, 5, 30)]
    [InlineData(13, 8, 60)]
    [InlineData(14, 4, 200)]
    [InlineData(15, 6, 12)]
    [InlineData(16, 10, 40)]
    public void UpsertAndNormalize_MatchesTheScanBasedContinuity(int seed, int saves, int checksPerRun)
    {
        var random = new Random(seed);
        var checkIds = Enumerable.Range(0, Math.Max(4, checksPerRun / 2))
            .SelectMany(index => new[] { $"position-Quantity:S{index:D4}", $"POSITION-quantity:s{index:D4} " })
            .Concat(["bank-net-vs-ledger-cash", "Bank-Net-Vs-Ledger-Cash", "cash-balance", "external-statement-vs-internal-cash"])
            .ToArray();
        IReadOnlyList<ReconciliationRunDetail> indexedRetained = [];
        IReadOnlyList<ReconciliationRunDetail> legacyRetained = [];
        var issuedIds = new List<string>();
        var originals = new Dictionary<string, ReconciliationRunDetail>(StringComparer.Ordinal);

        for (var save = 0; save < saves; save++)
        {
            var reconciliationRunId = issuedIds.Count > 0 && random.Next(5) == 0
                ? issuedIds[random.Next(issuedIds.Count)]
                : $"recon-{save:D3}";
            issuedIds.Add(reconciliationRunId);
            var runId = random.Next(6) == 0 ? "other-run" : "strategy-run";
            var createdAt = At.AddMinutes(random.Next(4) == 0 ? save - 1 : save);
            // Reuse an ID only within its original ownership boundary. Exercise invalid
            // transfers independently in the shared repository contract tests.
            originals.TryGetValue(reconciliationRunId, out var prior);
            var incoming = CreateRun(random, reconciliationRunId, prior?.Summary.RunId ?? runId, createdAt, checkIds, checksPerRun);
            if (prior is not null)
                incoming = incoming with { Summary = incoming.Summary with { BankEntityId = prior.Summary.BankEntityId } };
            originals[reconciliationRunId] = incoming;

            // Give the old scan the original observation times for the history it
            // will recompute. It has no separate field for a previously carried age.
            var scanInputs = legacyRetained.Select(run => run.Summary.RunId == incoming.Summary.RunId
                && run.Summary.ReconciliationRunId != reconciliationRunId ? originals[run.Summary.ReconciliationRunId] : run).ToArray();
            var indexed = ReconciliationRunContinuity.UpsertAndNormalize(indexedRetained, incoming);
            var legacy = LegacyReconciliationRunContinuity.UpsertAndNormalize(scanInputs, incoming);

            var comparable = indexed.Select(run => run with
            {
                Breaks = run.Breaks.Select(row => row with { SourceFirstObservedAt = null }).ToArray()
            }).ToArray();
            Serialize(comparable).Should().Be(Serialize(legacy), "save {0} of seed {1} must normalize identically", save, seed);
            indexedRetained = indexed;
            legacyRetained = legacy;
        }

        indexedRetained.SelectMany(static run => run.Breaks).Should().NotBeEmpty();
    }

    private static void AddRows(List<StrategyPositionAccountingEvidence> side, StrategyPositionAccountingEvidence row, Random random)
    {
        var count = random.Next(10) switch { 0 => 0, 1 => 2, 2 => 3, _ => 1 };
        for (var index = 0; index < count; index++)
        {
            side.Add(random.Next(12) switch
            {
                0 => row with { Quantity = null, CoverageFailure = "Quantity evidence is unavailable." },
                1 => row with { MonetaryBasis = null },
                2 => row with { Quantity = row.Quantity + 1m },
                3 => row with { MonetaryBasis = row.MonetaryBasis + 0.25m },
                4 => row with { Currency = random.Next(2) == 0 ? "usd" : "EUR" },
                5 => row with { QuantityUnit = random.Next(2) == 0 ? null : "Contracts" },
                6 => row with { Multiplier = random.Next(2) == 0 ? null : 100m },
                7 => row with { SecurityId = random.Next(3) switch { 0 => null, 1 => Guid.Empty, _ => Securities[1] } },
                8 => row with { Symbol = row.Symbol.ToLowerInvariant() },
                9 => row with { Quantity = 0m, MonetaryBasis = 0m },
                _ => row
            });
        }
    }

    private static ReconciliationRunDetail CreateRun(
        Random random, string reconciliationRunId, string runId, DateTimeOffset createdAt, string[] checkIds, int checks)
    {
        Guid?[] banks = [null, Guid.Parse("10000000-0000-0000-0000-000000000001"), Guid.Parse("10000000-0000-0000-0000-000000000002")];
        string?[] scopes = [null, "bank", " Bank ", "book-a", "BOOK-A"];
        var matches = new List<ReconciliationMatchDto>();
        var breaks = new List<ReconciliationBreakDto>();
        foreach (var checkId in checkIds.OrderBy(_ => random.Next()).Take(checks))
        {
            var bank = banks[random.Next(banks.Length)];
            var scope = scopes[random.Next(scopes.Length)];
            OperationsContinuityCorrelationKeysDto? keys = random.Next(4) switch
            {
                0 => null,
                1 => new(RunId: runId, ReconciliationCaseId: random.Next(2) == 0 ? "case-1" : "CASE-2"),
                2 => new(RunId: runId, FundAccountId: banks[random.Next(banks.Length)]),
                _ => new(RunId: runId)
            };
            if (random.Next(3) == 0)
            {
                matches.Add(new ReconciliationMatchDto(checkId, checkId, "portfolio", "ledger", 1m, 1m, 0m, createdAt, createdAt)
                {
                    BankEntityId = bank,
                    SourceScope = scope,
                    CorrelationKeys = keys
                });
                continue;
            }

            breaks.Add(new ReconciliationBreakDto(checkId, checkId, ReconciliationBreakCategory.AmountMismatch,
                (ReconciliationBreakStatus)random.Next(5), string.Empty, 1m, 2m, 1m, ReconciliationBreakSeverity.High,
                "differs", createdAt, createdAt, keys)
            {
                FirstObservedAt = random.Next(3) == 0 ? null : createdAt.AddMinutes(-random.Next(120)),
                BankEntityId = bank,
                SourceScope = scope
            });
        }

        return new ReconciliationRunDetail(
            new ReconciliationRunSummary(reconciliationRunId, runId, createdAt, createdAt, createdAt,
                matches.Count, breaks.Count, breaks.Count(row => row.Status is not ReconciliationBreakStatus.Matched
                    and not ReconciliationBreakStatus.Resolved), false, 0.01m, 5)
            { BankEntityId = banks[random.Next(banks.Length)] },
            matches, breaks);
    }

    private static string Serialize(IReadOnlyList<ReconciliationRunDetail> runs) => JsonSerializer.Serialize(runs);

    private static IReadOnlyList<StrategyPositionAccountingCheck> LegacyBuildPositionChecks(
        ReconciliationNormalizedInputs inputs, ReconciliationRunRequest request)
    {
        var expected = inputs.Portfolio?.AccountingPositions ?? [];
        var actual = inputs.Ledger?.AccountingPositions ?? [];
        var results = new List<StrategyPositionAccountingCheck>();
        foreach (var key in expected.Concat(actual).Select(Key).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var expectedRows = expected.Where(item => string.Equals(Key(item), key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var actualRows = actual.Where(item => string.Equals(Key(item), key, StringComparison.OrdinalIgnoreCase)).ToArray();
            var e = expectedRows.Length == 1 ? expectedRows[0] : null;
            var a = actualRows.Length == 1 ? actualRows[0] : null;
            if (expectedRows.Length == 0 && a is { Quantity: 0m, MonetaryBasis: 0m, CoverageFailure: null })
                continue;
            // Cardinality failures still need a label; neither unique counterpart may exist.
            var representative = expectedRows.FirstOrDefault() ?? actualRows[0];
            var problem = expectedRows.Length > 1 || actualRows.Length > 1
                ? "Position scope has multiple rows without aggregation authority."
                : e is null || a is null ? "An exact account and position counterpart is unavailable."
                : string.IsNullOrWhiteSpace(e.FinancialAccountId) || string.IsNullOrWhiteSpace(a.FinancialAccountId)
                    ? "Exact financial-account scope is unavailable."
                : e.SecurityId is null || e.SecurityId == Guid.Empty || a.SecurityId is null || a.SecurityId == Guid.Empty || e.SecurityId != a.SecurityId ? "Canonical security identities are missing or disagree."
                : e.Currency is null || a.Currency is null || !string.Equals(e.Currency, a.Currency, StringComparison.OrdinalIgnoreCase)
                    ? "Functional currencies are missing or disagree; no FX translation was requested."
                : inputs.Portfolio is not null && inputs.Ledger is not null
                    && Math.Abs((inputs.Portfolio.AsOf - inputs.Ledger.AsOf).TotalMinutes) > Math.Max(0, request.MaxAsOfDriftMinutes)
                    ? "Position populations have incompatible economic cutoffs." : null;
            var unitProblem = problem ?? (e?.QuantityUnit is null || a?.QuantityUnit is null || e.Multiplier is null || a.Multiplier is null
                ? "Native unit or multiplier evidence is unavailable."
                : e.QuantityUnit != a.QuantityUnit || e.Multiplier != a.Multiplier ? "Native units or multipliers disagree." : null);
            Add(ReconciliationBreakMeasureKindDto.Quantity, e?.Quantity, a?.Quantity, Math.Abs(request.QuantityTolerance),
                e?.QuantityUnit is { } unit ? $"{unit} (multiplier {e.Multiplier})" : a?.QuantityUnit ?? "unknown",
                unitProblem ?? (e?.Quantity is null ? e?.CoverageFailure : null)
                    ?? (a?.Quantity is null ? a?.CoverageFailure : null), unitProblem is not null);
            Add(ReconciliationBreakMeasureKindDto.CostBasis, e?.MonetaryBasis, a?.MonetaryBasis,
                Math.Abs(request.BasisAmountTolerance), e?.Currency ?? a?.Currency ?? "unknown",
                unitProblem ?? (e?.MonetaryBasis is null ? e?.CoverageFailure : null)
                    ?? (a?.MonetaryBasis is null ? a?.CoverageFailure : null), unitProblem is not null);

            void Add(ReconciliationBreakMeasureKindDto kind, decimal? expectedValue, decimal? actualValue,
                decimal tolerance, string unit, string? unavailable, bool incomparable)
            {
                unavailable ??= expectedValue is null || actualValue is null ? "The exact retained measurement is unavailable." : null;
                // The shared measure has one unit. Different scopes, currencies or cutoffs cannot
                // honestly be rendered as two amounts in that unit, even with a warning attached.
                if (incomparable)
                    expectedValue = actualValue = null;
                var variance = expectedValue.HasValue && actualValue.HasValue ? actualValue.Value - expectedValue.Value : (decimal?)null;
                results.Add(new($"position-{kind}:{Uri.EscapeDataString(key)}", $"{representative.Symbol} {kind} [{representative.FinancialAccountId ?? "unscoped"}]",
                    representative.FinancialAccountId, new(kind, expectedValue, actualValue, variance, tolerance, unit, unavailable),
                    unavailable is null && Math.Abs(variance!.Value) <= tolerance));
            }
        }
        return results;
    }

    private static string Key(StrategyPositionAccountingEvidence position) =>
        $"{position.FinancialAccountId?.Trim().ToUpperInvariant() ?? "<unscoped>"}|{position.Symbol.Trim().ToUpperInvariant()}|{(position.IsShort ? "short" : "long")}";

    /// <summary>The continuity normalization before the check-key index, kept verbatim as the oracle.</summary>
    private static class LegacyReconciliationRunContinuity
    {
        public static IReadOnlyList<ReconciliationRunDetail> UpsertAndNormalize(
            IEnumerable<ReconciliationRunDetail> retainedRuns,
            ReconciliationRunDetail incoming)
        {
            ArgumentNullException.ThrowIfNull(retainedRuns);
            ArgumentNullException.ThrowIfNull(incoming);
            ArgumentException.ThrowIfNullOrWhiteSpace(incoming.Summary.ReconciliationRunId);
            ArgumentException.ThrowIfNullOrWhiteSpace(incoming.Summary.RunId);

            // Repositories retain rows newest-first. Preserve that commit order as the tie-breaker when
            // two processes observe the same clock tick; random reconciliation ids must not decide
            // whether a break is currently open or matched.
            var retained = retainedRuns
                .Where(static run => !string.IsNullOrWhiteSpace(run.Summary.ReconciliationRunId))
                .ToArray();
            var runsById = new Dictionary<string, RankedRun>(StringComparer.Ordinal);
            for (var index = 0; index < retained.Length; index++)
            {
                var run = retained[index];
                runsById.TryAdd(
                    run.Summary.ReconciliationRunId,
                    new RankedRun(run, retained.Length - index));
            }

            runsById[incoming.Summary.ReconciliationRunId] = new RankedRun(
                incoming,
                retained.Length + 1);

            foreach (var normalized in NormalizeHistory(
                         runsById.Values
                             .Where(item => string.Equals(
                                 item.Detail.Summary.RunId,
                                 incoming.Summary.RunId,
                                 StringComparison.Ordinal))
                             .OrderBy(static item => item.Detail.Summary.CreatedAt)
                             .ThenBy(static item => item.EqualTimestampOrder)
                             .ThenBy(static item => item.Detail.Summary.ReconciliationRunId, StringComparer.Ordinal)
                             .Select(static item => item.Detail)))
            {
                var ranked = runsById[normalized.Summary.ReconciliationRunId];
                runsById[normalized.Summary.ReconciliationRunId] = ranked with { Detail = normalized };
            }

            return runsById.Values
                .OrderByDescending(static item => item.Detail.Summary.CreatedAt)
                .ThenByDescending(static item => item.EqualTimestampOrder)
                .ThenByDescending(static item => item.Detail.Summary.ReconciliationRunId, StringComparer.Ordinal)
                .Select(static item => item.Detail)
                .ToArray();
        }

        private static IReadOnlyList<ReconciliationRunDetail> NormalizeHistory(
            IEnumerable<ReconciliationRunDetail> history)
        {
            var active = new Dictionary<string, ActiveObservation>(StringComparer.Ordinal);
            var normalizedRuns = new List<ReconciliationRunDetail>();

            foreach (var run in history)
            {
                var matches = run.Matches
                    .Select(match => NormalizeMatch(match, run.Summary))
                    .ToArray();
                foreach (var match in matches)
                {
                    CloseCompatibleObservations(active, Descriptor(match));
                }

                var breaks = new List<ReconciliationBreakDto>(run.Breaks.Count);
                foreach (var breakItem in run.Breaks.Select(item => NormalizeBreak(item, run.Summary)))
                {
                    var descriptor = Descriptor(breakItem);
                    var compatible = FindCompatibleObservations(active, descriptor);
                    var firstObservedAt = compatible
                        .Select(static item => item.FirstObservedAt)
                        .Append(breakItem.FirstObservedAt ?? run.Summary.CreatedAt)
                        .Min();

                    foreach (var observation in compatible)
                    {
                        active.Remove(observation.Identity);
                    }

                    var normalizedBreak = breakItem with { FirstObservedAt = firstObservedAt };
                    breaks.Add(normalizedBreak);

                    if (IsUnresolvedStatus(normalizedBreak.Status))
                    {
                        active[descriptor.Identity] = new ActiveObservation(
                            descriptor.Identity,
                            descriptor.CheckKey,
                            descriptor.BankEntityId,
                            descriptor.SourceScope,
                            descriptor.CorrelationKeys,
                            firstObservedAt);
                    }
                }

                normalizedRuns.Add(run with
                {
                    Matches = matches,
                    Breaks = breaks.ToArray()
                });
            }

            return normalizedRuns;
        }

        private static ReconciliationMatchDto NormalizeMatch(
            ReconciliationMatchDto match,
            ReconciliationRunSummary summary)
        {
            var correlationKeys = EnsureRunCorrelation(match.CorrelationKeys, summary.RunId);
            var bankEntityId = ResolveBankEntity(match.CheckId, match.BankEntityId, summary.BankEntityId);
            var identity = ReconciliationLogicalBreakIdentity.Create(
                match.CheckId,
                bankEntityId,
                match.SourceScope,
                correlationKeys);

            return match with
            {
                LogicalBreakIdentity = identity,
                BankEntityId = bankEntityId,
                SourceScope = NormalizeOptionalLowerInvariant(match.SourceScope),
                CorrelationKeys = correlationKeys
            };
        }

        private static ReconciliationBreakDto NormalizeBreak(
            ReconciliationBreakDto breakItem,
            ReconciliationRunSummary summary)
        {
            var correlationKeys = EnsureRunCorrelation(breakItem.CorrelationKeys, summary.RunId);
            var bankEntityId = ResolveBankEntity(breakItem.CheckId, breakItem.BankEntityId, summary.BankEntityId);
            var identity = ReconciliationLogicalBreakIdentity.Create(
                breakItem.CheckId,
                bankEntityId,
                breakItem.SourceScope,
                correlationKeys);

            return breakItem with
            {
                LogicalBreakIdentity = identity,
                BankEntityId = bankEntityId,
                SourceScope = NormalizeOptionalLowerInvariant(breakItem.SourceScope),
                CorrelationKeys = correlationKeys
            };
        }

        private static OperationsContinuityCorrelationKeysDto EnsureRunCorrelation(
            OperationsContinuityCorrelationKeysDto? correlationKeys,
            string runId)
        {
            if (correlationKeys is null)
            {
                return new OperationsContinuityCorrelationKeysDto(RunId: runId);
            }

            return correlationKeys with { RunId = runId };
        }

        private static Guid? ResolveBankEntity(string checkId, Guid? itemBankEntityId, Guid? runBankEntityId) =>
            IsBankScopedCheck(checkId) ? runBankEntityId ?? itemBankEntityId : itemBankEntityId;

        private static bool IsBankScopedCheck(string checkId) =>
            checkId.StartsWith("bank-", StringComparison.OrdinalIgnoreCase);

        /// <summary>Trims to null and lower-cases.</summary>
        /// <remarks>
        /// Named for the case folding. It previously shared the name and signature of the plain
        /// trim-to-null helper used in dozens of other files, so the difference was invisible at
        /// the call site even though this one changes the value it returns.
        /// </remarks>
        private static string? NormalizeOptionalLowerInvariant(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

        private static bool IsUnresolvedStatus(ReconciliationBreakStatus status) =>
            status is not ReconciliationBreakStatus.Matched and not ReconciliationBreakStatus.Resolved;

        private static ObservationDescriptor Descriptor(ReconciliationMatchDto match) => new(
            match.LogicalBreakIdentity!,
            NormalizeCheckKey(match.CheckId),
            match.BankEntityId,
            match.SourceScope,
            match.CorrelationKeys);

        private static ObservationDescriptor Descriptor(ReconciliationBreakDto breakItem) => new(
            breakItem.LogicalBreakIdentity!,
            NormalizeCheckKey(breakItem.CheckId),
            breakItem.BankEntityId,
            breakItem.SourceScope,
            breakItem.CorrelationKeys);

        private static string NormalizeCheckKey(string checkId) => checkId.Trim().ToLowerInvariant();

        private static IReadOnlyList<ActiveObservation> FindCompatibleObservations(
            IReadOnlyDictionary<string, ActiveObservation> active,
            ObservationDescriptor descriptor)
        {
            if (active.TryGetValue(descriptor.Identity, out var exact))
            {
                return [exact];
            }

            var compatible = active.Values
                .Where(item =>
                    string.Equals(item.CheckKey, descriptor.CheckKey, StringComparison.Ordinal)
                    && ScopesAreCompatible(item, descriptor))
                .ToArray();
            // Legacy rows can omit scope. Carry or close them only when the mapping is unambiguous;
            // an unscoped row must never merge incidents from multiple bank entities or cases.
            return compatible.Length == 1 ? compatible : [];
        }

        private static void CloseCompatibleObservations(
            Dictionary<string, ActiveObservation> active,
            ObservationDescriptor descriptor)
        {
            foreach (var observation in FindCompatibleObservations(active, descriptor))
            {
                active.Remove(observation.Identity);
            }
        }

        private static bool ScopesAreCompatible(ActiveObservation active, ObservationDescriptor candidate) =>
            Compatible(active.BankEntityId, candidate.BankEntityId)
            && Compatible(active.SourceScope, candidate.SourceScope)
            && Compatible(active.CorrelationKeys?.RunId, candidate.CorrelationKeys?.RunId)
            && Compatible(active.CorrelationKeys?.FundAccountId, candidate.CorrelationKeys?.FundAccountId)
            && Compatible(active.CorrelationKeys?.PortfolioSnapshotId, candidate.CorrelationKeys?.PortfolioSnapshotId)
            && Compatible(active.CorrelationKeys?.LedgerBatchId, candidate.CorrelationKeys?.LedgerBatchId)
            && Compatible(active.CorrelationKeys?.LedgerPostingGroupId, candidate.CorrelationKeys?.LedgerPostingGroupId)
            && Compatible(active.CorrelationKeys?.ReconciliationCaseId, candidate.CorrelationKeys?.ReconciliationCaseId);

        private static bool Compatible(Guid? left, Guid? right) =>
            !left.HasValue || !right.HasValue || left.Value == right.Value;

        private static bool Compatible(string? left, string? right) =>
            string.IsNullOrWhiteSpace(left)
            || string.IsNullOrWhiteSpace(right)
            || string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

        private sealed record ObservationDescriptor(
            string Identity,
            string CheckKey,
            Guid? BankEntityId,
            string? SourceScope,
            OperationsContinuityCorrelationKeysDto? CorrelationKeys);

        private sealed record ActiveObservation(
            string Identity,
            string CheckKey,
            Guid? BankEntityId,
            string? SourceScope,
            OperationsContinuityCorrelationKeysDto? CorrelationKeys,
            DateTimeOffset FirstObservedAt);

        private sealed record RankedRun(
            ReconciliationRunDetail Detail,
            int EqualTimestampOrder);
    }
}

using Meridian.Storage.Archival;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using System.Text.Json;

namespace Meridian.Tests.Reconciliation;

/// <summary>
/// Guards the match-artifact schema widening that retains group-aware match records
/// (W9-INGEST-009): a legacy artifact written before groups existed must keep hash-verifying
/// against its recovery checkpoint, replays across the upgrade must converge without corruption
/// reports, and artifacts that assign the same number of matches through different memberships
/// must retain different bytes.
/// </summary>
public sealed class StatementRunMatchArtifactUpgradeTests : IDisposable
{
    private const string Header =
        "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId";
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "meridian-statement-match-artifact-upgrade-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Serialize_LegacyArtifactWithoutGroups_OmitsThePropertyAndRoundTripsByteIdentically()
    {
        // The legacy shape is exactly "no MatchGroups": pre-upgrade writers never serialized the
        // property, and null must keep it out of the payload so a retained legacy artifact
        // reserializes to the same bytes its checkpoint hash was computed over.
        var legacy = Artifact(matchGroups: null);

        var json = JsonSerializer.Serialize(
            legacy,
            StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact);

        json.Should().NotContain("matchGroups");
        var roundTripped = JsonSerializer.Deserialize(
            json,
            StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact);
        roundTripped!.MatchGroups.Should().BeNull();
        JsonSerializer.Serialize(
                roundTripped,
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact)
            .Should().Be(json);
    }

    [Fact]
    public void Serialize_ArtifactWithGroups_RetainsThemAndHashesDifferentlyFromLegacy()
    {
        var withGroups = Artifact(matchGroups:
        [
            Group("group-1", ["IMP-1:1"], ["internal:journal:a", "internal:journal:b"])
        ]);

        var json = JsonSerializer.Serialize(
            withGroups,
            StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact);

        json.Should().Contain("matchGroups");
        StatementDurabilityHashing.Hash(
                withGroups,
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact)
            .Should().NotBe(StatementDurabilityHashing.Hash(
                withGroups with { MatchGroups = null },
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
    }

    [Fact]
    public void Hash_DiffersWhenGroupMembershipDiffers()
    {
        // The row's determinism criterion is only evidenceable if two different split assignments
        // of the same size retain different artifacts.
        var first = Artifact(matchGroups:
        [
            Group("group-1", ["IMP-1:1"], ["internal:journal:a", "internal:journal:b"])
        ]);
        var second = Artifact(matchGroups:
        [
            Group("group-1", ["IMP-1:1"], ["internal:journal:a", "internal:journal:c"])
        ]);

        StatementDurabilityHashing.Hash(
                first,
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact)
            .Should().NotBe(StatementDurabilityHashing.Hash(
                second,
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
    }

    [Fact]
    public async Task Workflow_RunCompletedByPreUpgradeCode_ReplaysWithoutCorruption()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var path = await WriteStatementAsync("legacy-completed.csv");
        var request = Request(path);
        var completed = await CreateWorkflow().CreateAsync(request, timeout.Token);
        var runId = completed.Import.ImportId;
        var legacyArtifact = await RewriteRetainedArtifactAsLegacyAsync(runId, timeout.Token);

        // Point the retained checkpoint at the legacy artifact's hash, exactly as pre-upgrade code
        // recorded it (the legacy type serialized the same five properties in the same order). A
        // completed checkpoint is immutable through the repository, so rewrite the retained file
        // directly — this test fabricates the on-disk state the old code left behind.
        var repository = new FileStatementRunRecoveryRepository(_root);
        var checkpoint = await repository.GetAsync(runId, timeout.Token);
        var checkpointPath = Directory
            .EnumerateFiles(
                Path.Combine(_root, "reconciliation", "statement-runs"),
                "workflow-checkpoint.json",
                SearchOption.AllDirectories)
            .Should().ContainSingle().Subject;
        await StatementRunRecoveryJson.WriteAsync(
            checkpointPath,
            checkpoint! with
            {
                MatchArtifact = new StatementRunStageArtifact(
                    StatementDurabilityHashing.Hash(
                        legacyArtifact,
                        StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
                    legacyArtifact.MatchCount + legacyArtifact.Breaks.Count)
            },
            timeout.Token);

        var replayed = await CreateWorkflow().CreateAsync(request, timeout.Token);

        replayed.Import.ImportId.Should().Be(runId);
        replayed.ExecutedTolerancePolicy.Should().BeNull();
        (await CreateWorkflow().GetAsync(runId, timeout.Token))!.CaseMatchEvidence.Should().BeNull();
        var retained = await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId, timeout.Token);
        retained!.MatchGroups.Should().BeNull("a legacy artifact is adopted as written, never rewritten under its retained hash");
    }

    [Fact]
    public async Task Workflow_LegacyArtifactRetainedBeforeMatchedCheckpoint_IsAdoptedOnReplay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var path = await WriteStatementAsync("legacy-crashed.csv");
        var request = Request(path);
        var interrupted = CreateWorkflow(new ThrowOnceFaultInjector(StatementRunWorkflowFaultPoint.MatchArtifactVerified));

        var act = async () => await interrupted.CreateAsync(request, timeout.Token);

        // The artifact is retained but the Matched checkpoint is not: the crash window the upgrade
        // guidance calls out. Rewrite the retained artifact to the pre-upgrade shape and replay.
        await act.Should().ThrowAsync<InvalidOperationException>();
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync(timeout.Token))
            .Should().ContainSingle().Subject.ImportId;
        var legacyArtifact = await RewriteRetainedArtifactAsLegacyAsync(runId, timeout.Token);

        var recovered = await CreateWorkflow().CreateAsync(request, timeout.Token);

        recovered.Import.ImportId.Should().Be(runId);
        recovered.ExecutedTolerancePolicy.Should().BeNull();
        var repository = new FileStatementRunRecoveryRepository(_root);
        var checkpoint = await repository.GetAsync(runId, timeout.Token);
        checkpoint!.Stage.Should().Be(StatementRunRecoveryStage.Completed);
        checkpoint.MatchArtifact!.Sha256.Should().Be(
            StatementDurabilityHashing.Hash(
                legacyArtifact,
                StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
            "the replay must adopt the retained legacy artifact instead of overwriting it");
        var retained = await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId, timeout.Token);
        retained!.MatchGroups.Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Workflow_ArtifactRetainedByMatcherV4_ReplaysUnderItsOwnRules(bool hasRate, bool hasNotes)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rates = hasRate ? Rates("r1") : null;
        var request = Request(await WriteStatementAsync("matcher-v4.csv", "EUR"));
        var (runId, current) = await InterruptAfterMatchAsync(request, rates, timeout.Token);
        var earlier = await AsMatcherV4Async(current, rates, hasNotes, timeout.Token);
        await WriteRetainedArtifactAsync(runId, earlier, timeout.Token);

        var recovered = await CreateWorkflow(populations: ForeignPosition(), rates: rates).CreateAsync(request, timeout.Token);

        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            earlier, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
            "the retained evidence is adopted, never rewritten");
        recovered.Breaks.Should().BeEmpty("the earlier run accepted this position");
        var preview = await CreateWorkflow(populations: ForeignPosition(), rates: rates).PreviewMatchingAsync(recovered, timeout.Token);
        preview.Should().Be(hasRate
            ? new StatementMatchingPreviewDto(1, 0, true)
            : new StatementMatchingPreviewDto(0, 1, false), "today's rules send an uncompared position to review");
    }

    [Fact]
    public async Task Workflow_ArtifactRetainedByMatcherV5_ReplaysItsUnconditionalReview()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("matcher-v5.csv", "EUR"));
        // With a book value both revisions raise the same break; only the evidence of the blank book
        // value and the fingerprint have to be v5's.
        var (runId, current) = await InterruptAfterMatchAsync(request, null, timeout.Token);
        var statement = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).GetImportAsync(runId, timeout.Token))!;
        var blankBook = ForeignPosition(marketValue: null);
        var v5 = StatementRunMatcher.Match(statement.Import, statement.Rows, await blankBook.GetPopulationsAsync(null!, timeout.Token),
            StatementToleranceProfile.Default, IdentityReconciliationFxRateProvider.Instance, "USD",
            statement.Import.ImportedAtUtc, StatementMatcherRevision.V5);
        var fingerprint = StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default,
            current.SourceComparisonMappingFingerprint, matcher: StatementMatcherRevision.V5);
        var retained = current with
        {
            CaseMatchEvidence = v5.Breaks.ToDictionary(item => item.Record.BreakId, item => item.MatchEvidence),
            SourceComparisonPolicyFingerprint = fingerprint,
            ExecutedTolerancePolicy = current.ExecutedTolerancePolicy! with { ComparisonPolicyFingerprint = fingerprint, Aggregate = null }
        };
        await WriteRetainedArtifactAsync(runId, retained, timeout.Token);

        var recovered = await CreateWorkflow(populations: blankBook).CreateAsync(request, timeout.Token);

        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            retained, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
        recovered.Breaks.Should().ContainSingle();
        (await CreateWorkflow(populations: blankBook).PreviewMatchingAsync(recovered, timeout.Token))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, false), "today's rules have no book value to compare");
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Workflow_PenceBookRetainedByAnEarlierMatcher_ReplaysToTheSameResult(int number)
    {
        var revision = (StatementMatcherRevision)number;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The retained run read a 250 GBp book balance as GBP and matched it. A new run would not.
        var close = new DateOnly(2026, 5, 28);
        var rates = new TableReconciliationFxRateProvider([new("GBP", "USD", 1.25m, new DateOnly(2026, 5, 27))], source: "r1");
        var book = new InternalReconciliationPopulations([],
            [new InternalCashBalance("cash", "EXT-1", "GBp", 250m, "internal:cash", close)], []);
        var path = Path.Combine(_root, "matcher-pence.csv");
        Directory.CreateDirectory(_root);
        await File.WriteAllLinesAsync(path, [Header, "EXT-1,,0,0,250,cash,2026-05-28,,GBP,,"], timeout.Token);
        var request = Request(path) with { StatementPeriodEnd = close };
        var act = async () => await CreateWorkflow(new ThrowOnceFaultInjector(StatementRunWorkflowFaultPoint.MatchArtifactVerified),
            new FixedPopulations(book), rates).CreateAsync(request, timeout.Token);
        await act.Should().ThrowAsync<InvalidOperationException>();
        var statement = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync(timeout.Token)).Single();
        var rows = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter())
            .GetImportAsync(statement.ImportId, timeout.Token))!.Rows;
        var current = (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter())
            .GetAsync(statement.ImportId, timeout.Token))!;
        current.MatchCount.Should().Be(0, "today's rules keep pence and pounds apart");
        var earlier = StatementRunMatcher.Match(statement, rows, book, StatementToleranceProfile.Default, rates, "USD",
            statement.ImportedAtUtc, revision);
        earlier.MatchCount.Should().Be(1);
        var fingerprint = StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default,
            current.SourceComparisonMappingFingerprint, matcher: revision);
        fingerprint.Should().NotBe(current.SourceComparisonPolicyFingerprint, "the two results must not be compared as one policy");
        var retained = current with
        {
            Breaks = [],
            Cases = [],
            MatchCount = 1,
            MatchGroups = earlier.MatchGroups,
            CaseMatchEvidence = new Dictionary<string, Meridian.Contracts.Reconciliation.RetainedStatementMatchEvidence>(),
            MatchGroupAllocations = earlier.GroupAllocations,
            SourceComparisonPolicyFingerprint = fingerprint,
            ExecutedTolerancePolicy = current.ExecutedTolerancePolicy! with { ComparisonPolicyFingerprint = fingerprint, Aggregate = earlier.Aggregate }
        };
        await WriteRetainedArtifactAsync(statement.ImportId, retained, timeout.Token);

        var recovered = await CreateWorkflow(populations: new FixedPopulations(book), rates: rates).CreateAsync(request, timeout.Token);

        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            retained, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
        recovered.Breaks.Should().BeEmpty();
        (await CreateWorkflow(populations: new FixedPopulations(book), rates: rates).PreviewMatchingAsync(recovered, timeout.Token))!
            .MatchCount.Should().Be(0, "a fresh comparison shows the difference instead of rewriting the retained run");
    }

    [Theory]
    [InlineData("ops-user")]
    [InlineData("second-operator")]
    public async Task Workflow_PenceRunStoppedBeforeItsComparison_IsNotFinishedAsPounds(string retriedBy)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var path = Path.Combine(_root, "stopped-pence.csv");
        Directory.CreateDirectory(_root);
        await File.WriteAllLinesAsync(path, [Header, "EXT-1,,0,0,250,cash,2026-05-28,,GBp,,"], timeout.Token);
        var stopping = CreateWorkflow(new ThrowOnceFaultInjector(StatementRunWorkflowFaultPoint.ImportedCheckpointRetained),
            importer: new EarlierImporter(new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()), _root));
        await stopping.Invoking(item => item.CreateAsync(Request(path), timeout.Token)).Should().ThrowAsync<InvalidOperationException>();
        var runId = (await stopping.ListImportsAsync(timeout.Token)).Should().ContainSingle().Subject.ImportId;

        var retry = () => CreateWorkflow().CreateAsync(Request(path) with { ImportedBy = retriedBy }, timeout.Token);

        (await retry.Should().ThrowAsync<InvalidDataException>()).WithMessage("*minor unit such as pence*was not finished*");
        (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId, timeout.Token))
            .Should().BeNull("250 pence must not be compared as 250 pounds");
    }

    /// <summary>Imports a file as it was read before minor units were refused: GBp became GBP.</summary>
    private sealed class EarlierImporter(ICanonicalStatementStore store, string root) : IBrokerStatementService
    {
        public Task<BrokerStatementValidationResult> ValidateAsync(BrokerStatementImportRequest request, CancellationToken ct = default)
            => Task.FromResult(new BrokerStatementValidationResult(true, [], 1));

        public async Task<BrokerStatementImportResult> ImportAsync(BrokerStatementImportRequest request, CancellationToken ct = default)
        {
            var source = await File.ReadAllBytesAsync(request.SourcePath, ct);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(source));
            var key = StatementDuplicateKey.CreateCompatibleKeys(request.FundAccountId, request.StatementPeriodStart,
                request.StatementPeriodEnd, hash, hash)[0];
            var folded = Path.Combine(root, "folded.csv");
            await File.WriteAllTextAsync(folded, (await File.ReadAllTextAsync(request.SourcePath, ct)).Replace("GBp", "GBP"), ct);
            var read = await new CsvBrokerStatementService(new JsonCanonicalStatementStore(Path.Combine(root, "folded"),
                new AtomicFileWriterAdapter())).ImportAsync(request with { SourcePath = folded, SourceFileHash = string.Empty, CanonicalArtifactHash = string.Empty }, ct);
            var import = read.Import with
            {
                ImportId = key,
                DuplicateKey = key,
                SourcePath = request.SourcePath,
                SourceChecksum = hash,
                SourceFileHash = hash,
                CanonicalArtifactHash = hash
            };
            var rows = read.Rows.Select(row => row with { ImportId = key }).ToArray();
            (await store.TrySaveImportWithSourceAsync(import, rows, source, source, ct)).Should().BeTrue();
            return new BrokerStatementImportResult(import, rows);
        }
    }

    [Fact]
    public void PolicyFingerprint_RunWithoutMinorUnits_KeepsTheRetainedV7Value()
    {
        var retained = Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            MatcherRevision = "statement-run-matcher-v7",
            Tolerance = StatementToleranceProfile.Default,
            ExecutedMappingFingerprint = "mapping"
        }));

        StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default, "mapping").Should().Be(retained);
        StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default, "mapping", minorCurrency: true)
            .Should().NotBe(retained);
    }

    [Fact]
    public async Task Workflow_ForeignBookDecisionFailsEvenWhenTheCheckpointMatchesItsArtifact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("foreign-book.csv"));
        var result = await CreateWorkflow().CreateAsync(request, timeout.Token);
        var runId = result.Import.ImportId;
        var artifacts = new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter());
        var original = (await artifacts.GetAsync(runId, timeout.Token))!;
        var policy = original.ExecutedTolerancePolicy!;
        var decision = policy.Aggregate!;
        var mismatched = original with
        {
            ExecutedTolerancePolicy = policy with
            {
                Aggregate = decision with { Scope = decision.Scope! with { LedgerBookId = Guid.NewGuid() } }
            }
        };

        // Simulate a producer that retained a consistent digest over another book's decision.
        await WriteRetainedArtifactAsync(runId, mismatched, timeout.Token);
        var checkpoint = (await new FileStatementRunRecoveryRepository(_root).GetAsync(runId, timeout.Token))!;
        var path = Directory.EnumerateFiles(Path.Combine(_root, "reconciliation", "statement-runs"),
            "workflow-checkpoint.json", SearchOption.AllDirectories).Should().ContainSingle().Which;
        await StatementRunRecoveryJson.WriteAsync(path, checkpoint with
        {
            MatchArtifact = new StatementRunStageArtifact(StatementDurabilityHashing.Hash(
                mismatched, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
                mismatched.MatchCount + mismatched.Breaks.Count)
        }, timeout.Token);

        var open = () => CreateWorkflow().GetAsync(runId, timeout.Token);
        var replay = () => CreateWorkflow().CreateAsync(request, timeout.Token);
        await open.Should().ThrowAsync<InvalidDataException>().WithMessage("*variance assessment*");
        await replay.Should().ThrowAsync<InvalidDataException>().WithMessage("*variance assessment*");
    }

    [Fact]
    public async Task Workflow_ExistingV7PolicyReopensWithItsOriginalHashAndNoInventedAggregate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("pre-aggregate.csv", "EUR"));
        var (runId, current) = await InterruptAfterMatchAsync(request, Rates("r1"), timeout.Token);
        current.ExecutedTolerancePolicy!.Aggregate.Should().NotBeNull();
        var retained = current with { ExecutedTolerancePolicy = current.ExecutedTolerancePolicy with { Aggregate = null } };
        await WriteRetainedArtifactAsync(runId, retained, timeout.Token);

        var recovered = await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r1")).CreateAsync(request, timeout.Token);
        recovered.ExecutedTolerancePolicy.Should().Be(retained.ExecutedTolerancePolicy);
        (await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r1")).PreviewMatchingAsync(recovered, timeout.Token))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, true), "optional policy detail must not create a false divergence");
        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            retained, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
    }

    [Fact]
    public async Task Workflow_ArtifactRetainedByMatcherV6_ReplaysUnderItsOwnFingerprint()
    {
        // main's statement-run-matcher-v6 (#4704) predates business-day windows and the profile-wide
        // settings. A run retained under it must verify and replay as v6, not be read as v7 or v4.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("matcher-v6.csv", "EUR"));
        var (runId, current) = await InterruptAfterMatchAsync(request, Rates("r1"), timeout.Token);
        var fingerprint = StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default,
            current.SourceComparisonMappingFingerprint, matcher: StatementMatcherRevision.V6);
        fingerprint.Should().NotBe(current.SourceComparisonPolicyFingerprint, "v6 and v7 are distinct revisions");
        var retained = current with
        {
            SourceComparisonPolicyFingerprint = fingerprint,
            ExecutedTolerancePolicy = current.ExecutedTolerancePolicy! with { ComparisonPolicyFingerprint = fingerprint, Aggregate = null }
        };
        await WriteRetainedArtifactAsync(runId, retained, timeout.Token);
        var populations = await ForeignPosition().GetPopulationsAsync(null!, timeout.Token);
        StatementRunComparisonEvidence.EarlierRevisionOf(retained, StatementToleranceProfile.Default, populations)
            .Should().Be(StatementMatcherRevision.V6);

        var recovered = await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r1")).CreateAsync(request, timeout.Token);

        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            retained, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
            "the v6 evidence is adopted, never rewritten");
        (await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r1")).PreviewMatchingAsync(recovered, timeout.Token))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, true));
    }

    [Fact]
    public void MatcherV6_MeasuresSettlementInCalendarDaysWhereV7CountsBusinessDays()
    {
        // Friday 29 May settles against Monday 1 June: one business day, three calendar days.
        var profile = StatementToleranceProfile.Default with
        {
            TransactionRules = [new TransactionToleranceRule("one-day", 0.01m, TimeSpan.FromDays(1), 0m)]
        };
        var import = new CanonicalStatementImport("IMP-V6", "custodian", new DateOnly(2026, 5, 31),
            new DateTimeOffset(2026, 5, 31, 12, 0, 0, TimeSpan.Zero), "statements/v6.csv", "checksum", 1, 1)
        {
            FundAccountId = "FUND-1",
            ExternalAccountId = "EXT-1",
            StatementPeriodStart = new DateOnly(2026, 5, 1),
            StatementPeriodEnd = new DateOnly(2026, 5, 31)
        };
        CanonicalStatementRow[] rows =
        [
            new("IMP-V6", 1, "EXT-1", "SPY", 10m, 0m, -5_000m, "trade", new DateOnly(2026, 5, 28), "raw-1")
            {
                SettlementDate = new DateOnly(2026, 5, 29)
            }
        ];
        var book = new InternalReconciliationPopulations([], [],
            [new InternalLedgerTransaction("internal-txn:SPY", null, "EXT-1", "SPY", "USD", new DateOnly(2026, 5, 28),
                new DateOnly(2026, 6, 1), "trade", 10m, -5_000m, "internal:journal:spy")]);

        StatementRunMatchResult Run(StatementMatcherRevision revision) => StatementRunMatcher.Match(import, rows, book, profile,
            IdentityReconciliationFxRateProvider.Instance, "USD", import.ImportedAtUtc, revision);

        Run(StatementMatcherRevision.Current).MatchCount.Should().Be(1);
        Run(StatementMatcherRevision.Current).Breaks.Should().BeEmpty();
        Run(StatementMatcherRevision.V7).MatchCount.Should().Be(1, "a run retained as v7 replays with business-day windows");
        Run(StatementMatcherRevision.V7).Breaks.Should().BeEmpty();
        Run(StatementMatcherRevision.V6).MatchCount.Should().Be(0, "v6 replays with calendar-day windows");
        Run(StatementMatcherRevision.V6).Breaks.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Workflow_RateTableEditedWithoutChangingTheUsedRate_ReplaysAndAgrees()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("rate-table.csv", "EUR"));
        var (_, retained) = await InterruptAfterMatchAsync(request, Rates("r1"), timeout.Token);

        var recovered = await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r2")).CreateAsync(request, timeout.Token);

        recovered.MatchArtifactSha256.Should().Be(StatementDurabilityHashing.Hash(
            retained, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));
        (await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r2")).PreviewMatchingAsync(recovered, timeout.Token))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, true));
    }

    [Fact]
    public async Task Workflow_UsedRateChangedBeforeReplay_StillReportsAConflict()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = Request(await WriteStatementAsync("rate-changed.csv", "EUR"));
        await InterruptAfterMatchAsync(request, Rates("r1"), timeout.Token);

        var act = async () => await CreateWorkflow(populations: ForeignPosition(), rates: Rates("r2", 1.2m))
            .CreateAsync(request, timeout.Token);

        await act.Should().ThrowAsync<StatementRunRecoveryConflictException>();
    }

    private static TableReconciliationFxRateProvider Rates(string source, decimal rate = 1.1m)
        => new([new("EUR", "USD", rate, new DateOnly(2026, 5, 27))], source: source);

    private async Task<(string RunId, StatementRunMatchArtifact Artifact)> InterruptAfterMatchAsync(
        StatementRunRequest request, IReconciliationFxRateProvider? rates, CancellationToken ct)
    {
        var act = async () => await CreateWorkflow(
            new ThrowOnceFaultInjector(StatementRunWorkflowFaultPoint.MatchArtifactVerified), ForeignPosition(), rates)
            .CreateAsync(request, ct);
        await act.Should().ThrowAsync<InvalidOperationException>();
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync(ct))
            .Should().ContainSingle().Subject.ImportId;
        return (runId, (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId, ct))!);
    }

    /// <summary>The artifact matcher v4 retained for the same input: quantity-only acceptance and no FX rates.</summary>
    private async Task<StatementRunMatchArtifact> AsMatcherV4Async(StatementRunMatchArtifact current,
        IReconciliationFxRateProvider? rates, bool hasNotes, CancellationToken ct)
    {
        var statement = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter())
            .GetImportAsync(current.RunId, ct))!;
        var populations = await ForeignPosition().GetPopulationsAsync(null!, ct);
        var matched = StatementRunMatcher.Match(statement.Import, statement.Rows, populations, StatementToleranceProfile.Default,
            rates ?? IdentityReconciliationFxRateProvider.Instance, "USD", statement.Import.ImportedAtUtc, StatementMatcherRevision.V4);
        matched.MatchGroups.Should().ContainSingle().Which.MatchTier.Should().Be("Exact");
        matched.GroupAllocations.Values.SelectMany(match => match.SourceAllocations)
            .Should().OnlyContain(row => row.FxConversion == null);
        var fingerprint = StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default,
            current.SourceComparisonMappingFingerprint, matcher: StatementMatcherRevision.V4);
        fingerprint.Should().NotBe(current.SourceComparisonPolicyFingerprint);
        var earlier = current with
        {
            Breaks = [],
            Cases = [],
            MatchCount = 1,
            MatchGroups = matched.MatchGroups,
            CaseMatchEvidence = new Dictionary<string, Meridian.Contracts.Reconciliation.RetainedStatementMatchEvidence>(),
            MatchGroupAllocations = matched.GroupAllocations,
            SourceComparisonPolicyFingerprint = fingerprint,
            ExecutedTolerancePolicy = current.ExecutedTolerancePolicy! with { ComparisonPolicyFingerprint = fingerprint, Aggregate = null }
        };
        return hasNotes ? earlier : StatementRunComparisonEvidence.WithoutSkippedValueNotes(earlier);
    }

    private static IInternalReconciliationPopulationProvider ForeignPosition(decimal? marketValue = 5_500m) => new FixedPopulations(new(
        [new InternalPortfolioPosition("i-spy", "EXT-1", "SPY", new DateOnly(2026, 5, 28), 10m, marketValue, "internal:pos:spy")], [], []));

    private sealed class FixedPopulations(InternalReconciliationPopulations populations) : IInternalReconciliationPopulationProvider
    {
        public Task<InternalReconciliationPopulations> GetPopulationsAsync(
            InternalReconciliationPopulationContext context, CancellationToken ct = default) => Task.FromResult(populations);
    }

    /// <summary>
    /// Rewrites the retained match artifact for <paramref name="runId"/> to the pre-upgrade shape
    /// (no match groups) and returns the legacy artifact, simulating a run written before groups
    /// were retained.
    /// </summary>
    private async Task<StatementRunMatchArtifact> RewriteRetainedArtifactAsLegacyAsync(
        string runId,
        CancellationToken ct)
    {
        var store = new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter());
        var current = await store.GetAsync(runId, ct);
        current!.MatchGroups.Should().NotBeNull("new runs must retain match groups");
        var legacy = current with
        {
            MatchGroups = null,
            ExecutedTolerancePolicy = null,
            CaseMatchEvidence = null,
            MatchGroupAllocations = null,
            SourceComparisonPolicyFingerprint = StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default,
                current.SourceComparisonMappingFingerprint, legacy: true)
        };
        await WriteRetainedArtifactAsync(runId, legacy, ct);
        return legacy;
    }

    private async Task WriteRetainedArtifactAsync(string runId, StatementRunMatchArtifact artifact, CancellationToken ct)
    {
        var artifactPath = Path.Combine(
            _root,
            "reconciliation",
            "statement-runs",
            ReconciliationRecordFileName.For(runId),
            "workflow-match-artifact.json");
        File.Exists(artifactPath).Should().BeTrue();
        await File.WriteAllTextAsync(
            artifactPath,
            JsonSerializer.Serialize(artifact, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact),
            ct);
    }

    private StatementRunWorkflowService CreateWorkflow(IStatementRunWorkflowFaultInjector? faultInjector = null,
        IInternalReconciliationPopulationProvider? populations = null, IReconciliationFxRateProvider? rates = null,
        IBrokerStatementService? importer = null)
    {
        var imports = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        return new StatementRunWorkflowService(
            imports,
            new JsonReconciliationCaseStore(_root, new AtomicFileWriterAdapter()),
            new JsonReconciliationBreakStore(_root, new AtomicFileWriterAdapter()),
            importer ?? new CsvBrokerStatementService(imports),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()),
            populations ?? EmptyInternalReconciliationPopulationProvider.Instance,
            rates ?? IdentityReconciliationFxRateProvider.Instance,
            new InMemoryStatementToleranceProfileProvider(),
            new FileStatementRunRecoveryRepository(_root),
            new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()),
            faultInjector,
            new FileStatementCaseworkCommitStore(_root, new AtomicFileWriterAdapter()));
    }

    private async Task<string> WriteStatementAsync(string fileName, string currency = "USD")
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, fileName);
        await File.WriteAllLinesAsync(
            path,
            [Header, $"EXT-1,SPY,10,500,5000,position,2026-05-28,,{currency},,"]);
        return path;
    }

    private static StatementRunRequest Request(string path) => new(
        Broker: "custodian",
        SourceInstitution: "Sample Custodian",
        FundAccountId: "FUND-1",
        ExternalAccountId: "EXT-1",
        StatementPeriodStart: new DateOnly(2026, 5, 1),
        StatementPeriodEnd: new DateOnly(2026, 5, 31),
        SourcePath: path,
        OriginalFileName: Path.GetFileName(path),
        MappingProfileId: "canonical-csv-v1",
        ToleranceProfileId: StatementToleranceProfile.DefaultProfileId,
        ImportedBy: "ops-user",
        SourceFileHash: string.Empty);

    private static StatementRunMatchArtifact Artifact(IReadOnlyList<StatementRunMatchGroupRecord>? matchGroups)
        => new("IMP-1", "IMP-1", [], [], matchGroups?.Count ?? 1)
        {
            MatchGroups = matchGroups
        };

    private static StatementRunMatchGroupRecord Group(
        string groupId,
        IReadOnlyList<string> statementReferences,
        IReadOnlyList<string> internalReferences)
        => new(
            groupId,
            "Transaction",
            "Exact",
            ["statement-transaction-split-v1"],
            statementReferences,
            internalReferences,
            1.00m);

    private sealed class ThrowOnceFaultInjector(StatementRunWorkflowFaultPoint point) : IStatementRunWorkflowFaultInjector
    {
        private int _remaining = 1;

        public Task OnPointAsync(
            StatementRunWorkflowFaultPoint faultPoint,
            string runId,
            CancellationToken ct = default)
        {
            if (faultPoint == point && Interlocked.Exchange(ref _remaining, 0) == 1)
            {
                throw new InvalidOperationException($"Injected statement-run fault at {faultPoint}.");
            }

            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

using FluentAssertions;
using Meridian.Contracts.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Xunit;

namespace Meridian.Tests.Reconciliation;

public sealed class StatementToleranceProfileStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-tolerance-store-");
    private DateTimeOffset _now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _root.Delete(recursive: true);

    private StatementToleranceProfileStore Store() => new(_root.FullName, () => _now);

    private static StatementToleranceRulesDto Rules(decimal cash = 1m, decimal days = 1m, decimal quantity = 0.0001m) => new(
        [new StatementCashToleranceRuleDto("cash", cash, null, days)],
        [new StatementPositionToleranceRuleDto("position", quantity, 0m, 0m)],
        [new StatementTransactionToleranceRuleDto("transaction", cash, days, 0m)]);

    private string LegacyPath => Path.Combine(_root.FullName, "reconciliation", "tolerance-profiles.json");

    private void WriteLegacy(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyPath)!);
        File.WriteAllText(LegacyPath, json);
    }

    [Fact]
    public async Task NewHost_ResolvesTheBuiltInDefaultExactly()
    {
        var store = Store();

        var catalog = await store.GetCatalogAsync();
        var resolved = await store.GetProfileAsync(StatementToleranceProfile.DefaultProfileId);

        catalog.Profiles.Should().ContainSingle().Which.IsBuiltIn.Should().BeTrue();
        catalog.CompatibilityNotes.Should().BeEmpty();
        resolved.Should().BeEquivalentTo(StatementToleranceProfile.Default,
            "the built-in five-minute settlement window must round-trip exactly so recorded run fingerprints do not change");
        resolved.CashRules[0].SettlementDateTolerance.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task CreateAndRevise_KeepEveryVersionAndApplyTheCurrentOneWithoutRestart()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 5m), "Custodian rounds to whole dollars"), "controller");

        _now = _now.AddHours(1);
        var revised = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 2m), "Tighten after review"), "controller");

        revised.Current.Version.Should().Be(2);
        revised.History.Select(static version => version.Version).Should().Equal(2, 1);
        (await store.GetProfileAsync("custody-cash")).CashRules[0].AbsoluteCashTolerance.Should().Be(2m);
        (await store.GetVersionAsync("custody-cash", 1))!.Rules.CashRules[0].AbsoluteCashTolerance.Should().Be(5m,
            "a run that recorded version 1 keeps meaning the thresholds it was matched with");

        var reopened = Store();
        (await reopened.GetProfileAsync("custody-cash")).Version.Should().Be(2, "revisions survive a restart");
        (await reopened.GetAuditAsync()).Select(static entry => entry.Action).Should().Equal("Revised", "Created");
    }

    [Fact]
    public async Task ConcurrentEdit_IsRefusedAsStale()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 5m), "Start"), "a");
        await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, Rules(cash: 4m), "First editor"), "a");

        var second = () => store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, Rules(cash: 3m), "Second editor"), "b");

        (await second.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("stale_version");
        (await store.GetProfileAsync("custody-cash")).CashRules[0].AbsoluteCashTolerance.Should().Be(4m);
    }

    [Fact]
    public async Task Loosening_RequiresExplicitConfirmation()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "a");

        var unconfirmed = () => store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Too many breaks"), "a");
        (await unconfirmed.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("loosening_not_acknowledged");

        var confirmed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Too many breaks", AcknowledgeLoosening: true), "a");
        confirmed.Current.Version.Should().Be(1, "a confirmed loosening waits for a second person");
        confirmed.Pending!.ProposedVersion.Should().Be(2);
        await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Reviewed"), "b");

        var tightened = await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(2, Rules(cash: 10m), "Narrow again"), "a");
        tightened.Current.Version.Should().Be(3, "narrowing needs no confirmation or approval");
    }

    [Theory]
    [InlineData(-0.01, 1, "cannot be negative")]
    [InlineData(1, 45, "at most 31 days")]
    public async Task InvalidUnits_AreRejectedBeforeAnyRunUsesThem(double cash, double days, string expected)
    {
        var store = Store();

        var create = () => store.CreateAsync(new CreateStatementToleranceProfileRequest("bad-units", Rules(cash: (decimal)cash, days: (decimal)days), "Test"), "a");

        var failure = (await create.Should().ThrowAsync<StatementToleranceProfileException>()).Which;
        failure.Code.Should().Be("invalid_rules");
        failure.Message.Should().Contain(expected);
        var lookup = async () => await store.GetProfileAsync("bad-units");
        await lookup.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public void EmptyCategory_IsRefusedBecauseItsRowsWouldNeverMatch()
    {
        var problems = StatementToleranceProfileStore.ValidateRules(Rules() with { PositionRules = [] });

        problems.Should().ContainSingle().Which.Should().Contain("position");
    }

    [Fact]
    public async Task Preview_ReportsDirectionScheduleAndRetainedRunReachWithoutSaving()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m, days: 1m), "Start"), "a");

        var preview = await store.PreviewAsync("custody-cash", Rules(cash: 5m, days: 0m),
            [new("sched-1", "custody-cash", true), new("sched-2", "CUSTODY-CASH", false), new("sched-3", "statement-default", true)],
            ["custody-cash", "custody-cash", "", null, "other"]);

        preview.Loosens.Should().BeTrue();
        preview.ProposedVersion.Should().Be(2);
        preview.Changes.Should().Contain(change => change.Category == "Cash" && change.Setting == "absoluteCashTolerance"
            && change.Before == 1m && change.After == 5m && change.Direction == "Looser");
        preview.Changes.Should().Contain(change => change.Setting == "settlementDateToleranceDays" && change.Direction == "Tighter");
        preview.AffectedScheduleIds.Should().Equal("sched-1", "sched-2");
        preview.RetainedImportCount.Should().Be(2);
        preview.Consequences.Should().Contain(line => line.Contains("keeps the version recorded on its run"));
        preview.NotEstablished.Should().Contain(line => line.Contains("not re-matched"));
        (await store.GetProfileAsync("custody-cash")).Version.Should().Be(1, "a preview saves nothing");
    }

    [Fact]
    public async Task Preview_ForANewIdCountsSchedulesThatFailToday()
    {
        var store = Store();

        var preview = await store.PreviewAsync("prime-broker", Rules(), [new("sched-9", "prime-broker", true)], []);

        preview.IsNewProfile.Should().BeTrue();
        preview.Loosens.Should().BeFalse();
        preview.Changes.Should().OnlyContain(change => change.Direction == "Added");
        preview.Consequences.Should().Contain(line => line.Contains("fail today"));
    }

    [Fact]
    public async Task LegacyFile_IsImportedAtItsDeclaredVersionAndUnsupportedFieldsAreReported()
    {
        WriteLegacy("""
            {
              "profiles": [
                {
                  "profileId": "statement-loose", "version": 3, "marketValueBps": 4,
                  "cashRules": [ { "ruleId": "c1", "absoluteCashTolerance": 1.00, "basisPointCashTolerance": null, "settlementDateToleranceDays": 5 } ],
                  "positionRules": [ { "ruleId": "p1", "quantityTolerance": 0.0001, "marketValueTolerance": 0, "priceTolerance": 0 } ],
                  "transactionRules": [ { "ruleId": "t1", "absoluteCashTolerance": -1.00, "settlementDateToleranceDays": 5, "priceTolerance": 0 } ]
                }
              ]
            }
            """);
        var store = Store();

        var loose = await store.GetProfileAsync("statement-loose");
        var catalog = await store.GetCatalogAsync();

        loose.Version.Should().Be(3, "runs that recorded version 3 must resolve to the same thresholds");
        loose.CashRules[0].SettlementDateTolerance.Should().Be(TimeSpan.FromDays(5));
        catalog.Profiles.Single(profile => profile.ProfileId == "statement-loose").Current.Origin
            .Should().Be(StatementToleranceProfileOrigins.ImportedFromLegacyFile);
        catalog.CompatibilityNotes.Should().Contain(note => note.Contains("marketValueBps"));
        catalog.CompatibilityNotes.Should().Contain(note => note.Contains("cannot be negative"));

        await store.ReviseAsync("statement-loose",
            new ReviseStatementToleranceProfileRequest(3, Rules(cash: 1m, days: 5m), "Correct negative amount", AcknowledgeLoosening: true), "controller");
        var next = await store.ApproveAsync("statement-loose", new ApproveStatementToleranceRevisionRequest(4, await WaitingProposal(store), "Checked"), "reviewer");
        next.Current.Version.Should().Be(4);
    }

    [Fact]
    public async Task LegacyFile_EditedAfterImport_IsReportedRatherThanSilentlyApplied()
    {
        WriteLegacy("""{ "profiles": [] }""");
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(), "Start"), "a");

        WriteLegacy("""{ "profiles": [ { "profileId": "custody-cash", "version": 9, "cashRules": [], "positionRules": [], "transactionRules": [] } ] }""");

        (await store.GetProfileAsync("custody-cash")).Version.Should().Be(1);
        (await store.GetCatalogAsync()).CompatibilityNotes.Should().Contain(note => note.Contains("no longer apply"));
    }

    [Fact]
    public async Task NewerSchema_IsRefusedAndLeftUntouched()
    {
        var path = Path.Combine(_root.FullName, "reconciliation", "tolerance-profile-store.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string future = """{ "schemaVersion": 2, "profiles": [ { "profileId": "x", "isBuiltIn": false, "versions": [] } ], "audit": [] }""";
        File.WriteAllText(path, future);
        var store = Store();

        var read = () => store.GetCatalogAsync();

        (await read.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("unsupported_schema");
        File.ReadAllText(path).Should().Be(future);
    }

    [Fact]
    public async Task UnknownStoreFields_AreKeptWhenSavedAndReported()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(), "Start"), "a");
        var path = Path.Combine(_root.FullName, "reconciliation", "tolerance-profile-store.json");
        var json = File.ReadAllText(path);
        File.WriteAllText(path, json.TrimEnd().TrimEnd('}') + """, "reviewPolicy": { "required": true } }""");

        await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, Rules(quantity: 0m), "Exact quantity"), "a");

        File.ReadAllText(path).Should().Contain("reviewPolicy");
        (await store.GetCatalogAsync()).CompatibilityNotes.Should().Contain(note => note.Contains("reviewPolicy"));
    }

    [Fact]
    public async Task Loosening_WaitsForASecondPersonAndChangesNoRunUntilApproved()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");

        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Too many breaks", AcknowledgeLoosening: true), "maker");

        proposed.Pending!.ProposedBy.Should().Be("maker");
        proposed.Pending.BaseVersion.Should().Be(1);
        proposed.Pending.Changes.Should().Contain(change => change.Direction == "Looser");
        (await store.GetProfileAsync("custody-cash")).CashRules[0].AbsoluteCashTolerance.Should().Be(1m,
            "a pending loosening reaches no run");

        var selfApproval = async () => await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Mine"), "MAKER");
        (await selfApproval.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("self_approval");

        var second = () => store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 60m), "Even wider", AcknowledgeLoosening: true), "other");
        (await second.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("pending_revision_exists");

        _now = _now.AddHours(2);
        var approved = await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Reviewed the breaks"), "checker");

        approved.Pending.Should().BeNull();
        approved.Current.Version.Should().Be(2);
        approved.Current.ChangedBy.Should().Be("maker");
        approved.Current.ApprovedBy.Should().Be("checker");
        approved.Current.EffectiveFrom.Should().Be(new DateOnly(2026, 12, 7));
        (await store.GetAuditAsync()).Select(static entry => entry.Action)
            .Should().Equal("ApprovedLoosening", "ProposedLoosening", "Created");
    }

    /// <summary>The id of the proposal now waiting; "none" when nothing is.</summary>
    private static async Task<string> WaitingProposal(StatementToleranceProfileStore store) =>
        (await store.GetCatalogAsync()).Profiles.Select(static profile => profile.Pending?.ProposalId)
            .FirstOrDefault(static id => id is not null) ?? "none";

    [Fact]
    public async Task Decision_IsRefusedWhenAnotherProposalReplacedTheReviewedOne()
    {
        // The approver opens a proposal for 5. It is withdrawn and 500 is proposed under the same version number.
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        var reviewed = (await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 5m), "Wider", AcknowledgeLoosening: true), "maker")).Pending!;
        await store.WithdrawAsync("custody-cash", new WithdrawStatementToleranceRevisionRequest(2, reviewed.ProposalId!, "Mistake"), "maker");
        var replacement = (await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 500m), "Wider", AcknowledgeLoosening: true), "maker")).Pending!;
        replacement.ProposedVersion.Should().Be(reviewed.ProposedVersion, "the version number alone cannot tell them apart");

        foreach (var id in new[] { reviewed.ProposalId!, null!, "" })
        {
            var approve = () => store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, id, "Looks right"), "checker");
            (await approve.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("stale_pending_revision");
            var withdraw = () => store.WithdrawAsync("custody-cash", new WithdrawStatementToleranceRevisionRequest(2, id, "Not needed"), "checker");
            (await withdraw.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("stale_pending_revision");
        }

        (await store.GetProfileAsync("custody-cash")).CashRules[0].AbsoluteCashTolerance.Should().Be(1m);
        var approved = await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, replacement.ProposalId!, "Reviewed 500"), "checker");
        approved.Current.Rules.CashRules[0].AbsoluteCashTolerance.Should().Be(500m);
    }

    [Fact]
    public async Task ProposalId_IsTheSameAfterARestart()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1.50m), "Start"), "maker");
        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 5.00m), "Wider", AcknowledgeLoosening: true), "maker");

        (await WaitingProposal(Store())).Should().Be(proposed.Pending!.ProposalId);
    }

    [Fact]
    public async Task ApprovedLoosening_AppliesOnlyFromItsEffectiveDate()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "From next month", new DateOnly(2027, 1, 1)), "checker");

        (await store.GetProfileAsync("custody-cash", new DateOnly(2026, 12, 31))).Version.Should().Be(1,
            "a December statement keeps the thresholds in force before the loosening");
        (await store.GetProfileAsync("custody-cash", new DateOnly(2027, 1, 31))).Version.Should().Be(2);
        (await store.GetProfileAsync("custody-cash")).Version.Should().Be(1, "today is before the effective date");
    }

    [Fact]
    public async Task EarlierEffectiveDate_MustBeConfirmed()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Wider", AcknowledgeLoosening: true), "maker");

        var unconfirmed = async () => await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "November too", new DateOnly(2026, 11, 1)), "checker");
        (await unconfirmed.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("effective_date_in_past");

        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "November too", new DateOnly(2026, 11, 1), AcknowledgeEarlierPeriods: true), "checker");
        (await store.GetProfileAsync("custody-cash", new DateOnly(2026, 11, 30))).Version.Should().Be(2);
        (await store.GetAuditAsync())[0].Reason.Should().Contain("periods that had already ended");
    }

    [Fact]
    public async Task PendingLoosening_IsRefusedWhenTheProfileChangedAndCanBeWithdrawn()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 5m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, Rules(cash: 2m), "Tighten meanwhile"), "other");

        var stale = async () => await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Late"), "checker");
        (await stale.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("stale_pending_revision");

        var withdrawn = await store.WithdrawAsync("custody-cash", new WithdrawStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Superseded"), "maker");
        withdrawn.Pending.Should().BeNull();
        withdrawn.Current.Version.Should().Be(2);
        var none = async () => await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "Nothing"), "checker");
        (await none.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("no_pending_revision");
    }

    [Fact]
    public async Task MatchingSettings_AreVersionedAndWideningThemIsALoosening()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash",
            Rules() with { CandidateDateWindowDays = 1, AbsorbedVarianceCap = 10m }, "Start"), "maker");

        var narrowed = await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1,
            Rules() with { CandidateDateWindowDays = 0, AbsorbedVarianceCap = 5m }, "Tighter"), "maker");
        narrowed.Current.Version.Should().Be(2, "a narrower window and a lower limit are tightenings");
        var applied = await store.GetProfileAsync("custody-cash");
        applied.CandidateDateWindowDays.Should().Be(0);
        applied.AbsorbedVarianceCap.Should().Be(5m);

        var removeCap = StatementToleranceProfileStore.Compare(narrowed.Current.Rules, Rules() with { CandidateDateWindowDays = 0 });
        removeCap.Should().ContainSingle(change => change.Setting == "absorbedVarianceCap").Which.Direction.Should().Be("Looser");
        var wider = StatementToleranceProfileStore.Compare(narrowed.Current.Rules, Rules() with { CandidateDateWindowDays = 3, AbsorbedVarianceCap = 5m });
        wider.Should().ContainSingle(change => change.Setting == "candidateDateWindowDays").Which.Direction.Should().Be("Looser");

        StatementToleranceProfileStore.ValidateRules(Rules() with { CandidateDateWindowDays = 40 })
            .Should().ContainSingle(problem => problem.Contains("candidate window"));
        StatementToleranceProfileStore.ValidateRules(Rules() with { AbsorbedVarianceCap = -1m })
            .Should().ContainSingle(problem => problem.Contains("cannot be negative"));
    }

    [Fact]
    public async Task BasisPointValueTolerance_NeedsASecondPersonAndReachesTheMatcher()
    {
        static StatementToleranceRulesDto WithBasisPoints(decimal? bps) => Rules() with
        {
            PositionRules = [new StatementPositionToleranceRuleDto("position", 0.0001m, 0m, 0m) { BasisPointMarketValueTolerance = bps }]
        };
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(), "Start"), "maker");

        var unconfirmed = () => store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(1, WithBasisPoints(10m), "Close prices"), "maker");
        (await unconfirmed.Should().ThrowAsync<StatementToleranceProfileException>()).Which.Code.Should().Be("loosening_not_acknowledged");

        var held = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, WithBasisPoints(10m), "Close prices", AcknowledgeLoosening: true), "maker");
        held.Current.Version.Should().Be(1);
        held.Pending!.Changes.Should().ContainSingle(change => change.Setting == "basisPointMarketValueTolerance" && change.Direction == "Looser");

        await store.ApproveAsync("custody-cash", new ApproveStatementToleranceRevisionRequest(held.Pending.ProposedVersion, held.Pending.ProposalId!, "Agreed"), "checker");
        (await Store().GetProfileAsync("custody-cash")).PositionRules.Should().ContainSingle()
            .Which.BasisPointMarketValueTolerance.Should().Be(10m, "a reloaded store keeps the setting");

        StatementToleranceProfileStore.ValidateRules(WithBasisPoints(-1m)).Should().ContainSingle(problem => problem.Contains("cannot be negative"));
        StatementToleranceProfileStore.ValidateRules(WithBasisPoints(10_001m)).Should().ContainSingle(problem => problem.Contains("at most 10000"));
    }

    [Fact]
    public void UnsetBasisPointValueTolerance_LeavesRetainedRunFingerprintsUnchanged()
    {
        var rule = StatementToleranceProfile.Default.PositionRules[0];
        System.Text.Json.JsonSerializer.Serialize(rule).Should().Be(
            """{"RuleId":"position-default-v1","QuantityTolerance":0.0001,"MarketValueTolerance":0,"PriceTolerance":0}""",
            "retained runs fingerprint this exact shape");

        var widened = StatementToleranceProfile.Default with { PositionRules = [rule with { BasisPointMarketValueTolerance = 10m }] };
        StatementRunComparisonEvidence.PolicyFingerprint(widened, null)
            .Should().NotBe(StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default, null));
    }

    [Fact]
    public async Task TighteningAnApprovedLoosening_NeverReachesPeriodsBeforeItsEffectiveDate()
    {
        // v1 allows 0.01; v2 allows 5.00 from 2027-01-01. A one-person "tightening" to 4.99 must not
        // apply 4.99 to December, which v1 still governs.
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 0.01m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 5m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "From January", new DateOnly(2027, 1, 1)), "checker");

        var tightened = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(2, Rules(cash: 4.99m), "Slightly tighter"), "maker");

        tightened.Current.Version.Should().Be(3);
        tightened.Current.EffectiveFrom.Should().Be(new DateOnly(2027, 1, 1), "a tightening inherits the effective date it narrows");
        var december = await store.GetProfileAsync("custody-cash", new DateOnly(2026, 12, 31));
        december.Version.Should().Be(1);
        december.CashRules[0].AbsoluteCashTolerance.Should().Be(0.01m);
        (await store.GetProfileAsync("custody-cash", new DateOnly(2027, 1, 31))).CashRules[0].AbsoluteCashTolerance.Should().Be(4.99m);
        (await store.GetProfileAsync("custody-cash")).Version.Should().Be(1, "today is still governed by version 1");
    }

    [Fact]
    public async Task Tightening_LeavesNoPeriodLooserThanTheVersionInForceForIt()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 3m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "From March", new DateOnly(2027, 3, 1)), "checker");
        var before = new Dictionary<DateOnly, decimal>();
        DateOnly[] periods = [new(2026, 12, 31), new(2027, 2, 28), new(2027, 3, 31), new(2027, 6, 30)];
        foreach (var period in periods)
            before[period] = (await store.GetProfileAsync("custody-cash", period)).CashRules[0].AbsoluteCashTolerance;

        await store.ReviseAsync("custody-cash", new ReviseStatementToleranceProfileRequest(2, Rules(cash: 2m), "Narrower"), "maker");

        foreach (var period in periods)
            (await store.GetProfileAsync("custody-cash", period)).CashRules[0].AbsoluteCashTolerance
                .Should().BeLessThanOrEqualTo(before[period], $"the period ending {period:yyyy-MM-dd} must not loosen");
    }

    [Fact]
    public async Task PendingLoosening_ShowsTheChangeFromTheVersionInForceToday()
    {
        // v1 = 1 today, v2 = 50 from March. Proposing 51 reads 50 -> 51 against v2, but today's limit would
        // go from 1 to 51 if approved from today.
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "From March", new DateOnly(2027, 3, 1)), "checker");

        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(2, Rules(cash: 51m), "Wider still", AcknowledgeLoosening: true), "maker");

        var pending = proposed.Pending!;
        pending.Changes.Should().Contain(change => change.Category == "Cash" && change.Setting == "absoluteCashTolerance"
            && change.Before == 50m && change.After == 51m);
        pending.InForceVersion.Should().Be(1);
        pending.ChangesFromInForce.Should().Contain(change => change.Category == "Cash" && change.Setting == "absoluteCashTolerance"
            && change.Before == 1m && change.After == 51m);
        (await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(3, pending.ProposalId!, "Checked", new DateOnly(2027, 4, 1)), "checker"))
            .Current.Version.Should().Be(3, "the in-force comparison does not change the proposal id");
    }

    /// <summary>v1 = 1 from the start, v2 = 50 approved from March, 51 proposed. Today is 2026-12-07.</summary>
    private async Task<(StatementToleranceProfileStore Store, StatementTolerancePendingRevisionDto Pending)> WaitingBehindAMarchLoosening()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");
        await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 50m), "Wider", AcknowledgeLoosening: true), "maker");
        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(2, await WaitingProposal(store), "From March", new DateOnly(2027, 3, 1)), "checker");
        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(2, Rules(cash: 51m), "Wider still", AcknowledgeLoosening: true), "maker");
        return (store, proposed.Pending!);
    }

    [Fact]
    public async Task ApprovalWithoutADate_NeverBringsALaterLooseningForward()
    {
        var (store, pending) = await WaitingBehindAMarchLoosening();
        pending.DefaultEffectiveFrom.Should().Be(new DateOnly(2027, 3, 1));

        var approved = await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(3, pending.ProposalId!, "Checked"), "checker");

        approved.Current.EffectiveFrom.Should().Be(new DateOnly(2027, 3, 1));
        foreach (var period in new[] { new DateOnly(2026, 12, 31), new DateOnly(2027, 2, 28) })
            (await store.GetProfileAsync("custody-cash", period)).CashRules[0].AbsoluteCashTolerance.Should().Be(1m,
                "the approver was not told that limits before March change");
        (await store.GetProfileAsync("custody-cash", new DateOnly(2027, 3, 31))).CashRules[0].AbsoluteCashTolerance.Should().Be(51m);
    }

    [Theory]
    [InlineData("2027-02-01", "effective_date_before_current_version")]
    [InlineData("2026-11-01", "effective_date_in_past")]
    public async Task DateBeforeTheCurrentVersion_MustBeConfirmedAndNamesEveryChange(string date, string code)
    {
        var (store, pending) = await WaitingBehindAMarchLoosening();
        var from = DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var unconfirmed = () => store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(3, pending.ProposalId!, "Earlier", from), "checker");
        var refusal = (await unconfirmed.Should().ThrowAsync<StatementToleranceProfileException>()).Which;
        refusal.Code.Should().Be(code);
        refusal.Message.Should().Contain("version 1: Cash cash absoluteCashTolerance 1 to 51")
            .And.Contain("version 2: Cash cash absoluteCashTolerance 50 to 51").And.Contain("2027-03-01");
        (await store.GetProfileAsync("custody-cash", from)).Version.Should().Be(1, "a refused approval saves nothing");

        await store.ApproveAsync("custody-cash",
            new ApproveStatementToleranceRevisionRequest(3, pending.ProposalId!, "Earlier", from, AcknowledgeEarlierPeriods: true), "checker");
        (await store.GetProfileAsync("custody-cash", from)).CashRules[0].AbsoluteCashTolerance.Should().Be(51m);
        (await store.GetAuditAsync())[0].Reason.Should().Contain("confirmed to start before version 2, which applies from 2027-03-01");
    }

    [Fact]
    public async Task PendingLoosening_ListsTheChangeFromTheVersionInForceInEveryPeriod()
    {
        var (_, pending) = await WaitingBehindAMarchLoosening();

        pending.InForcePeriods!.Select(static period => (period.Version, period.From)).Should().Equal(
            (1, null), (2, new DateOnly(2027, 3, 1)));
        pending.InForcePeriods![0].Changes.Should().BeEquivalentTo(pending.ChangesFromInForce);
        pending.InForcePeriods[1].Changes.Should().BeEquivalentTo(pending.Changes);
    }

    [Fact]
    public async Task PendingLoosening_AgainstTheVersionInForce_CarriesNoSeparateComparison()
    {
        var store = Store();
        await store.CreateAsync(new CreateStatementToleranceProfileRequest("custody-cash", Rules(cash: 1m), "Start"), "maker");

        var proposed = await store.ReviseAsync("custody-cash",
            new ReviseStatementToleranceProfileRequest(1, Rules(cash: 2m), "Wider", AcknowledgeLoosening: true), "maker");

        proposed.Pending!.InForceVersion.Should().BeNull();
        proposed.Pending.ChangesFromInForce.Should().BeNull();
    }
}


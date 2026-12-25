using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Reconciliation;

public sealed class StatementRunComparisonEvidenceTests
{
    private static readonly CanonicalStatementRow Cash = new("run", 1, "external", "", 0m, 0m, 20m,
        "cash", new DateOnly(2026, 9, 1), "hash");
    private static readonly InternalReconciliationPopulations Populations = new([], [new InternalCashBalance(
        "cash-1", "external", "USD", 20m, "ledger:cash-1", new DateOnly(2026, 9, 1))], []);
    private static readonly StatementRunMatchArtifact Artifact = new("run", "run", [], [], 1);

    [Fact]
    public void Missing_mapping_proof_is_unknown_and_semantic_change_separates_comparison()
    {
        var legacy = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default);
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(legacy).Should().BeFalse();
        var first = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default, new string('a', 64));
        var changed = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default, new string('b', 64));
        first.SourceComparisonPolicyFingerprint.Should().NotBe(changed.SourceComparisonPolicyFingerprint);
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(first).Should().BeTrue();
    }

    public static TheoryData<int, bool> NamedRevisions
    {
        get
        {
            var data = new TheoryData<int, bool>();
            foreach (var revision in Enum.GetValues<StatementMatcherRevision>().Distinct())
            {
                data.Add((int)revision, false);
                data.Add((int)revision, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NamedRevisions))]
    public void A_retained_run_is_recognised_as_its_own_revision_with_or_without_security_identity(int number, bool identified)
    {
        // Resolved identifiers add a suffix to the fingerprint. Without it every such run read as v4.
        // The book states pence, because v7 and v8 are the same rules for a run that states no minor unit.
        var revision = (StatementMatcherRevision)number;
        IReadOnlyList<StatementSecurityResolution>? resolutions = identified
            ? [new("AAPL", new DateOnly(2026, 9, 1), "NotFound", null, null, [])] : null;
        var pence = Populations with { CashBalances = [.. Populations.CashBalances.Select(balance => balance with { Currency = "GBp" })] };
        var retained = StatementSecurityIdentity.Retain(StatementRunComparisonEvidence.Retain(Artifact, [Cash], pence,
            StatementToleranceProfile.Default, new string('a', 64), matcher: revision), resolutions);

        StatementRunComparisonEvidence.EarlierRevisionOf(retained, StatementToleranceProfile.Default, pence).Should().Be(revision);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void A_named_revision_keeps_the_fingerprint_it_was_retained_with(int number)
    {
        // The profile as these revisions hashed it. A field added to the profile later must not change them.
        var profile = StatementToleranceProfile.Default;
        var retained = new
        {
            MatcherRevision = $"statement-run-matcher-v{number}",
            Tolerance = new { profile.ProfileId, profile.Version, profile.CashRules, profile.PositionRules, profile.TransactionRules }
        };

        StatementRunComparisonEvidence.PolicyFingerprint(profile, null, matcher: (StatementMatcherRevision)number)
            .Should().Be(Meridian.Contracts.Integrity.Sha256Digest.ComputeUtf8(System.Text.Json.JsonSerializer.Serialize(retained)));
    }

    [Theory]
    [InlineData(nameof(StatementMatcherRevision.V5), true)]
    [InlineData(nameof(StatementMatcherRevision.V5), false)]
    [InlineData(nameof(StatementMatcherRevision.V4), true)]
    [InlineData(nameof(StatementMatcherRevision.V4), false)]
    public void A_run_that_resolved_securities_is_recognised_under_the_revision_that_retained_it(
        string revision, bool usedSecurityMaster)
    {
        var matcher = Enum.Parse<StatementMatcherRevision>(revision);
        StatementSecurityResolution[]? resolutions = usedSecurityMaster ? [] : null;
        var retained = StatementSecurityIdentity.Retain(StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations,
            StatementToleranceProfile.Default, new string('a', 64), matcher: matcher), resolutions);

        StatementRunComparisonEvidence.EarlierRevisionOf(retained, StatementToleranceProfile.Default, Populations)
            .Should().Be(matcher);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(6, false)]
    [InlineData(7, true)]
    [InlineData(7, false)]
    public void A_pence_run_retained_under_earlier_rules_is_recognised_with_or_without_the_security_master(int number, bool usedSecurityMaster)
    {
        var pence = Populations with { CashBalances = [.. Populations.CashBalances.Select(balance => balance with { Currency = "GBp" })] };
        StatementSecurityResolution[]? resolutions = usedSecurityMaster ? [] : null;
        StatementRunMatchArtifact RetainedUnder(StatementMatcherRevision matcher) => StatementSecurityIdentity.Retain(
            StatementRunComparisonEvidence.Retain(Artifact, [Cash], pence, StatementToleranceProfile.Default, new string('a', 64),
                matcher: matcher), resolutions);
        var earlier = RetainedUnder((StatementMatcherRevision)number);

        earlier.SourceComparisonPolicyFingerprint.Should().NotBe(RetainedUnder(StatementMatcherRevision.Current).SourceComparisonPolicyFingerprint);
        StatementRunComparisonEvidence.EarlierRevisionOf(earlier, StatementToleranceProfile.Default, pence)
            .Should().Be((StatementMatcherRevision)number);
    }

    [Fact]
    public void Missing_or_failed_internal_population_cannot_establish_clearing_even_when_no_breaks_are_returned()
    {
        var unavailable = StatementRunComparisonEvidence.Retain(Artifact, [Cash],
            InternalReconciliationPopulations.Empty, StatementToleranceProfile.Default);
        unavailable.SourceComparisonComplete.Should().BeFalse();
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(unavailable).Should().BeFalse();
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(Artifact).Should().BeFalse("legacy artifacts lack completeness proof");
        var available = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default, new string('a', 64));
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(available).Should().BeTrue();
        var unavailableBreak = new ReconciliationBreakRecord("break", "run", "run", "run:1", "TX_UNMATCHED", "transaction",
            1m, 0m, true, DateTimeOffset.UtcNow, "Open")
        { Classification = ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable };
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(available with { Breaks = [unavailableBreak] }).Should().BeFalse();
    }

    [Fact]
    public void Tolerance_version_or_rule_change_creates_different_comparison_scope_from_retained_executed_policy()
    {
        var first = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default, new string('a', 64));
        var wider = StatementToleranceProfile.Default with
        {
            Version = 2,
            CashRules = [new CashToleranceRule("wider-rule", 1000m, null, TimeSpan.Zero)]
        };
        var second = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, wider);
        first.SourceComparisonPolicyFingerprint.Should().NotBe(second.SourceComparisonPolicyFingerprint);
        var import = new CanonicalStatementImport("run", "custodian", new DateOnly(2026, 9, 1),
            DateTimeOffset.UtcNow, "source", "hash", 1, 1)
        { ToleranceProfileId = StatementToleranceProfile.DefaultProfileId };
        StatementReconciliationIntakeAuthority.ComparisonSourceIdentity(import, first, "custodian").Should().NotBe(
            StatementReconciliationIntakeAuthority.ComparisonSourceIdentity(import, second, "custodian"));
        StatementReconciliationIntakeAuthority.CanCompareSourceRun(first with { SourceComparisonPolicyFingerprint = null }).Should().BeFalse();
    }

    [Fact]
    public void Narrower_or_empty_source_population_cannot_be_compared_to_a_broader_population()
    {
        var cashOnly = StatementRunComparisonEvidence.Retain(Artifact, [Cash], Populations, StatementToleranceProfile.Default, new string('a', 64));
        var includesTransactions = StatementRunComparisonEvidence.Retain(Artifact,
            [Cash, Cash with { ActivityType = "trade", ExternalTransactionId = "trade-1" }], Populations, StatementToleranceProfile.Default, new string('a', 64));
        includesTransactions.SourceComparisonComplete.Should().BeFalse();
        includesTransactions.SourceComparisonPopulationKinds.Should().NotBeEquivalentTo(cashOnly.SourceComparisonPopulationKinds);
        StatementRunComparisonEvidence.Retain(Artifact, [], Populations,
            StatementToleranceProfile.Default).SourceComparisonComplete.Should().BeFalse();
    }
}

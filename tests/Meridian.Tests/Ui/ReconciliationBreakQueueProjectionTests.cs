using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class ReconciliationBreakQueueProjectionTests
{
    [Fact]
    public void ProjectStatement_UsesImportAndAccountingAuthorityInCaseIdentity()
    {
        var source = Break("statement-run-a");
        var firstScope = new StatementAccountingScope(
            "fund-alpha",
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            new DateOnly(2026, 6, 30));
        var secondScope = firstScope with
        {
            LedgerBookId = Guid.Parse("33333333-3333-3333-3333-333333333333")
        };

        var first = ReconciliationBreakQueueProjection.ProjectStatement(
            source,
            firstScope,
            "fund-account-alpha");
        var secondBook = ReconciliationBreakQueueProjection.ProjectStatement(
            source,
            secondScope,
            "fund-account-alpha");
        var secondImport = ReconciliationBreakQueueProjection.ProjectStatement(
            Break("statement-run-b"),
            firstScope,
            "fund-account-alpha");

        first.BreakId.Should().NotBe(secondBook.BreakId);
        first.BreakId.Should().NotBe(secondImport.BreakId);
        first.SourceFingerprint.Should().Be(secondBook.SourceFingerprint);
        first.SourceImportId.Should().Be("statement-run-a");
        secondImport.SourceImportId.Should().Be("statement-run-b");
    }

    [Fact]
    public void ProjectStatement_UnscopedIdentityCanBeDeterministicallyPromotedToExactScope()
    {
        var source = Break("statement-run-a");
        var scope = new StatementAccountingScope(
            "fund-alpha",
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            new DateOnly(2026, 6, 30));

        var unscoped = ReconciliationBreakQueueProjection.ProjectStatement(source);
        var scoped = ReconciliationBreakQueueProjection.ProjectStatement(source, scope);

        unscoped.BreakId.Should().NotBe(scoped.BreakId);
        unscoped.SourceFingerprint.Should().Be(scoped.SourceFingerprint);
        ReconciliationBreakQueueProjection.ProjectStatement(source).BreakId
            .Should().Be(unscoped.BreakId);
        ReconciliationBreakQueueProjection.ProjectStatement(source, scope).BreakId
            .Should().Be(scoped.BreakId);
    }

    [Fact]
    public void ProjectStatement_InformationalTransactionBreak_DoesNotBlockCloseOutputs()
    {
        var scope = new StatementAccountingScope(
            "fund-alpha",
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            new DateOnly(2026, 6, 30));
        var source = Break("statement-run-a") with
        {
            BreakType = StatementBreakType.TransactionAmountMismatch,
            Severity = StatementValidationSeverity.Info,
            Classification = ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable
        };

        var item = ReconciliationBreakQueueProjection.ProjectStatement(source, scope, "fund-account-alpha");

        // Transaction matching ran against an empty internal population: the break stays visible
        // and honest, but must not gate close outputs or carry a close-gating severity.
        item.BlockedOutputs.Should().BeEmpty();
        item.Severity.Should().Be(ReconciliationBreakSeverity.Info);
        item.Status.Should().Be(ReconciliationBreakQueueStatus.Open);
        item.LifecycleRationale.Should().Contain(
            ReconciliationBreakClassifications.InternalTransactionPopulationUnavailable);
    }

    [Fact]
    public void ProjectStatement_UnclassifiedBreak_KeepsCloseBlockingAuthority()
    {
        var scope = new StatementAccountingScope(
            "fund-alpha",
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            new DateOnly(2026, 6, 30));

        var item = ReconciliationBreakQueueProjection.ProjectStatement(
            Break("statement-run-a"),
            scope,
            "fund-account-alpha");

        item.BlockedOutputs.Should().BeEquivalentTo(["FinalReport", "PeriodClose", "ClientDelivery"]);
        item.Severity.Should().NotBe(ReconciliationBreakSeverity.Info);
        item.LifecycleRationale.Should().BeNull();
    }

    [Fact]
    public void Ledger_only_break_uses_verified_run_id_and_exposes_the_legacy_queue_key()
    {
        var accounting = new StatementAccountingScope("fund", Guid.NewGuid(), Guid.NewGuid(), new(2026, 6, 30));
        var access = new ReconciliationBreakQueueScope("tenant", "company");
        var source = Break("run-1") with { StatementReference = "internal:journal:entry-1" };
        var projected = ReconciliationBreakQueueProjection.ProjectStatement(source, accounting, "account", access);
        projected.SourceImportId.Should().Be("run-1");
        var legacy = ReconciliationBreakQueueProjection.ProjectStatement(
            source with { InternalReference = "internal" }, accounting, "account", access);
        ReconciliationBreakQueueProjection.LegacyStatementCaseId(projected, access, accounting).Should().Be(legacy.BreakId);
    }

    private static StatementBreakDto Break(string importId)
        => new(
            BreakId: "cash-usd",
            BreakType: StatementBreakType.CashBalanceMismatch,
            Severity: StatementValidationSeverity.Error,
            MatchTier: StatementMatchTier.Unmatched,
            Description: "USD cash differs from the retained book.",
            Currency: "USD",
            StatementAmount: 125_000m,
            BookAmount: 124_900m,
            Delta: 100m,
            Tolerance: 1m,
            Status: "Open",
            Owner: null,
            RecommendedAction: "Review",
            EvidenceLink: $"/evidence/{importId}/cash-usd",
            StatementReference: $"{importId}:cash-usd",
            InternalReference: importId,
            CreatedAtUtc: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
            LastObservedAtUtc: new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
}

using System.Collections.Immutable;
using FluentAssertions;
using Meridian.Storage.Reporting;

namespace Meridian.Tests.Storage.Reporting;

/// <summary>
/// Pins the one verification of v1 retained reconciliation receipts that the PostgreSQL and
/// file-backed stores share. The reconciliation hash below is a frozen vector: it was produced by
/// the v1 canonical form and must keep verifying, because retained receipts cannot be rewritten.
/// </summary>
public sealed class LegacyReportingReconciliationEvidenceValidationTests
{
    private const string SourceHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CompletionHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string FrozenReconciliationHash = "b6335ca8afce3591ed83706113d84fb0f74120a53f97dc6bc9f61ab03fb77dbc";
    private const string FrozenReconciliationCheckpointId = "report-reconciliation-b6335ca8afce3591ed83706113d84fb0";

    [Fact]
    public void Validate_AcceptsTheFrozenV1Receipt()
    {
        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(FrozenReceipt());

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_IgnoresEvidenceOrder()
    {
        var receipt = FrozenReceipt();
        var reversed = receipt with { EvidenceIds = [.. receipt.EvidenceIds.Reverse()] };

        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(reversed);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_RejectsAChangedFinancialFact()
    {
        var cases = new[]
        {
            FrozenReceipt() with { HasOpenBreaks = true },
            FrozenReceipt() with { AsOfDate = new DateOnly(2026, 7, 31) },
            FrozenReceipt() with { FundId = "fund-v2" },
            FrozenReceipt() with { AccountingBasis = "Tax" },
            FrozenReceipt() with { SourceCheckpointHash = CompletionHash },
            FrozenReceipt() with { ReconciledAtUtc = new DateTimeOffset(2026, 7, 15, 12, 0, 1, TimeSpan.Zero) },
        };

        foreach (var tampered in cases)
        {
            var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(tampered);

            act.Should().Throw<ArgumentException>().WithParameterName("receipt");
        }
    }

    [Fact]
    public void Validate_RejectsAddedRemovedOrDuplicatedEvidence()
    {
        var receipt = FrozenReceipt();
        var cases = new[]
        {
            receipt with { EvidenceIds = receipt.EvidenceIds.Add("source-evidence:v2") },
            receipt with { EvidenceIds = receipt.EvidenceIds.Remove("source-evidence:v1") },
            receipt with { EvidenceIds = receipt.EvidenceIds.Add("source-evidence:v1") },
            receipt with { EvidenceIds = [] },
            receipt with { EvidenceIds = default },
        };

        foreach (var tampered in cases)
        {
            var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(tampered);

            act.Should().Throw<ArgumentException>().WithParameterName("receipt");
        }
    }

    // The offset is part of the hashed timestamp text, so this is rejected by the hash comparison
    // as well as by the explicit UTC rule.
    [Fact]
    public void Validate_RejectsANonUtcTimestamp()
    {
        var shifted = FrozenReceipt() with
        {
            ReconciledAtUtc = new DateTimeOffset(2026, 7, 15, 14, 0, 0, TimeSpan.FromHours(2)),
        };

        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(shifted);

        act.Should().Throw<ArgumentException>().WithParameterName("receipt");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" tenant-v1")]
    [InlineData("tenant-v1 ")]
    public void Validate_RejectsMissingOrUntrimmedIdentifiers(string tenantId)
    {
        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(
            FrozenReceipt() with { TenantId = tenantId });

        act.Should().Throw<ArgumentException>()
            .WithMessage("*must be present and trimmed*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("aaaa")]
    public void Validate_RejectsHashesThatAreNotLowercaseSha256(string hash)
    {
        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(
            FrozenReceipt() with { SourceCheckpointHash = hash });

        act.Should().Throw<ArgumentException>()
            .WithMessage("*lowercase SHA-256*");
    }

    [Fact]
    public void Validate_RejectsAReceiptWithoutCompletionEvidence()
    {
        var act = () => LegacyReportingReconciliationEvidenceValidation.Validate(
            FrozenReceipt() with { CompletionCheckpointId = null });

        act.Should().Throw<ArgumentException>().WithParameterName("CompletionCheckpointId");
    }

    private static LegacyReportingReconciliationEvidenceReceipt FrozenReceipt() => new(
        TenantId: "tenant-v1",
        OrganizationId: "organization-v1",
        CompanyId: "company-v1",
        FundId: "fund-v1",
        LedgerBookId: "2f0a909f-0d18-4b0a-8070-a239451de115",
        AccountingPeriodId: "period-v1",
        AccountingBasis: "Gaap",
        AsOfDate: new DateOnly(2026, 6, 30),
        SourceCheckpointId: "source-v1",
        SourceCheckpointHash: SourceHash,
        ReconciliationCheckpointId: FrozenReconciliationCheckpointId,
        ReconciliationCheckpointHash: FrozenReconciliationHash,
        ReconciledAtUtc: new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero),
        HasOpenBreaks: false,
        EvidenceIds: ImmutableArray.Create(
            "source-evidence:v1",
            $"reconciliation-completion:completion-v1:{CompletionHash}",
            $"reconciliation-checkpoint:{FrozenReconciliationCheckpointId}:{FrozenReconciliationHash}"),
        CompletionCheckpointId: "completion-v1",
        CompletionCheckpointHash: CompletionHash);
}

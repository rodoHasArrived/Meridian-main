using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    internal sealed record CorrectionEvidence(ReportingOutputManifest Before, ReportingOutputManifest After,
        FinancialCorrectionSimulationDto Preview, ReportingFinancialCorrectionProofSource Proofs,
        IReportingRunStore Runs, Guid[] Adjustments);

    internal static async Task<CorrectionEvidence> CreateCorrectionEvidenceAsync(string scenario = "correct")
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var sourceId = "source-" + Guid.NewGuid().ToString("N");
        var targetId = "replacement-" + Guid.NewGuid().ToString("N");
        var income = Activity(fixture, 3, 80m, LedgerAccounts.DividendIncome);
        var other = Activity(fixture, 4, 80m, LedgerAccounts.DividendIncome);
        var before = Final(ControlManifest(fixture, sourceId, [fixture.Opening, income, other]));
        var parent = scenario is "other-journal" or "combined-other" ? other : income;
        var created = DateTimeOffset.UtcNow;
        LedgerJournalEntryRecord Adjustment(LedgerJournalEntryRecord record, long sequence) => record with
        {
            GlobalSequence = sequence,
            CreatedAt = created,
            SourceJournalEntryId = parent.Entry.JournalEntryId,
            PostingKind = LedgerPostingKindDto.Adjustment,
            AdjustmentApproval = scenario == "missing-approval" ? null : new("approved-" + sequence,
                LedgerAdjustmentApprovalStatusDto.Approved, "checker", created.AddMinutes(-1), "governed-correction")
        };
        var reversal = Adjustment(parent with
        {
            Entry = LedgerJournalReversal.Reverse(parent.Entry, Guid.NewGuid(), parent.Entry.Timestamp)
        }, 5);
        var rebook = Adjustment(Activity(fixture, 6, scenario == "wrong-amount" ? 64.999m : 65m,
            scenario == "wrong-account" ? LedgerAccounts.CashInterestIncome : LedgerAccounts.DividendIncome), 6);
        var journals = new List<LedgerJournalEntryRecord> { fixture.Opening, income, other };
        if (scenario == "removed-original")
            journals.Remove(income);
        if (scenario == "removed-unrelated")
            journals.Remove(other);
        if (scenario.StartsWith("combined", StringComparison.Ordinal))
        {
            var target = rebook.Entry;
            var lines = reversal.Entry.Lines.Concat(target.Lines).ToList();
            if (scenario == "combined-partial")
                lines = [.. target.Lines];
            if (scenario == "combined-extra")
                lines.AddRange(target.Lines);
            if (scenario == "combined-net")
                lines = [.. LedgerJournalReversal.Reverse(Activity(fixture, 6, 15m, LedgerAccounts.DividendIncome).Entry,
                    Guid.NewGuid(), target.Timestamp).Lines];
            var combined = lines.Select(l => new LedgerEntry(Guid.NewGuid(), target.JournalEntryId, target.Timestamp,
                l.Account, l.Debit, l.Credit, "Rebook", l.Dimensions, l.Currency)
            { ChartAccount = l.ChartAccount }).ToArray();
            journals.Add(rebook with
            {
                Entry = LedgerCashFlowAttribution.WithGroups(
                    new(target.JournalEntryId, target.Timestamp, "Rebook", combined, target.Metadata),
                    combined.Select((_, index) => index < reversal.Entry.Lines.Count ? "Inverse" : "Replacement").ToArray()),
                AdjustmentApproval = new("approval", LedgerAdjustmentApprovalStatusDto.Approved, "checker", created.AddMinutes(-1),
                    "governed-rebook", GovernanceCaseId: scenario == "combined-wrong-approval"
                        ? $"journal-correction:{other.Entry.JournalEntryId:D}" : $"journal-correction:{parent.Entry.JournalEntryId:D}")
            });
        }
        else if (scenario != "recertification")
        {
            journals.Add(reversal);
            if (scenario is not ("partial" or "reverse-only"))
                journals.Add(rebook);
        }
        if (scenario is "masked" or "opposite" or "independent")
            journals.Add(Activity(fixture, 7, scenario == "opposite" ? 16m : 15m,
                scenario == "independent" ? LedgerAccounts.CashInterestIncome : LedgerAccounts.DividendIncome));
        if (scenario == "extra")
            journals.Add(Adjustment(Activity(fixture, 7, 1m, LedgerAccounts.DividendIncome), 7));
        if (scenario == "undone")
            journals.Add(Adjustment(rebook with
            {
                Entry = LedgerJournalReversal.Reverse(rebook.Entry, Guid.NewGuid(), rebook.Entry.Timestamp)
            }, 7) with
            { SourceJournalEntryId = rebook.Entry.JournalEntryId });
        var after = Final(ControlManifest(fixture, targetId, [.. journals]));

        var reverse = scenario == "reverse-only";
        var request = new FinancialCorrectionRequestDto(sourceId, income.Entry.JournalEntryId, reverse ? "Reverse" : "ReplaceAmount",
            reverse ? null : 65m, "Dividend correction");
        var authority = new FinancialCorrectionAuthorityDto(before.AuthoritativeSource!.CheckpointHash, 1, "HardClosed");
        var result = FinancialCorrectionSimulator.Project(before, request, authority);
        var preview = new FinancialCorrectionSimulationDto("", FinancialCorrectionSimulator.MethodVersion, created, "preparer",
            request, "USD", before.OperationalScope!.PeriodId, before.CertifiedSnapshot!.SnapshotHash, new string('a', 64),
            authority, "Current", result);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new RetainedFinancialCorrection(preview.MethodVersion, before, preview),
            ReportingIncomeComparisonJsonContext.Default.RetainedFinancialCorrection);
        var id = Sha256Digest.Compute(bytes);
        if (scenario == "corrupt-preview")
            bytes[^1] ^= 1;
        var artifacts = Substitute.For<IReportingArtifactStore>();
        artifacts.ReadAsync(Arg.Is<ReportingArtifactIdentity>(i => i.ContentHashSha256 == id && i.TenantId == before.OperationalScope.TenantId),
            Arg.Any<CancellationToken>()).Returns(new ReportingArtifactReadResult(new(before.OperationalScope.TenantId, id), bytes.Length, created, bytes));
        var runs = Substitute.For<IReportingRunStore>();
        runs.GetManifest(before.OperationalScope.TenantId, sourceId).Returns(before);
        runs.GetManifest(before.OperationalScope.TenantId, targetId).Returns(after);
        return new(before, after, preview with { SimulationId = id }, new(runs, artifacts), runs,
            journals.Where(j => j.PostingKind == LedgerPostingKindDto.Adjustment).Select(j => j.Entry.JournalEntryId).ToArray());
    }

    private static ReportingOutputManifest Final(ReportingOutputManifest manifest)
    {
        var parameters = manifest.ResolvedParameters! with { Finality = ReportingFinalityDto.Final, IncludeEvidenceAppendix = true };
        var final = manifest with
        {
            Status = ReportingRunStatus.Approved,
            ReportWriterGrids = [],
            RenderedReportWriterGrids = [],
            ReportWriterGridDiffs = [],
            CertifiedDatasetRows = manifest.CertifiedDatasetRows.IsDefault ? [] : manifest.CertifiedDatasetRows,
            ResolvedParameters = parameters,
            Readiness = manifest.Readiness! with { ResolvedParameters = parameters, CanGenerateFinal = true },
            CertifiedSnapshot = manifest.CertifiedSnapshot! with
            {
                SnapshotId = "snapshot-" + manifest.RunId,
                ParametersCanonicalJson = ReportingCanonicalParameterSerializer.Serialize(parameters),
                ParametersHash = ReportingCanonicalParameterSerializer.ComputeHash(parameters)
            }
        };
        return final with
        {
            CertifiedSnapshot = final.CertifiedSnapshot with { SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(final) }
        };
    }

    [Theory]
    [InlineData("correct", true)]
    [InlineData("combined", true)]
    [InlineData("combined-other", false)]
    [InlineData("combined-wrong-approval", false)]
    [InlineData("masked", false)]
    [InlineData("opposite", false)]
    [InlineData("independent", true)]
    [InlineData("combined-partial", false)]
    [InlineData("combined-extra", false)]
    [InlineData("combined-net", false)]
    [InlineData("removed-unrelated", false)]
    [InlineData("reverse-only", true)]
    [InlineData("recertification", false)]
    [InlineData("other-journal", false)]
    [InlineData("wrong-amount", false)]
    [InlineData("wrong-account", false)]
    [InlineData("removed-original", false)]
    [InlineData("missing-approval", false)]
    [InlineData("partial", false)]
    [InlineData("extra", false)]
    [InlineData("undone", false)]
    [InlineData("corrupt-preview", false)]
    public async Task RestatementProof_ReplaysSpecificJournalAndReleasedEffect(string scenario, bool valid)
    {
        var evidence = await CreateCorrectionEvidenceAsync(scenario);
        var original = Published(evidence.Before) with { Revision = 1, RestatementOfRunId = null };
        var replacement = Published(evidence.After) with { RestatementOfRunId = original.RunId };
        var simulation = evidence.Preview;
        var impact = new FinancialImpactRevisionDto("impact", 3, null, "", original.Scope, original.SeriesId,
            new(original.RunId, original.Revision, original.Snapshot.SnapshotHash, original.Release!.ManifestHash,
                original.Release.Artifacts), "case", simulation.Proposal.JournalEntryId, simulation.SimulationId, original.RunId,
            simulation.PreparedBy, "owner", "Correct", "Remediation", "Remediate", "maker", DateTimeOffset.UtcNow, "review", simulation.SimulationId);
        var verify = () => evidence.Proofs.VerifyAsync(impact, original, original, replacement, default).AsTask();
        if (!valid)
        {
            await verify.Should().ThrowAsync<ReportingGovernanceException>();
            return;
        }
        var proof = await verify();
        proof.PostedJournalIds.Should().BeEquivalentTo(evidence.Adjustments);
        proof.EffectHash.Should().HaveLength(64);
        (await verify()).ComputeHash().Should().Be(proof.ComputeHash());
    }
}

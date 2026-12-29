using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Recorded, effective-dated revision histories for builder arrangements. Every expected amount is
/// worked by hand from the synthetic terms: a USD 100,000 bullet, 30/360, annual coupons, so each
/// full coupon is principal × rate exactly. Nothing here is taken from the implementation under test.
/// </summary>
public sealed class FinancialArrangementRevisionTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Y4 = new(2030, 1, 1);
    private static readonly DateOnly OriginalRecorded = new(2025, 12, 15);

    private static FinancialArrangementDefinition Bullet(decimal ratePercent = 5m) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic three-year bullet", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: ratePercent);

    private static readonly ArrangementRecordedAmendment Repricing =
        new("rev-1", new DateOnly(2026, 11, 30), new ArrangementAmendment(Y1, "Synthetic repricing", NewRate: 6m));

    private static readonly ArrangementRecordedAmendment Extension =
        new("rev-2", new DateOnly(2027, 12, 1), new ArrangementAmendment(Y2, "Synthetic one-year extension", NewMaturityDate: Y4));

    private static FinancialArrangementRevisionHistory Reconstruct(DateOnly? asRecordedOn = null, params ArrangementRecordedAmendment[] amendments)
        => FinancialArrangementRevisions.Reconstruct(new(Bullet(), OriginalRecorded, amendments, asRecordedOn));

    private static decimal[] Interest(FinancialArrangementPreview p)
        => p.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.Interest).Select(l => l.Amount).ToArray();

    [Theory]
    [InlineData("2026-11-29", 0, 115000, 0)]
    [InlineData("2026-11-30", 1, 117000, 2000)]
    public async Task ReplayStudy_RecordedRepricingUsesOnlySelectedTermsForFunding(string recordingDate, int selected, int total, int gap)
    {
        var history = new FinancialArrangementRevisionHistoryRequest(
            Bullet() with { Perspective = ArrangementPerspective.Borrower }, OriginalRecorded, [Repricing, Repricing],
            DateOnly.ParseExact(recordingDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        var request = new ArrangementStudyRequest(history, Funding: [new("USD", Start, "115000")]);
        var path = Path.GetTempFileName();
        try
        {
            var package = FinancialArrangementEvidence.ExportStudy(request);
            await File.WriteAllTextAsync(path, package);
            var replay = FinancialArrangementEvidence.ReplayStudy(await File.ReadAllTextAsync(path));
            replay.Should().Be(package);
            var content = Study(replay);
            content.History!.Revisions.Should().HaveCount(2);
            content.History.Revisions[0].Totals.TotalPayments.Should().Be(115000);
            content.History.RevisionInForce.Should().Be(selected);
            content.History.TermsInForce!.Totals!.TotalPayments.Should().Be(total);
            content.Coverage!.Currencies.Single().AdditionalOpeningCash.Should().Be(gap);
            content.Coverage.Ladder.Sources.Single().DefinitionHash.Should().Be(content.History.TermsInForce.DefinitionHash);
            content.IsPostable.Should().BeFalse();
            content.GrantsTransactionAuthority.Should().BeFalse();
            var changed = package.Replace("115000\"", "115001\"", StringComparison.Ordinal);
            Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ReplayStudy(changed));
            Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ReplayStudy(package.Replace(
                "\"isPostable\":false", "\"isPostable\":true", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReplayStudy_HistoryWithoutFundingRetainsOriginalAndExtensionAndRejectsConflictingInputs()
    {
        var request = new ArrangementStudyRequest(new(Bullet(), OriginalRecorded, [Repricing, Extension]));
        var saved = FinancialArrangementEvidence.ExportStudy(request);
        var replay = Study(FinancialArrangementEvidence.ReplayStudy(saved));
        replay.Coverage.Should().BeNull();
        replay.History!.Revisions.Select(r => r.Definition.MaturityDate).Should().Equal(Y3, Y3, Y4);
        var conflict = request with { Ladder = new([Bullet()], Start) };
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ExportStudy(conflict));
        Assert.Throws<OperationCanceledException>(() => FinancialArrangementEvidence.ReplayStudy(saved, new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => FinancialArrangementEvidence.ReplayStudy(saved.Replace(
            "\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal)));
    }

    private static ArrangementStudyContent Study(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<ArrangementStudyPacket>(json, new System.Text.Json.JsonSerializerOptions(
            System.Text.Json.JsonSerializerDefaults.Web)
        { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!.Content;

    [Fact]
    public void A_recorded_repricing_keeps_the_original_and_applies_only_from_its_effective_date()
    {
        // Original 5%: 5,000 a year for three years plus 100,000 = 115,000.
        // Repriced to 6% from 2027-01-01: 5,000, 6,000, 6,000 plus 100,000 = 117,000.
        var history = Reconstruct(null, Repricing);

        history.IsComplete.Should().BeTrue();
        history.Revisions.Should().HaveCount(2);
        var original = history.Revisions[0];
        original.RevisionId.Should().Be("original");
        original.Definition.Should().Be(Bullet());
        original.Definition.RateRevisions.Should().BeNull();
        original.DefinitionHash.Should().Be(FinancialArrangementBuilder.Hash(Bullet()));
        original.Totals.Interest.Should().Be(15_000m);
        original.Totals.TotalPayments.Should().Be(115_000m);

        var repriced = history.Revisions[1];
        repriced.RevisionNumber.Should().Be(1);
        repriced.EffectiveDate.Should().Be(Y1);
        repriced.RecordedOn.Should().Be(new DateOnly(2026, 11, 30));
        repriced.Totals.Interest.Should().Be(17_000m);
        repriced.Totals.Principal.Should().Be(100_000m);
        repriced.Totals.TotalPayments.Should().Be(117_000m);
        repriced.ChangesFromPrior.Select(d => (d.Date, d.Component, d.Original, d.Amended)).Should().Equal(
            (Y2, ArrangementCashFlowComponent.Interest, 5_000m, 6_000m),
            (Y3, ArrangementCashFlowComponent.Interest, 5_000m, 6_000m));
        repriced.EffectiveBeforeRecorded.Should().BeFalse();

        history.RevisionInForce.Should().Be(1);
        Interest(history.TermsInForce!).Should().Equal(5_000m, 6_000m, 6_000m);
    }

    [Fact]
    public void Terms_as_recorded_before_the_amendment_show_the_previous_revision_throughout()
    {
        var before = Reconstruct(new DateOnly(2026, 6, 30), Repricing);
        before.RevisionInForce.Should().Be(0);
        Interest(before.TermsInForce!).Should().Equal(5_000m, 5_000m, 5_000m);
        before.TermsInForce!.Totals!.TotalPayments.Should().Be(115_000m);
        before.GoverningRevisions.Should().OnlyContain(g => g.RevisionId == "original");
        // The later revision remains listed: reconstruction hides it from the view, not from the record.
        before.Revisions.Should().HaveCount(2);

        var onRecording = Reconstruct(new DateOnly(2026, 11, 30), Repricing);
        onRecording.RevisionInForce.Should().Be(1);
        onRecording.TermsInForce!.Totals!.TotalPayments.Should().Be(117_000m);
    }

    [Fact]
    public void Each_cash_line_names_the_revision_that_last_set_it()
    {
        // rev-2 extends the 6% bullet by a year from 2028-01-01: the 2029 principal moves to 2030 and a
        // fourth 6% coupon of 6,000 is added. Totals: 5,000 + 6,000 × 3 + 100,000 = 123,000.
        var history = Reconstruct(null, Repricing, Extension);

        history.IsComplete.Should().BeTrue();
        var extended = history.Revisions[2];
        extended.Totals.TotalPayments.Should().Be(123_000m);
        extended.ChangesFromPrior.Select(d => (d.Date, d.Component, d.Original, d.Amended)).Should().Equal(
            (Y3, ArrangementCashFlowComponent.Principal, 100_000m, 0m),
            (Y4, ArrangementCashFlowComponent.Interest, 0m, 6_000m),
            (Y4, ArrangementCashFlowComponent.Principal, 0m, 100_000m));

        history.GoverningRevisions.Select(g => (g.Date, g.Component, g.Amount, g.RevisionId)).Should().Equal(
            (Y1, ArrangementCashFlowComponent.Interest, 5_000m, "original"),
            (Y2, ArrangementCashFlowComponent.Interest, 6_000m, "rev-1"),
            (Y3, ArrangementCashFlowComponent.Interest, 6_000m, "rev-1"),
            (Y4, ArrangementCashFlowComponent.Interest, 6_000m, "rev-2"),
            (Y4, ArrangementCashFlowComponent.Principal, 100_000m, "rev-2"));

        // Between the two recordings only the repricing is visible, and the original maturity stands.
        var between = Reconstruct(new DateOnly(2027, 6, 30), Repricing, Extension);
        between.RevisionInForce.Should().Be(1);
        between.TermsInForce!.Definition.MaturityDate.Should().Be(Y3);
    }

    [Fact]
    public void An_amendment_recorded_after_a_payment_date_cannot_restate_that_payment()
    {
        // Repricing effective 2027-01-01 recorded on 2028-02-01 would raise the 2028-01-01 coupon,
        // which was already due when the change was recorded.
        var late = Repricing with { RecordedOn = new DateOnly(2028, 2, 1) };
        var history = Reconstruct(null, late);

        history.IsComplete.Should().BeFalse();
        history.TermsInForce.Should().BeNull();
        history.Diagnostics.Should().Contain(d => d.Code == "AmendmentRestatesRecordedCash" && d.Message.Contains("2028-01-01"));
        history.Revisions.Should().ContainSingle(r => r.RevisionId == "original");
    }

    [Fact]
    public void A_backdated_amendment_that_changes_no_cash_already_due_is_accepted_with_a_warning()
    {
        // Effective 2027-01-01, recorded 2027-06-30: the first changed coupon is due 2028-01-01.
        var backdated = Repricing with { RecordedOn = new DateOnly(2027, 6, 30) };
        var history = Reconstruct(null, backdated);

        history.IsComplete.Should().BeTrue();
        history.Revisions[1].EffectiveBeforeRecorded.Should().BeTrue();
        history.Diagnostics.Should().ContainSingle(d => d.Code == "EffectiveBeforeRecorded" && d.Severity == ArrangementDiagnosticSeverity.Warning);
        history.AccountingImpact.Should().StartWith("NotDetermined");
    }

    [Fact]
    public void Resubmitting_a_revision_is_applied_once_and_a_reused_identifier_is_refused()
    {
        var duplicated = Reconstruct(null, Repricing, Repricing);
        duplicated.IsComplete.Should().BeTrue();
        duplicated.Revisions.Should().HaveCount(2);
        duplicated.TermsInForce!.Totals!.TotalPayments.Should().Be(117_000m);
        duplicated.Diagnostics.Should().ContainSingle(d => d.Code == "DuplicateRevisionIgnored");

        var conflicting = Reconstruct(null, Repricing, Repricing with { Amendment = Repricing.Amendment with { NewRate = 7m } });
        conflicting.IsComplete.Should().BeFalse();
        conflicting.Diagnostics.Should().Contain(d => d.Code == "RevisionIdConflict");

        Reconstruct(null, Repricing with { RevisionId = "original" })
            .Diagnostics.Should().Contain(d => d.Code == "RevisionIdConflict");
    }

    [Fact]
    public void Recording_order_and_the_original_recording_date_are_enforced()
    {
        var earlier = Extension with { RecordedOn = new DateOnly(2026, 1, 15) };
        Reconstruct(null, Repricing, earlier).Diagnostics.Should().Contain(d => d.Code == "RevisionsOutOfRecordingOrder");

        Reconstruct(null, Repricing with { RecordedOn = new DateOnly(2025, 1, 1) })
            .Diagnostics.Should().Contain(d => d.Code == "RevisionsOutOfRecordingOrder");

        var unknown = Reconstruct(new DateOnly(2025, 6, 30), Repricing);
        unknown.TermsInForce.Should().BeNull();
        unknown.Diagnostics.Should().Contain(d => d.Code == "NotRecordedYet");
    }

    [Fact]
    public void An_unsupported_amendment_stops_the_history_with_the_reason_attributed_to_that_revision()
    {
        var amortizing = Bullet() with
        {
            TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan,
            Repayment = new(ArrangementRepaymentKind.EqualPrincipal)
        };
        var history = FinancialArrangementRevisions.Reconstruct(new(amortizing, OriginalRecorded, [Extension]));

        history.IsComplete.Should().BeFalse();
        history.Diagnostics.Should().Contain(d => d.Code == "RevisionRefused" && d.Field == "amendments[0]");
        history.Diagnostics.Should().Contain(d => d.Code == "MaturityAmendmentRequiresBullet" && d.Field.StartsWith("amendments[0]."));
    }

    [Fact]
    public void Reconstruction_is_hypothetical_and_never_changes_the_supplied_definitions()
    {
        var original = Bullet();
        var amendments = new[] { Repricing, Extension };
        var history = FinancialArrangementRevisions.Reconstruct(new(original, OriginalRecorded, amendments));

        history.IsHypothetical.Should().BeTrue();
        history.IsApplied.Should().BeFalse();
        history.IsPostable.Should().BeFalse();
        history.GrantsTransactionAuthority.Should().BeFalse();
        original.Should().Be(Bullet());
        original.RateRevisions.Should().BeNull();
        history.Revisions.Select(r => r.DefinitionHash).Should().OnlyHaveUniqueItems();
        // The same inputs reproduce the same revision hashes.
        FinancialArrangementRevisions.Reconstruct(new(original, OriginalRecorded, amendments)).Revisions.Select(r => r.DefinitionHash)
            .Should().Equal(history.Revisions.Select(r => r.DefinitionHash));
    }
}

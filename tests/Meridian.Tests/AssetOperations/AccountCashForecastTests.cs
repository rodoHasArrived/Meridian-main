using Meridian.Contracts.Ledger;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.AssetOperations;

namespace Meridian.Tests.AssetOperations;

public sealed partial class AccountCashForecastTests : IDisposable
{
    private static readonly DateOnly Start = new(2026, 10, 1);
    private static readonly DateOnly End = Start.AddDays(6);
    private static readonly DateTimeOffset Recorded = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly AccountCashForecastScopeDto Scope = new("tenant", "company", "account-a", "26a00000-aaaa-4000-8000-000000000001", "USD");
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), "meridian-account-cash-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Impact_UsesRevisionAndBookCalendarAndSeparatesUnpinnedExpectations()
    {
        var book = Guid.NewGuid();
        var scope = Scope with { BookId = book.ToString("D") };
        var original = Flow("coupon", "original", AccountCashFlowStatus.Expected, 25m) with
        {
            BookId = scope.BookId,
            SecurityId = Guid.NewGuid(),
            TermsVersionId = Guid.NewGuid()
        };
        var possible = original with { FlowId = "other", VersionId = "missing", TermsVersionId = null };
        var unrelated = original with { FlowId = "other-security", VersionId = "excluded", SecurityId = Guid.NewGuid() };
        var snapshot = AccountCashForecastEngine.Build(Request([original, possible, unrelated], 100m) with { Scope = scope });
        var period = new LedgerPeriodDto(Guid.NewGuid(), book, 2026, 10, "October", Start, End,
            LedgerPeriodStatusDto.HardClosed, Recorded, Recorded, 2);
        var reused = original with { TermsVersionId = Guid.NewGuid() };
        var otherWindow = AccountCashForecastEngine.Build(Request([reused], 100m) with { Scope = scope, PeriodEnd = End.AddDays(1) });
        var impact = CashForecastImpact.Investigate(scope, [snapshot, otherWindow], [period with { LedgerBookId = Guid.NewGuid() }, period],
            snapshot.SnapshotId, original.VersionId);
        impact.Confirmed.Should().ContainSingle().Which.Expectation.Should().Be(original);
        impact.Possible.Should().ContainSingle().Which.Expectation.Should().Be(possible);
        impact.FirstAffectedPeriod.Should().Be(period);
        FluentActions.Invoking(() => CashForecastImpact.Investigate(Scope, [snapshot], [], snapshot.SnapshotId, original.VersionId))
            .Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Build_ReconcilesActualCashAndRecognizesReceiptInsteadOfEconomicOrSettlementDate()
    {
        var expected = Flow("coupon", "prediction", AccountCashFlowStatus.Expected, 25m);
        var actual = Flow("coupon", "statement", AccountCashFlowStatus.Actual, 24m);
        var snapshot = AccountCashForecastEngine.Build(Request([expected, actual], 124m));

        snapshot.IsCertified.Should().BeTrue();
        snapshot.ActualNetBaseFlow.Should().Be(24m);
        snapshot.ReconciledClosingBaseCash.Should().Be(124m);
        snapshot.ClosingVariance.Should().Be(0m);
        snapshot.ForecastLadder.EngineVersion.Should().Be(PortfolioCashLadderEngine.EngineVersion);
        snapshot.ForecastLadder.Contributions.Should().ContainSingle().Which.DueDate.Should().Be(Start.AddDays(4));
        snapshot.ForecastLadder.Buckets[1].CumulativeCash.Should().Be(100m);
        snapshot.ForecastLadder.Buckets[2].CumulativeCash.Should().Be(100m);
        snapshot.ForecastLadder.Buckets[4].CumulativeCash.Should().Be(124m);
        snapshot.Inputs.Flows.Single(row => row.Status == AccountCashFlowStatus.Actual).Should().Be(actual);
    }

    [Theory]
    [InlineData("same-observation")]
    [InlineData("same-source-bytes")]
    [InlineData("same-evidence-id")]
    [InlineData("same-evidence-uri")]
    public void Build_SingleDayOpeningAndClosingCannotReuseRetainedObservation(string reuse)
    {
        var request = SingleDayRequest();
        var opening = request.OpeningCash!.Provenance;
        var closing = request.ClosingCash!.Provenance;
        closing = reuse switch
        {
            "same-observation" => opening,
            "same-source-bytes" => closing with
            {
                SourceContentHash = opening.SourceContentHash,
                Evidence = closing.Evidence with { ContentHashSha256 = opening.SourceContentHash }
            },
            "same-evidence-id" => closing with
            {
                Evidence = closing.Evidence with { EvidenceId = " " + opening.Evidence.EvidenceId + " " }
            },
            "same-evidence-uri" => closing with
            {
                Evidence = closing.Evidence with { EvidenceUri = " " + opening.Evidence.EvidenceUri + " " }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(reuse))
        };
        var snapshot = AccountCashForecastEngine.Build(request with
        {
            ClosingCash = request.ClosingCash! with { Provenance = closing }
        });

        snapshot.ClosingVariance.Should().Be(0m);
        snapshot.IsCertified.Should().BeFalse();
        snapshot.ForecastLadder.IsDecisionReady.Should().BeFalse();
        snapshot.Blockers.Should().ContainSingle().Which.Code.Should().Be("cash-forecast.balance-evidence-reused");
    }

    [Fact]
    public void Build_SingleDayIndependentBoundaryObservationsCanCertifyEqualBalances()
    {
        var snapshot = AccountCashForecastEngine.Build(SingleDayRequest());

        snapshot.IsCertified.Should().BeTrue();
        snapshot.OpeningBaseCash.Should().Be(100m);
        snapshot.ObservedClosingBaseCash.Should().Be(100m);
        snapshot.Inputs.OpeningCash!.Provenance.SourceContentHash
            .Should().NotBe(snapshot.Inputs.ClosingCash!.Provenance.SourceContentHash);
        snapshot.Blockers.Should().BeEmpty();
    }

    [Fact]
    public void Build_DoesNotCountUnsettledTradesBeforeActualCashReceipt()
    {
        var expected = Flow("trade", "unsettled", AccountCashFlowStatus.Expected, -50m) with
        {
            FlowType = "UnsettledTrade",
            CashReceiptDate = End.AddDays(2)
        };
        var snapshot = AccountCashForecastEngine.Build(Request([expected], 100m));
        snapshot.IsCertified.Should().BeTrue();
        snapshot.ActualNetBaseFlow.Should().Be(0m);
        snapshot.ForecastLadder.Contributions.Should().BeEmpty();
    }

    [Fact]
    public void Build_ExpectedCashAloneCannotCertifyClosingCash()
    {
        var snapshot = AccountCashForecastEngine.Build(Request([Flow("coupon", "predicted", AccountCashFlowStatus.Expected, 25m)], 100m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.ActualNetBaseFlow.Should().Be(0m);
        snapshot.ForecastLadder.Buckets.Last().CumulativeCash.Should().Be(125m);
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.expected-unreceived");
    }

    [Fact]
    public void Build_MissingAccountScopeBlocksCertification()
    {
        var snapshot = AccountCashForecastEngine.Build(Request([], 100m) with { Scope = Scope with { AccountId = "" } });
        snapshot.IsCertified.Should().BeFalse();
        snapshot.OpeningBaseCash.Should().BeNull();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.scope-required");
    }

    [Fact]
    public void Build_RejectsForeignAccountOrBookInsteadOfMatchingItsAmount()
    {
        var foreign = Flow("coupon", "foreign", AccountCashFlowStatus.Actual, 25m) with { AccountId = "account-b" };
        var wrongBook = Flow("principal", "wrong-book", AccountCashFlowStatus.Actual, 50m) with { BookId = "book-b" };
        var snapshot = AccountCashForecastEngine.Build(Request([foreign, wrongBook], 125m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.ActualNetBaseFlow.Should().Be(0m);
        snapshot.ReconciledClosingBaseCash.Should().Be(100m);
        snapshot.ForecastLadder.Contributions.Should().BeEmpty();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.flow-scope-mismatch");
    }

    [Fact]
    public void Build_ConvertsCashWithDeclaredDirectionAndExactReceiptDate()
    {
        var actual = Flow("coupon", "eur-statement", AccountCashFlowStatus.Actual, 10m) with { Currency = "EUR" };
        var rate = Fx("EUR", "USD", Start.AddDays(4), 2.4m);
        var snapshot = AccountCashForecastEngine.Build(Request([actual], 124m) with { FxConversions = [rate] });
        snapshot.IsCertified.Should().BeTrue();
        snapshot.ActualNetBaseFlow.Should().Be(24m);
        snapshot.Inputs.Flows.Single().Currency.Should().Be("EUR");
        snapshot.Inputs.FxConversions.Single().BaseUnitsPerCurrencyUnit.Should().Be(2.4m);
        snapshot.ForecastLadder.Contributions.Single().Amount.Should().Be(24m);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-date")]
    [InlineData("inverse")]
    [InlineData("ambiguous")]
    public void Build_MissingWrongDateInverseOrAmbiguousFxCannotCertify(string variant)
    {
        var flow = Flow("coupon", "eur-cash", AccountCashFlowStatus.Actual, 10m) with { Currency = "EUR" };
        var rate = Fx("EUR", "USD", Start.AddDays(4), 1.2m);
        AccountCashFxConversionDto[] conversions = variant switch
        {
            "wrong-date" => [rate with { ConversionDate = Start.AddDays(3) }],
            "inverse" => [Fx("USD", "EUR", Start.AddDays(4), 1m / 1.2m)],
            "ambiguous" => [rate, rate with { BaseUnitsPerCurrencyUnit = 1.3m }],
            _ => []
        };
        var snapshot = AccountCashForecastEngine.Build(Request([flow], 112m) with { FxConversions = conversions });
        snapshot.IsCertified.Should().BeFalse();
        snapshot.ActualNetBaseFlow.Should().BeNull();
        snapshot.ForecastLadder.IsDecisionReady.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.fx-required");
    }

    [Fact]
    public void Build_ForeignOpeningAndClosingRequireOwnDatedFx()
    {
        var request = Request([], 100m);
        var snapshot = AccountCashForecastEngine.Build(request with
        {
            OpeningCash = request.OpeningCash! with { Currency = "EUR" },
            ClosingCash = request.ClosingCash! with { Currency = "EUR" },
            FxConversions = [Fx("EUR", "USD", Start, 1.2m), Fx("EUR", "USD", End, 1.2m)]
        });
        snapshot.IsCertified.Should().BeTrue();
        snapshot.OpeningBaseCash.Should().Be(120m);
        snapshot.ObservedClosingBaseCash.Should().Be(120m);
    }

    [Fact]
    public void Build_RequiresReviewedIndependentObservedSourceAndAllThreeDates()
    {
        var expected = Flow("coupon", "predicted", AccountCashFlowStatus.Expected, 25m);
        var actual = Flow("coupon", "actual", AccountCashFlowStatus.Actual, 25m) with
        {
            SettlementDate = null,
            Provenance = expected.Provenance with { Role = AccountCashEvidenceRole.Observation }
        };
        var snapshot = AccountCashForecastEngine.Build(Request([expected, actual], 125m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.flow-dates-required");
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.actual-independent-source-required");
        var unreviewed = actual with { Provenance = actual.Provenance with { Evidence = actual.Provenance.Evidence with { ReviewStatus = "Pending" } } };
        AccountCashForecastEngine.Build(Request([unreviewed], 125m)).Blockers.Should().Contain(row => row.Code == "cash-forecast.provenance-incomplete");
    }

    [Fact]
    public void Build_DuplicateActualFlowVersionsAreBlockedWithoutThrowing()
    {
        var actual = Flow("coupon", "statement", AccountCashFlowStatus.Actual, 25m);
        var snapshot = AccountCashForecastEngine.Build(Request([actual, actual], 150m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.flow-ambiguous");
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.version-duplicate");
    }

    [Fact]
    public void Build_StableFlowIdCannotMatchUnrelatedSecurityOrDifferentEconomicFlowType()
    {
        var expected = Flow("cash", "prediction", AccountCashFlowStatus.Expected, 25m) with { SecurityId = Guid.NewGuid() };
        var actual = Flow("cash", "statement", AccountCashFlowStatus.Actual, 25m) with { SecurityId = Guid.NewGuid(), FlowType = "Principal" };
        var snapshot = AccountCashForecastEngine.Build(Request([expected, actual], 125m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.flow-link-mismatch");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_LinkedFlowsCannotOmitSecurityIdentityOnOnlyOneSide(bool expectedHasSecurity)
    {
        var securityId = Guid.NewGuid();
        var expected = Flow("coupon", "prediction", AccountCashFlowStatus.Expected, 25m) with
        {
            SecurityId = expectedHasSecurity ? securityId : null
        };
        var actual = Flow("coupon", "statement", AccountCashFlowStatus.Actual, 25m) with
        {
            SecurityId = expectedHasSecurity ? null : securityId
        };
        var snapshot = AccountCashForecastEngine.Build(Request([expected, actual], 125m));

        snapshot.ClosingVariance.Should().Be(0m);
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().ContainSingle().Which.Code.Should().Be("cash-forecast.flow-link-mismatch");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_LinkedFlowsCanCertifyWhenBothSecurityIdentitiesAgree(bool hasSecurity)
    {
        Guid? securityId = hasSecurity ? Guid.NewGuid() : null;
        var expected = Flow("coupon", "prediction", AccountCashFlowStatus.Expected, 25m) with { SecurityId = securityId };
        var actual = Flow("coupon", "statement", AccountCashFlowStatus.Actual, 25m) with { SecurityId = securityId };

        AccountCashForecastEngine.Build(Request([expected, actual], 125m)).IsCertified.Should().BeTrue();
    }

    [Fact]
    public void Build_OverflowProducesVisibleBlocker()
    {
        var flow = Flow("coupon", "overflow", AccountCashFlowStatus.Actual, decimal.MaxValue) with { Currency = "EUR" };
        var snapshot = AccountCashForecastEngine.Build(Request([flow], 100m) with { FxConversions = [Fx("EUR", "USD", Start.AddDays(4), 2m)] });
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.amount-overflow");
    }

    [Fact]
    public void Build_FutureObservationOrUnretainedReviewCannotCertify()
    {
        var actual = Flow("coupon", "future-statement", AccountCashFlowStatus.Actual, 25m) with { CashReceiptDate = End.AddDays(3) };
        var request = Request([actual], 100m) with { RecordedAtUtc = Recorded.AddDays(-3) };
        var snapshot = AccountCashForecastEngine.Build(request);
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.actual-date-in-future");
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.balance-date-in-future");
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.evidence-not-yet-retained");
    }

    [Fact]
    public void Build_EarlierRetainedPredictionCannotBecomeAnActualReceiptByWaiting()
    {
        var actual = Flow("coupon", "previously-predicted", AccountCashFlowStatus.Actual, 25m);
        actual = actual with
        {
            Provenance = actual.Provenance with
            {
                Evidence = actual.Provenance.Evidence with { ReviewedAtUtc = Recorded.AddDays(-5), RetainedAtUtc = Recorded.AddDays(-4) }
            }
        };
        var snapshot = AccountCashForecastEngine.Build(Request([actual], 125m));
        snapshot.IsCertified.Should().BeFalse();
        snapshot.Blockers.Should().Contain(row => row.Code == "cash-forecast.actual-not-observed-at-retention");
    }

    [Fact]
    public void Build_PreservesFractionalProjectedEconomicsAndRoundsCashInBaseMinorUnits()
    {
        var expected = Flow("coupon", "fractional-projection", AccountCashFlowStatus.Expected, 1.2345m);
        var snapshot = AccountCashForecastEngine.Build(Request([expected], 100m) with { ClosingCash = null });
        snapshot.Inputs.Flows.Single().Amount.Should().Be(1.2345m);
        snapshot.ForecastLadder.IsDecisionReady.Should().BeTrue();
        snapshot.ForecastLadder.Contributions.Single().Amount.Should().Be(1.23m);
        snapshot.ForecastLadder.Buckets.Last().CumulativeCash.Should().Be(101.23m);
    }

    [Fact]
    public async Task Capture_RestartCorrectionPreservesHistoryAndDeterministicEvidence()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var expected = Flow("coupon", "predicted", AccountCashFlowStatus.Expected, 25m);
        var actual = Flow("coupon", "observed-v1", AccountCashFlowStatus.Actual, 24m);
        var first = await service.CaptureAsync(Request([expected, actual], 124m));
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));
        var corrected = Flow("coupon", "observed-v2", AccountCashFlowStatus.Actual, 25m) with { SupersedesVersionId = actual.VersionId };
        var secondRequest = Request([expected, corrected], 125m) with
        {
            RunId = "run-2",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Custodian corrected the receipt amount.",
            RecordedAtUtc = Recorded.AddDays(1)
        };
        var second = await restarted.CaptureAsync(secondRequest);
        second.IsCertified.Should().BeTrue();
        second.SnapshotId.Should().NotBe(first.SnapshotId);
        (await restarted.CaptureAsync(secondRequest)).SnapshotId.Should().Be(second.SnapshotId);
        var history = await restarted.GetHistoryAsync(Scope);
        history.Should().HaveCount(2);
        history[0].Inputs.Flows.Single(row => row.Status == AccountCashFlowStatus.Actual).Amount.Should().Be(24m);
        history[1].Inputs.Flows.Single(row => row.Status == AccountCashFlowStatus.Actual).Amount.Should().Be(25m);
        JsonSerializer.Serialize(AccountCashForecastEngine.Build(history[0].Inputs), AccountCashForecastJsonContext.Default.AccountCashForecastSnapshotDto)
            .Should().Be(JsonSerializer.Serialize(first, AccountCashForecastJsonContext.Default.AccountCashForecastSnapshotDto));
        (await restarted.GetAsync(Scope with { AccountId = "account-b" }, first.SnapshotId)).Should().BeNull();
        (await restarted.GetHistoryAsync(Scope with { TenantId = "tenant-b" })).Should().BeEmpty();
        var collision = () => restarted.CaptureAsync(secondRequest with { ClosingCash = secondRequest.ClosingCash! with { Amount = 126m } });
        await collision.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Capture_LaterObservedReceiptSuppressesPriorPredictionInsidePeriod()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        // The old expected currency needs no FX once an independent observed movement supersedes it.
        var expected = Flow("coupon", "predicted", AccountCashFlowStatus.Expected, 25m) with { Currency = "EUR" };
        var first = await service.CaptureAsync(Request([expected], 100m) with { ClosingCash = null });
        var lateSource = Provenance("late-statement", AccountCashEvidenceRole.Observation, Start.AddDays(1));
        var lateActual = Flow("coupon", "late-statement", AccountCashFlowStatus.Actual, 25m) with
        {
            CashReceiptDate = End.AddDays(1),
            Provenance = lateSource with { Evidence = lateSource.Evidence with { ReviewedAtUtc = Recorded.AddHours(1), RetainedAtUtc = Recorded.AddHours(2) } }
        };
        var corrected = await service.CaptureAsync(Request([expected, lateActual], 100m) with
        {
            RunId = "late-run",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Receipt was delayed into the next period.",
            RecordedAtUtc = Recorded.AddHours(3)
        });
        corrected.IsCertified.Should().BeTrue();
        corrected.ForecastLadder.Contributions.Should().BeEmpty();
        corrected.ActualNetBaseFlow.Should().Be(0m);
        (await service.GetHistoryAsync(Scope))[0].Inputs.Flows.Single().CashReceiptDate.Should().Be(Start.AddDays(4));
    }

    [Fact]
    public async Task Capture_FactorRestatementRetainsOriginalPredictionAcrossRestart()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var security = Guid.NewGuid();
        var position = Guid.NewGuid();
        var firstProvenance = Provenance("factor-v1", AccountCashEvidenceRole.Projection, Start.AddDays(1));
        var factor = new FactorPaydownProjectionRequest(security, position, 1, 1, 1000m, .8m, .7m, "USD",
            Start.AddDays(1), Recorded, firstProvenance.SourceDomain, firstProvenance.SourceEntityId,
            firstProvenance.SourceContentHash, [firstProvenance.Evidence.EvidenceUri]);
        var original = AccountCashForecastProjectionAdapter.FromFactorPaydown(Scope, "factor-payment", factor,
            Start.AddDays(2), Start.AddDays(4), firstProvenance);
        var first = await new AccountCashForecastService(store).CaptureAsync(Request([original], 100m) with { ClosingCash = null });
        var revisedProvenance = Provenance("factor-v2", AccountCashEvidenceRole.Projection, Start.AddDays(1));
        var correctedSecurity = Guid.NewGuid();
        var revised = AccountCashForecastProjectionAdapter.FromFactorPaydown(Scope, "factor-payment", factor with
        {
            SecurityId = correctedSecurity,
            CurrentFactor = .6m,
            SourceEntityId = revisedProvenance.SourceEntityId,
            SourceContentHash = revisedProvenance.SourceContentHash,
            EvidenceLinks = [revisedProvenance.Evidence.EvidenceUri]
        }, Start.AddDays(2), Start.AddDays(4), revisedProvenance, original.VersionId);
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));
        await restarted.CaptureAsync(Request([revised], 100m) with
        {
            ClosingCash = null,
            RunId = "factor-restatement",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Servicer corrected the security and restated the factor observation."
        });
        var history = await restarted.GetHistoryAsync(Scope);
        history[0].Inputs.Flows.Single().Amount.Should().Be(100m);
        history[1].Inputs.Flows.Single().Amount.Should().Be(200m);
        history[1].Inputs.Flows.Single().SupersedesVersionId.Should().Be(original.VersionId);
        history[0].Inputs.Flows.Single().ProjectionEngineVersion.Should().Be(FactorPaydownProjectionService.EngineVersion);
        var october = new LedgerPeriodDto(Guid.NewGuid(), Guid.Parse(Scope.BookId), 2026, 10, "October 2026",
            Start, new(2026, 10, 31), LedgerPeriodStatusDto.HardClosed, Recorded, Recorded, 2);
        var impact = CashForecastImpact.Investigate(Scope, history, [october], first.SnapshotId, original.VersionId);
        var retained = impact.Confirmed.Should().ContainSingle().Which;
        retained.Expectation.FactorReceipt!.CurrentFace.Should().Be(700m);
        retained.Expectation.FactorReceipt.PositionId.Should().Be(position);
        retained.Expectation.FactorReceipt.PositionVersion.Should().Be(1);
        var proposal = impact.ProposedReplacements.Should().ContainSingle().Which;
        proposal.OriginalVersionId.Should().Be(original.VersionId);
        proposal.RetainedRevision.Expectation.FactorReceipt!.CurrentFace.Should().Be(600m);
        proposal.RetainedRevision.Expectation.Amount.Should().Be(200m);
        impact.RequiresAccountingReview.Should().BeTrue();
        impact.CanPost.Should().BeFalse();
        impact.CanRecalculate.Should().BeFalse();
        impact.FirstAffectedPeriod.Should().Be(october);
        impact.CompleteDependencies.Should().Be(1);
        var unknown = CashForecastImpact.Investigate(Scope, history, [], first.SnapshotId, original.VersionId);
        unknown.FirstAffectedPeriod.Should().BeNull();
        unknown.CompleteDependencies.Should().Be(0);
        var later = original with
        {
            EconomicDate = Start.AddDays(3),
            VersionId = "later",
            FlowId = "next-payment",
            Provenance = Provenance("later", AccountCashEvidenceRole.Projection, Start.AddDays(3)),
            FactorReceipt = null
        };
        var next = AccountCashForecastEngine.Build(Request([later], 100m));
        CashForecastImpact.Investigate(Scope, [first, next], [], first.SnapshotId, original.VersionId)
            .Possible.Should().ContainSingle().Which.Expectation.Should().Be(later);
        var altered = original with { FactorReceipt = original.FactorReceipt! with { CurrentFace = 900m } };
        await restarted.Invoking(s => s.CaptureAsync(Request([altered], 100m))).Should().ThrowAsync<ArgumentException>();
        (await restarted.GetHistoryAsync(Scope)).Should().BeEquivalentTo(history);
        var repeated = await restarted.CaptureAsync(Request([revised], 100m) with
        {
            ClosingCash = null,
            RunId = "factor-unchanged-rerun",
            PreviousSnapshotId = history[1].SnapshotId,
            CorrectionRationale = "Retain the unchanged revised factor prediction on the following run."
        });
        repeated.Inputs.Flows.Single().SupersedesVersionId.Should().Be(original.VersionId);
        var allRuns = await restarted.GetHistoryAsync(Scope);
        allRuns.Should().HaveCount(3);
        CashForecastImpact.Investigate(Scope, allRuns, [], first.SnapshotId, original.VersionId)
            .ProposedReplacements.Should().ContainSingle();

        var latestSource = Provenance("factor-v3", AccountCashEvidenceRole.Projection, factor.EffectiveDate);
        var latest = AccountCashForecastProjectionAdapter.FromFactorPaydown(Scope, original.FlowId, factor with
        {
            SecurityId = correctedSecurity,
            CurrentFactor = .5m,
            SourceEntityId = latestSource.SourceEntityId,
            SourceContentHash = latestSource.SourceContentHash,
            EvidenceLinks = [latestSource.Evidence.EvidenceUri]
        }, Start.AddDays(2), Start.AddDays(4), latestSource, revised.VersionId);
        await restarted.CaptureAsync(Request([latest], 100m) with
        {
            ClosingCash = null,
            RunId = "second-restatement",
            PreviousSnapshotId = repeated.SnapshotId,
            CorrectionRationale = "Servicer corrected the same observation again."
        });
        var chain = CashForecastImpact.Investigate(Scope, await restarted.GetHistoryAsync(Scope), [], first.SnapshotId, original.VersionId);
        chain.ProposedReplacements.Select(p => p.OriginalVersionId).Should().Equal(original.VersionId, revised.VersionId);
        chain.ProposedReplacements.Select(p => p.RetainedRevision.Expectation).Should().Equal(revised, latest);
        chain.Possible.Should().BeEmpty();
    }

    [Fact]
    public void FromObligation_PreservesExistingTermsRunAndSignedHeldQuantity()
    {
        var security = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var source = Provenance("bond-terms", AccountCashEvidenceRole.Projection, Start);
        var flow = new AssetProjectedCashFlowDto(Guid.NewGuid(), runId, security, 1, "Coupon", Start.AddDays(1), 10m, "USD", "Expected",
            SourceDomain: source.SourceDomain, SourceEntityId: source.SourceEntityId);
        var run = new AssetCashFlowProjectionRunDto(runId, security, Start, AssetObligationProjectionService.EngineVersion,
            "Completed", Recorded, source.SourceDomain, source.SourceEntityId);
        var term = new AssetTermsVersionDto(Guid.NewGuid(), security, 1, source.SourceContentHash, Start, Recorded,
            source.SourceDomain, source.SourceEntityId, "Retained bond terms");
        var expected = AccountCashForecastProjectionAdapter.FromObligation(Scope, "bond-coupon", flow, run, term,
            -2m, Start.AddDays(2), Start.AddDays(4), source);
        expected.Amount.Should().Be(-20m);
        expected.ProjectionRunId.Should().Be(runId);
        expected.TermsVersionId.Should().Be(term.TermsVersionId);
        expected.TermsHash.Should().Be(term.TermsHash);
        expected.EconomicDate.Should().Be(flow.DueDate);
        var failedRun = () => AccountCashForecastProjectionAdapter.FromObligation(Scope, "bond-coupon", flow,
            run with { Status = "Failed" }, term, -2m, Start.AddDays(2), Start.AddDays(4), source);
        failedRun.Should().Throw<ArgumentException>();
        // Existing Security Master projections use a version label, rather than SHA256, for terms identity.
        AccountCashForecastProjectionAdapter.FromObligation(Scope, "bond-coupon", flow, run,
            term with { TermsHash = "security-master:1" }, -2m, Start.AddDays(2), Start.AddDays(4), source)
            .TermsHash.Should().Be("security-master:1");
    }

    [Theory]
    [InlineData("fixed-income-cash-flow-projection-v1")]
    [InlineData("fixed-income-cash-flow-projection-v2")]
    [InlineData("asset-obligation-declared-v3")]
    public void FromObligation_CarriesTheRunStampVerbatim_SoStoredAndCurrentRunsBothAdapt(string engineVersion)
    {
        // The adapter never branches on the stamp: a run stored before the legacy bond loop was
        // restamped v2 adapts exactly as a current run does, and its stamp reaches forecast evidence.
        var security = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var source = Provenance("bond-terms", AccountCashEvidenceRole.Projection, Start);
        var flow = new AssetProjectedCashFlowDto(Guid.NewGuid(), runId, security, 1, "Coupon", Start.AddDays(1), 10m, "USD", "Expected",
            SourceDomain: source.SourceDomain, SourceEntityId: source.SourceEntityId);
        var run = new AssetCashFlowProjectionRunDto(runId, security, Start, engineVersion,
            "Completed", Recorded, source.SourceDomain, source.SourceEntityId);
        var term = new AssetTermsVersionDto(Guid.NewGuid(), security, 1, source.SourceContentHash, Start, Recorded,
            source.SourceDomain, source.SourceEntityId, "Retained bond terms");

        var adapted = AccountCashForecastProjectionAdapter.FromObligation(Scope, "bond-coupon", flow, run, term,
            2m, Start.AddDays(2), Start.AddDays(4), source);

        adapted.ProjectionEngineVersion.Should().Be(engineVersion);
        adapted.Amount.Should().Be(20m);
    }

    [Theory]
    [InlineData("offset")]
    [InlineData("default")]
    public async Task Capture_NonUtcRecordingTimeIsRejectedAsInputBeforeRetention(string variant)
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var request = Request([], 100m) with
        {
            RecordedAtUtc = variant == "offset" ? Recorded.ToOffset(TimeSpan.FromHours(2)) : default
        };

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => service.CaptureAsync(request));

        failure.Message.Should().Contain("UTC");
        (await service.GetHistoryAsync(Scope)).Should().BeEmpty();
    }

    [Fact]
    public async Task Store_MissingInitializedStateCannotResetHistory()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        var uninitialized = () => store.GetHistoryAsync(Scope);
        await uninitialized.Should().ThrowAsync<InvalidOperationException>();
        await store.InitializeAsync();
        await new AccountCashForecastService(store).CaptureAsync(Request([], 100m));
        File.Delete(ScopeStatePath(Scope));
        var reinitialize = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        await reinitialize.Should().ThrowAsync<InvalidDataException>();
        var read = () => new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope);
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Store_CorruptScopeFileBlocksOnlyItsOwnScope()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var otherScope = Scope with { AccountId = "account-b" };
        var otherRequest = OtherScopeRequest(otherScope, "run-1");
        await store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m)));
        var retainedOther = await store.AppendAsync(AccountCashForecastEngine.Build(otherRequest));
        await File.WriteAllTextAsync(ScopeStatePath(Scope), "{}");

        var corrupt = () => new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope);
        await corrupt.Should().ThrowAsync<InvalidDataException>();
        var append = () => store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m) with { RunId = "run-2" }));
        await append.Should().ThrowAsync<InvalidDataException>();
        (await new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(otherScope)).Should().ContainSingle().Which.Should().BeEquivalentTo(retainedOther);
        var correction = otherRequest with { RunId = "run-2", PreviousSnapshotId = retainedOther.SnapshotId, CorrectionRationale = "Restated closing", RecordedAtUtc = Recorded.AddHours(1) };
        await store.AppendAsync(AccountCashForecastEngine.Build(correction));
        (await store.GetHistoryAsync(otherScope)).Should().HaveCount(2);
        File.Exists(ScopeLockPath(Scope)).Should().BeTrue();
        File.Exists(ScopeLockPath(otherScope)).Should().BeTrue();
        Directory.EnumerateFiles(StoreDirectory, "*.json").Should().ContainSingle().Which.Should().EndWith("scope-index.json");
    }

    [Theory]
    [InlineData("provisioned")]
    [InlineData("unmarked")]
    public async Task Store_LegacySingleFileHistoryIsSplitPerScopeLosslesslyAndRenamedNotDeleted(string state)
    {
        var otherScope = Scope with { AccountId = "account-b" };
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var second = AccountCashForecastEngine.Build(Request([], 100m) with
        {
            RunId = "run-2",
            ClosingCash = Request([], 101m).ClosingCash,
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Restated closing",
            RecordedAtUtc = Recorded.AddHours(1)
        });
        var other = AccountCashForecastEngine.Build(OtherScopeRequest(otherScope, "run-1"));
        var legacyBytes = LegacyStateBytes(first, other, second);
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        await File.WriteAllBytesAsync(legacyPath, legacyBytes);
        if (state == "provisioned")
            await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");

        var store = new FileAccountCashForecastStore(_dataRoot);
        if (state == "unmarked")
        {
            // Scoped use never adopts unprovisioned history; explicit provisioning validates and adopts it.
            var unprovisioned = () => store.GetHistoryAsync(Scope);
            await unprovisioned.Should().ThrowAsync<InvalidOperationException>();
            File.Exists(legacyPath).Should().BeTrue();
        }
        await store.InitializeAsync();

        File.Exists(legacyPath).Should().BeFalse();
        (await File.ReadAllBytesAsync(legacyPath + ".migrated")).Should().Equal(legacyBytes);
        Directory.EnumerateFiles(Path.Combine(StoreDirectory, "scopes"), "*.json").Should().HaveCount(2);
        (await store.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first, second], options => options.WithStrictOrdering());
        (await new AccountCashForecastService(store).GetHistoryAsync(otherScope)).Should().BeEquivalentTo([other], options => options.WithStrictOrdering());
        await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        (await File.ReadAllBytesAsync(legacyPath + ".migrated")).Should().Equal(legacyBytes);
    }

    [Fact]
    public async Task Store_CorruptLegacySingleFileHistoryFailsClosedWithoutSplitting()
    {
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        await File.WriteAllTextAsync(legacyPath, "{}");
        await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);

        var read = () => store.GetHistoryAsync(Scope);
        await read.Should().ThrowAsync<InvalidDataException>();
        var append = () => store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m)));
        await append.Should().ThrowAsync<InvalidDataException>();
        var reinitialize = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        await reinitialize.Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllTextAsync(legacyPath)).Should().Be("{}");
        File.Exists(legacyPath + ".migrated").Should().BeFalse();
        File.Exists(Path.Combine(StoreDirectory, "scope-index.json")).Should().BeFalse();
        Directory.Exists(Path.Combine(StoreDirectory, "scopes")).Should().BeFalse();
    }

    [Theory]
    [InlineData("layout-lost")]
    [InlineData("empty-index-left")]
    public async Task Store_EmptyMigrationBaselineBesideALostLayoutRefusesProvisioning(string remains)
    {
        // An empty pre-partition store migrates to an empty .migrated file; a scope first used after
        // that records an empty baseline, but only once its active file exists.
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        var markerPath = Path.Combine(StoreDirectory, "initialized");
        var indexPath = Path.Combine(StoreDirectory, "scope-index.json");
        var baselinePath = Path.Combine(StoreDirectory, "migration-baselines", FileAccountCashForecastStore.ScopeFileName(Scope) + ".json");
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes());
        await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var emptyIndex = await File.ReadAllBytesAsync(indexPath);
        (await store.GetHistoryAsync(Scope)).Should().BeEmpty();
        File.Exists(baselinePath).Should().BeFalse("a queried scope without an active file leaves no baseline");
        await store.AppendAsync(first);
        File.Exists(baselinePath).Should().BeTrue("the first commit persists the baseline beside the scope file before it returns");
        var baseline = await File.ReadAllBytesAsync(baselinePath);
        var backupScope = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var backupIndex = await File.ReadAllBytesAsync(indexPath);

        // A partial restore keeps the empty migrated file and the empty baseline but loses the scope
        // file, with or without the marker and index; the baseline alone proves later history existed.
        Directory.Delete(Path.Combine(StoreDirectory, "scopes"), recursive: true);
        if (remains == "layout-lost")
        {
            File.Delete(markerPath);
            File.Delete(indexPath);
            var reprovision = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
            await reprovision.Should().ThrowAsync<InvalidOperationException>();
            File.Exists(markerPath).Should().BeFalse();
            File.Exists(indexPath).Should().BeFalse();
            var read = () => new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope);
            await read.Should().ThrowAsync<InvalidOperationException>();
        }
        else
        {
            await File.WriteAllBytesAsync(indexPath, emptyIndex);
            var reprovision = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
            await reprovision.Should().ThrowAsync<InvalidDataException>();
            (await File.ReadAllBytesAsync(indexPath)).Should().Equal(emptyIndex);
            Directory.Exists(Path.Combine(StoreDirectory, "scopes")).Should().BeFalse();
        }
        (await File.ReadAllBytesAsync(baselinePath)).Should().Equal(baseline);

        // Restoring the complete scope layout and marker from the same backup set recovers the history without a reset.
        Directory.CreateDirectory(Path.Combine(StoreDirectory, "scopes"));
        await File.WriteAllBytesAsync(ScopeStatePath(Scope), backupScope);
        await File.WriteAllBytesAsync(indexPath, backupIndex);
        await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
        var restored = new FileAccountCashForecastStore(_dataRoot);
        await restored.InitializeAsync();
        (await restored.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first], options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("retained")]
    [InlineData("corrupt")]
    public async Task Store_MigratedLegacyHistoryIsNeverReprovisionedAsEmpty(string migrated)
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        var migratedPath = legacyPath + ".migrated";
        var markerPath = Path.Combine(StoreDirectory, "initialized");
        var indexPath = Path.Combine(StoreDirectory, "scope-index.json");
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes(first));
        await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
        await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        var backupScope = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var backupIndex = await File.ReadAllBytesAsync(indexPath);
        File.Exists(migratedPath).Should().BeTrue();

        // A partial restore keeps the migrated evidence but loses the marker, index and scope files.
        File.Delete(markerPath);
        File.Delete(indexPath);
        Directory.Delete(Path.Combine(StoreDirectory, "scopes"), recursive: true);
        if (migrated == "corrupt")
            await File.WriteAllTextAsync(migratedPath, "{}");
        var migratedBytes = await File.ReadAllBytesAsync(migratedPath);

        // Retained evidence is a recovery condition (409), a corrupt file a restore condition (503); neither restarts history.
        var reprovision = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        if (migrated == "corrupt")
            await reprovision.Should().ThrowAsync<InvalidDataException>();
        else
            await reprovision.Should().ThrowAsync<InvalidOperationException>();
        File.Exists(markerPath).Should().BeFalse();
        File.Exists(indexPath).Should().BeFalse();
        (await File.ReadAllBytesAsync(migratedPath)).Should().Equal(migratedBytes);
        var read = () => new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope);
        await read.Should().ThrowAsync<InvalidOperationException>();
        if (migrated == "corrupt")
            return;

        // Restoring the complete scope layout and marker from the same backup set recovers the history without a reset.
        Directory.CreateDirectory(Path.Combine(StoreDirectory, "scopes"));
        await File.WriteAllBytesAsync(ScopeStatePath(Scope), backupScope);
        await File.WriteAllBytesAsync(indexPath, backupIndex);
        await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
        var restored = new FileAccountCashForecastStore(_dataRoot);
        await restored.InitializeAsync();
        (await restored.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first], options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Store_MigratedHistoryScopeCannotBeTreatedAsNewWhenItsFileIsLost()
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        var migratedPath = legacyPath + ".migrated";
        var indexPath = Path.Combine(StoreDirectory, "scope-index.json");
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes(first));
        await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");
        await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        var backupScope = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var backupIndex = await File.ReadAllBytesAsync(indexPath);

        // A partial restore keeps the marker and a valid empty index but loses the scope files.
        var separateRoot = Path.Combine(Path.GetTempPath(), "meridian-account-cash-tests", Guid.NewGuid().ToString("N"));
        await new FileAccountCashForecastStore(separateRoot).InitializeAsync();
        File.Copy(Path.Combine(separateRoot, "asset-operations", "account-cash-forecasts", "scope-index.json"), indexPath, overwrite: true);
        Directory.Delete(separateRoot, recursive: true);
        Directory.Delete(Path.Combine(StoreDirectory, "scopes"), recursive: true);

        // The migrated scope is retained evidence: it is never treated as new, and provisioning fails closed.
        var reinitialize = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        await reinitialize.Should().ThrowAsync<InvalidDataException>();
        var read = () => new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope);
        await read.Should().ThrowAsync<InvalidDataException>();
        var append = () => new FileAccountCashForecastStore(_dataRoot).AppendAsync(first);
        await append.Should().ThrowAsync<InvalidDataException>();
        var otherScope = Scope with { AccountId = "account-b" };
        await new FileAccountCashForecastStore(_dataRoot).AppendAsync(AccountCashForecastEngine.Build(OtherScopeRequest(otherScope, "run-1")));

        // Restoring the complete scope layout from the backup set recovers the history without a reset.
        Directory.CreateDirectory(Path.Combine(StoreDirectory, "scopes"));
        await File.WriteAllBytesAsync(ScopeStatePath(Scope), backupScope);
        await File.WriteAllBytesAsync(indexPath, backupIndex);
        var restored = new FileAccountCashForecastStore(_dataRoot);
        await restored.InitializeAsync();
        (await restored.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first], options => options.WithStrictOrdering());
        (await restored.GetHistoryAsync(otherScope)).Should().ContainSingle();
    }


    [Theory]
    [InlineData("provision")]
    [InlineData("read")]
    [InlineData("append")]
    public async Task Store_MigrationRefusesMissingRegisteredFileInsteadOfRollingBackAppends(string use)
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        Directory.CreateDirectory(StoreDirectory);
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes(first));
        await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var second = AccountCashForecastEngine.Build(Request([], 100m) with
        {
            RunId = "second",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Post-migration append",
            RecordedAtUtc = Recorded.AddDays(1)
        });
        await store.AppendAsync(second);
        var complete = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var index = await File.ReadAllBytesAsync(Path.Combine(StoreDirectory, "scope-index.json"));
        File.Move(legacyPath + ".migrated", legacyPath);
        File.Delete(ScopeStatePath(Scope));

        var error = await Record.ExceptionAsync(async () =>
        {
            if (use == "provision")
                await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
            else if (use == "read")
                await store.GetHistoryAsync(Scope);
            else
                await store.AppendAsync(second);
        });
        error.Should().BeOfType<InvalidDataException>();
        File.Exists(ScopeStatePath(Scope)).Should().BeFalse();
        (await File.ReadAllBytesAsync(legacyPath)).Should().Equal(LegacyStateBytes(first));
        (await File.ReadAllBytesAsync(Path.Combine(StoreDirectory, "scope-index.json"))).Should().Equal(index);

        await File.WriteAllBytesAsync(ScopeStatePath(Scope), complete);
        await store.InitializeAsync();
        (await store.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first, second], options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("conflicting")]
    [InlineData("altered-output")]
    [InlineData("unregistered")]
    public async Task Store_MigratedHistoryMustRemainAnExactPrefixOfValidReplacement(string defect)
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var second = AccountCashForecastEngine.Build(Request([], 100m) with
        {
            RunId = "second",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Retained correction",
            RecordedAtUtc = Recorded.AddDays(1)
        });
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        Directory.CreateDirectory(StoreDirectory);
        var legacy = LegacyStateBytes(first, second);
        await File.WriteAllBytesAsync(legacyPath, legacy);
        await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var complete = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var replacementRoot = Path.Combine(_dataRoot, "replacement");
        var replacement = new FileAccountCashForecastStore(replacementRoot);
        await replacement.InitializeAsync();
        var emptyIndex = await File.ReadAllBytesAsync(Path.Combine(replacementRoot, "asset-operations", "account-cash-forecasts", "scope-index.json"));
        var substitute = defect == "conflicting"
            ? AccountCashForecastEngine.Build(Request([], 101m))
            : defect == "altered-output" ? first with { IsCertified = !first.IsCertified } : first;
        await replacement.AppendAsync(substitute);
        if (defect is not ("missing" or "unregistered"))
            await replacement.AppendAsync(AccountCashForecastEngine.Build(second.Inputs with { PreviousSnapshotId = substitute.SnapshotId }));
        File.Copy(Path.Combine(replacementRoot, "asset-operations", "account-cash-forecasts", "scopes",
            FileAccountCashForecastStore.ScopeFileName(Scope) + ".json"), ScopeStatePath(Scope), overwrite: true);
        if (defect == "unregistered")
            await File.WriteAllBytesAsync(Path.Combine(StoreDirectory, "scope-index.json"), emptyIndex);
        var invalid = await File.ReadAllBytesAsync(ScopeStatePath(Scope));

        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetHistoryAsync(Scope));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AppendAsync(second));
        (await File.ReadAllBytesAsync(ScopeStatePath(Scope))).Should().Equal(invalid);
        (await File.ReadAllBytesAsync(legacyPath + ".migrated")).Should().Equal(legacy);
        (await store.GetHistoryAsync(Scope with { TenantId = "unrelated-tenant" })).Should().BeEmpty();

        await File.WriteAllBytesAsync(ScopeStatePath(Scope), complete);
        await store.InitializeAsync();
        (await store.GetHistoryAsync(Scope)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_MigratedPrefixAllowsAppendsAndInterruptedSplitRecovery(bool restoreLegacy)
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        Directory.CreateDirectory(StoreDirectory);
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes(first));
        await File.WriteAllTextAsync(Path.Combine(StoreDirectory, "initialized"), "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var second = AccountCashForecastEngine.Build(Request([], 100m) with
        {
            RunId = "second",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Post-migration append",
            RecordedAtUtc = Recorded.AddDays(1)
        });
        await store.AppendAsync(second);
        if (restoreLegacy)
            File.Move(legacyPath + ".migrated", legacyPath);
        await store.InitializeAsync();
        (await store.GetHistoryAsync(Scope)).Should().BeEquivalentTo([first, second], options => options.WithStrictOrdering());
        (await File.ReadAllBytesAsync(legacyPath + ".migrated")).Should().Equal(LegacyStateBytes(first));
    }

    [Theory]
    [InlineData("global-corrupt")]
    [InlineData("baseline-corrupt")]
    [InlineData("bootstrap")]
    [InlineData("bootstrap-conflict")]
    [InlineData("baseline-only-loss")]
    [InlineData("baseline-only-empty-legacy")]
    [InlineData("lost-index-and-scope")]
    public async Task Store_PerScopeMigrationEvidencePreservesIsolationAndRecovery(string scenario)
    {
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var otherScope = Scope with { AccountId = "account-b" };
        var other = AccountCashForecastEngine.Build(OtherScopeRequest(otherScope, "other-first"));
        Directory.CreateDirectory(StoreDirectory);
        var legacyPath = Path.Combine(StoreDirectory, "snapshots.json");
        await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes(first, other));
        var markerPath = Path.Combine(StoreDirectory, "initialized");
        await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var baselineDirectory = Path.Combine(StoreDirectory, "migration-baselines");
        var baselinePath = Path.Combine(baselineDirectory, FileAccountCashForecastStore.ScopeFileName(Scope) + ".json");
        var baseline = await File.ReadAllBytesAsync(baselinePath);
        var indexPath = Path.Combine(StoreDirectory, "scope-index.json");
        var index = await File.ReadAllBytesAsync(indexPath);
        var complete = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
        var otherComplete = await File.ReadAllBytesAsync(ScopeStatePath(otherScope));
        if (scenario == "lost-index-and-scope")
        {
            var second = AccountCashForecastEngine.Build(Request([], 100m) with
            {
                RunId = "second",
                PreviousSnapshotId = first.SnapshotId,
                CorrectionRationale = "Retained later activity",
                RecordedAtUtc = Recorded.AddDays(1)
            });
            await store.AppendAsync(second);
            var later = await File.ReadAllBytesAsync(ScopeStatePath(Scope));
            File.Move(legacyPath + ".migrated", legacyPath);
            File.Delete(indexPath);
            File.Delete(ScopeStatePath(Scope));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
            File.Exists(indexPath).Should().BeFalse();
            File.Exists(ScopeStatePath(Scope)).Should().BeFalse();
            File.Exists(legacyPath).Should().BeTrue();
            await File.WriteAllBytesAsync(ScopeStatePath(Scope), later);
            await File.WriteAllBytesAsync(indexPath, index);
            await store.InitializeAsync();
            (await store.GetHistoryAsync(Scope)).Should().HaveCount(2);
            return;
        }
        if (scenario.StartsWith("bootstrap", StringComparison.Ordinal))
        {
            Directory.Delete(baselineDirectory, recursive: true);
            if (scenario == "bootstrap-conflict")
            {
                var replacementRoot = Path.Combine(_dataRoot, "replacement");
                var replacement = new FileAccountCashForecastStore(replacementRoot);
                await replacement.InitializeAsync();
                await replacement.AppendAsync(AccountCashForecastEngine.Build(Request([], 101m)));
                File.Copy(Path.Combine(replacementRoot, "asset-operations", "account-cash-forecasts", "scopes",
                    FileAccountCashForecastStore.ScopeFileName(Scope) + ".json"), ScopeStatePath(Scope), overwrite: true);
                await Assert.ThrowsAsync<InvalidDataException>(() => store.GetHistoryAsync(Scope));
                File.Exists(baselinePath).Should().BeFalse();
                return;
            }
            (await store.GetHistoryAsync(Scope)).Should().ContainSingle();
            (await File.ReadAllBytesAsync(baselinePath)).Should().Equal(baseline);
        }
        if (scenario == "baseline-corrupt")
        {
            await File.WriteAllTextAsync(baselinePath, "{}");
            await Assert.ThrowsAsync<InvalidDataException>(() => store.GetHistoryAsync(Scope));
            (await store.GetHistoryAsync(otherScope)).Should().ContainSingle();
            await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
            return;
        }
        if (scenario.StartsWith("baseline-only", StringComparison.Ordinal))
        {
            File.Delete(legacyPath + ".migrated");
            File.Delete(markerPath);
            File.Delete(indexPath);
            Directory.Delete(Path.Combine(StoreDirectory, "scopes"), recursive: true);
            if (scenario == "baseline-only-empty-legacy")
            {
                await File.WriteAllBytesAsync(legacyPath, LegacyStateBytes());
                await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
                File.Delete(legacyPath);
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializeAsync());
            }
            File.Exists(markerPath).Should().BeFalse();
            File.Exists(indexPath).Should().BeFalse();
            Directory.CreateDirectory(Path.Combine(StoreDirectory, "scopes"));
            await File.WriteAllBytesAsync(ScopeStatePath(Scope), complete);
            await File.WriteAllBytesAsync(ScopeStatePath(otherScope), otherComplete);
            await File.WriteAllBytesAsync(indexPath, index);
            await File.WriteAllTextAsync(markerPath, "meridian-account-cash-forecast-v1");
            await store.InitializeAsync();
        }
        else
        {
            // A warm scoped read must not open or validate the global migrated artifact.
            await File.WriteAllTextAsync(legacyPath + ".migrated", "{}");
        }
        (await store.GetHistoryAsync(Scope)).Should().ContainSingle().Which.Should().BeEquivalentTo(first);
        if (scenario != "bootstrap")
            (await store.GetHistoryAsync(otherScope)).Should().ContainSingle();
        await store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m) with
        {
            RunId = "later",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Post-migration activity",
            RecordedAtUtc = Recorded.AddDays(1)
        }));
        (await store.GetHistoryAsync(Scope)).Should().HaveCount(2);
        if (!scenario.StartsWith("baseline-only", StringComparison.Ordinal))
            await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
    }

    [Theory]
    [InlineData("read")]
    [InlineData("provision")]
    [InlineData("append")]
    public async Task Store_InterruptedFirstRegistrationIsCompletedOnNextUse(string use)
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        await store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m)));
        var otherScope = Scope with { AccountId = "account-b" };
        var otherRequest = OtherScopeRequest(otherScope, "run-1");

        // A first commit writes the scope file before registering it. Simulate a crash in between by
        // retaining the other scope's committed file without its index entry.
        var separateRoot = Path.Combine(Path.GetTempPath(), "meridian-account-cash-tests", Guid.NewGuid().ToString("N"));
        var separate = new FileAccountCashForecastStore(separateRoot);
        await separate.InitializeAsync();
        var retainedOther = await separate.AppendAsync(AccountCashForecastEngine.Build(otherRequest));
        File.Copy(Path.Combine(separateRoot, "asset-operations", "account-cash-forecasts", "scopes", FileAccountCashForecastStore.ScopeFileName(otherScope) + ".json"), ScopeStatePath(otherScope));
        Directory.Delete(separateRoot, recursive: true);

        switch (use)
        {
            case "read":
                (await store.GetHistoryAsync(otherScope)).Should().ContainSingle().Which.Should().BeEquivalentTo(retainedOther);
                break;
            case "provision":
                await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
                break;
            default:
                await store.AppendAsync(AccountCashForecastEngine.Build(otherRequest with { RunId = "run-2", PreviousSnapshotId = retainedOther.SnapshotId, CorrectionRationale = "Restated closing", RecordedAtUtc = Recorded.AddHours(1) }));
                break;
        }

        var reopened = new FileAccountCashForecastStore(_dataRoot);
        (await reopened.GetHistoryAsync(otherScope)).Should().HaveCount(use == "append" ? 2 : 1).And.Subject.First().Should().BeEquivalentTo(retainedOther);
        (await reopened.GetHistoryAsync(Scope)).Should().ContainSingle();
        await new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        File.Delete(ScopeStatePath(otherScope));
        var deleted = () => reopened.GetHistoryAsync(otherScope);
        await deleted.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Store_UnregisteredScopeFileThatDoesNotNameItsOwnScopeIsRefused()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        await store.AppendAsync(AccountCashForecastEngine.Build(Request([], 100m)));
        var otherScope = Scope with { AccountId = "account-b" };
        File.Copy(ScopeStatePath(Scope), ScopeStatePath(otherScope));

        var read = () => store.GetHistoryAsync(otherScope);
        await read.Should().ThrowAsync<InvalidDataException>();
        var append = () => store.AppendAsync(AccountCashForecastEngine.Build(OtherScopeRequest(otherScope, "run-1")));
        await append.Should().ThrowAsync<InvalidDataException>();
        var reinitialize = () => new FileAccountCashForecastStore(_dataRoot).InitializeAsync();
        await reinitialize.Should().ThrowAsync<InvalidDataException>();
        (await store.GetHistoryAsync(Scope)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("reused-boundary")]
    [InlineData("missing-security")]
    public async Task Store_LegacyInvalidCertificationFailsReplayWithoutRewritingRetainedEvidence(string defect)
    {
        var request = defect == "reused-boundary" ? SingleDayRequest() : Request(
            [Flow("coupon", "prediction", AccountCashFlowStatus.Expected, 25m) with { SecurityId = Guid.NewGuid() },
             Flow("coupon", "statement", AccountCashFlowStatus.Actual, 25m)], 125m);
        if (defect == "reused-boundary")
            request = request with { ClosingCash = request.OpeningCash };
        var blocked = AccountCashForecastEngine.Build(request);
        blocked.IsCertified.Should().BeFalse();
        // Earlier v1 snapshots could retain a certification with these exact source inputs.
        // Keep that receipt intact and require current replay to refuse its former conclusion.
        var legacy = blocked with
        {
            IsCertified = true,
            Blockers = [],
            ForecastLadder = PortfolioCashLadderEngine.BuildFromRetainedContributions(
                request.PeriodStart, request.PeriodEnd, request.Scope.BaseCurrency, blocked.OpeningBaseCash!.Value,
                blocked.ForecastLadder.Contributions, request.MinimumCashThreshold, request.BucketDays, request.RecordedAtUtc, [])
        };
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        await store.AppendAsync(legacy);
        var statePath = ScopeStatePath(Scope);
        var retainedBytes = await File.ReadAllBytesAsync(statePath);
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));

        var replay = () => restarted.GetHistoryAsync(Scope);
        await replay.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("Retained account cash forecast failed exact scope or deterministic replay validation.");
        (await File.ReadAllBytesAsync(statePath)).Should().Equal(retainedBytes);
        (await new FileAccountCashForecastStore(_dataRoot).GetHistoryAsync(Scope))
            .Should().ContainSingle().Which.IsCertified.Should().BeTrue();
    }

    [Fact]
    public async Task Store_ConcurrentIndependentInstancesRetainBothAccounts()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var first = AccountCashForecastEngine.Build(Request([], 100m));
        var otherScope = Scope with { AccountId = "account-b" };
        var otherRequest = Request([], 100m) with { Scope = otherScope };
        var second = AccountCashForecastEngine.Build(otherRequest with
        {
            OpeningCash = otherRequest.OpeningCash! with { AccountId = otherScope.AccountId },
            ClosingCash = otherRequest.ClosingCash! with { AccountId = otherScope.AccountId }
        });
        await Task.WhenAll(store.AppendAsync(first), new FileAccountCashForecastStore(_dataRoot).AppendAsync(second));
        (await store.GetHistoryAsync(Scope)).Should().ContainSingle();
        (await store.GetHistoryAsync(otherScope)).Should().ContainSingle();
    }

    [Fact]
    public async Task Store_ForeignOrStaleCorrectionPredecessorIsRejected()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var first = await service.CaptureAsync(Request([], 100m));
        await service.CaptureAsync(Request([], 100m) with { RunId = "second", PreviousSnapshotId = first.SnapshotId, CorrectionRationale = "Refresh source evidence." });
        var stale = () => service.CaptureAsync(Request([], 100m) with { RunId = "third", PreviousSnapshotId = first.SnapshotId, CorrectionRationale = "Stale client correction." });
        await stale.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("flow-id")]
    [InlineData("status")]
    public async Task Store_RetainedVersionCannotBeReboundToAnotherFlowIdentityOrStatus(string change)
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var original = Flow("coupon", "statement-v1", AccountCashFlowStatus.Actual, 25m);
        var first = await service.CaptureAsync(Request([original], 125m));
        var rebound = change == "flow-id"
            ? original with { FlowId = "different-coupon" }
            : Flow(original.FlowId, original.VersionId, AccountCashFlowStatus.Expected, original.Amount);
        var capture = () => service.CaptureAsync(Request([rebound], 125m) with
        {
            RunId = "rebound-run",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Attempt to rebind an existing source revision."
        });
        await capture.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("A retained source revision identity cannot be reused with changed flow content.");
        var history = await service.GetHistoryAsync(Scope);
        history.Should().ContainSingle();
        history[0].Inputs.Flows.Single().Should().Be(original);
    }

    [Fact]
    public async Task Store_OmittingAFlowDoesNotReleaseItsRetainedVersionIdentityAfterRestart()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var original = Flow("coupon", "statement-v1", AccountCashFlowStatus.Actual, 25m);
        var first = await service.CaptureAsync(Request([original], 125m));
        var omitted = await service.CaptureAsync(Request([], 100m) with
        {
            RunId = "omitted-run",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "The next selected run omits the flow."
        });
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));
        var changed = () => restarted.CaptureAsync(Request([original with { Amount = 26m }], 126m) with
        {
            RunId = "changed-reintroduction",
            PreviousSnapshotId = omitted.SnapshotId,
            CorrectionRationale = "Attempt to reintroduce changed content under the earlier source revision."
        });
        await changed.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("A retained source revision identity cannot be reused with changed flow content.");
        (await restarted.GetHistoryAsync(Scope)).Should().HaveCount(2);

        // Selection can return to the exact immutable revision after an intervening omitted run.
        var repeated = await restarted.CaptureAsync(Request([original], 125m) with
        {
            RunId = "unchanged-reintroduction",
            PreviousSnapshotId = omitted.SnapshotId,
            CorrectionRationale = "Reintroduce the unchanged retained source revision."
        });
        repeated.Inputs.Flows.Single().Should().Be(original);
        (await restarted.GetHistoryAsync(Scope)).Should().HaveCount(3);
    }

    [Fact]
    public async Task Store_OmittedPredictionRetainsSupersessionLineageSeparatelyFromObservedCashAfterRestart()
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var original = Flow("coupon", "prediction-v1", AccountCashFlowStatus.Expected, 25m);
        var actual = Flow("coupon", "statement-v1", AccountCashFlowStatus.Actual, 25m);
        var first = await service.CaptureAsync(Request([original, actual], 125m));
        var omitted = await service.CaptureAsync(Request([actual], 125m) with
        {
            RunId = "omitted-prediction",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Temporarily omit the prediction while retaining observed cash."
        });
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));
        var revised = Flow("coupon", "prediction-v2", AccountCashFlowStatus.Expected, 26m) with
        {
            SupersedesVersionId = original.VersionId
        };
        var corrected = await restarted.CaptureAsync(Request([revised, actual], 125m) with
        {
            RunId = "revised-prediction",
            PreviousSnapshotId = omitted.SnapshotId,
            CorrectionRationale = "The revised prediction supersedes its last retained source revision."
        });
        corrected.IsCertified.Should().BeTrue();
        corrected.Inputs.Flows.Should().Contain(revised).And.Contain(actual);
        var omittedAgain = await restarted.CaptureAsync(Request([actual], 125m) with
        {
            RunId = "omitted-revised-prediction",
            PreviousSnapshotId = corrected.SnapshotId,
            CorrectionRationale = "Temporarily omit the revised prediction."
        });
        var repeated = await restarted.CaptureAsync(Request([revised, actual], 125m) with
        {
            RunId = "unchanged-revised-prediction",
            PreviousSnapshotId = omittedAgain.SnapshotId,
            CorrectionRationale = "Reintroduce the unchanged revision with its original supersession link."
        });
        repeated.Inputs.Flows.Should().Contain(revised);
        var history = await restarted.GetHistoryAsync(Scope);
        history.Should().HaveCount(5);
        history[0].Inputs.Flows.Should().Contain(original);
        history[2].Inputs.Flows.Should().Contain(revised);
        history[4].Inputs.Flows.Should().Contain(revised);
    }

    [Theory]
    [InlineData(AccountCashFlowStatus.Expected, null)]
    [InlineData(AccountCashFlowStatus.Expected, "unrelated-revision")]
    [InlineData(AccountCashFlowStatus.Actual, null)]
    [InlineData(AccountCashFlowStatus.Actual, "unrelated-revision")]
    public async Task Store_OmittedFlowRevisionStillRequiresItsLastRetainedSupersessionLink(
        AccountCashFlowStatus status, string? supersedesVersionId)
    {
        var store = new FileAccountCashForecastStore(_dataRoot);
        await store.InitializeAsync();
        var service = new AccountCashForecastService(store);
        var original = Flow("coupon", "source-v1", status, 25m);
        var first = await service.CaptureAsync(Request([original], 125m));
        var omitted = await service.CaptureAsync(Request([], 100m) with
        {
            RunId = "omitted-flow",
            PreviousSnapshotId = first.SnapshotId,
            CorrectionRationale = "Temporarily omit the source flow."
        });
        var restarted = new AccountCashForecastService(new FileAccountCashForecastStore(_dataRoot));
        var revised = Flow("coupon", "source-v2", status, 26m) with { SupersedesVersionId = supersedesVersionId };
        var capture = () => restarted.CaptureAsync(Request([revised], 126m) with
        {
            RunId = "unlinked-revision",
            PreviousSnapshotId = omitted.SnapshotId,
            CorrectionRationale = "Attempt to replace an omitted revision without its correct source link."
        });
        await capture.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("A changed prediction or observation must link the prior retained source revision.");
        (await restarted.GetHistoryAsync(Scope)).Should().HaveCount(2);
    }

    private static AccountCashForecastRequestDto Request(IReadOnlyList<AccountCashFlowDto> flows, decimal closing) =>
        new("run-1", Scope, Start, End,
            new(Scope.AccountId, Scope.BookId, Start, 100m, "USD", true, Provenance("opening", AccountCashEvidenceRole.Observation, Start)),
            new(Scope.AccountId, Scope.BookId, End, closing, "USD", true, Provenance("closing", AccountCashEvidenceRole.Observation, End)),
            flows, [], Recorded);

    private static AccountCashForecastRequestDto SingleDayRequest()
    {
        var request = Request([], 100m);
        return request with
        {
            PeriodEnd = Start,
            ClosingCash = request.ClosingCash! with
            {
                AsOfDate = Start,
                Provenance = Provenance("independent-closing", AccountCashEvidenceRole.Observation, Start)
            }
        };
    }

    private static AccountCashFlowDto Flow(string id, string version, AccountCashFlowStatus status, decimal amount) =>
        new(id, version, Scope.AccountId, Scope.BookId, status, "Coupon", amount, "USD",
            Start.AddDays(1), Start.AddDays(2), Start.AddDays(4),
            Provenance(version, status == AccountCashFlowStatus.Actual ? AccountCashEvidenceRole.Observation : AccountCashEvidenceRole.Projection, Start.AddDays(1)));

    private static AccountCashFxConversionDto Fx(string currency, string baseCurrency, DateOnly date, decimal rate) =>
        new(currency, baseCurrency, date, rate, Provenance($"fx-{currency}-{baseCurrency}-{date}", AccountCashEvidenceRole.DeclaredFx, date));

    private static AccountCashProvenanceDto Provenance(string id, AccountCashEvidenceRole role, DateOnly date)
    {
        var source = role switch { AccountCashEvidenceRole.Projection => "AssetOperations", AccountCashEvidenceRole.DeclaredFx => "TreasuryFx", _ => "Custodian" };
        var hash = Sha256Digest.ComputeUtf8(id);
        var evidence = new RetainedEvidenceIdentityDto(id, $"https://evidence.example.test/{id}", hash, source, id,
            "Accepted", "independent-reviewer", Recorded.AddHours(-2), date, 1, Recorded.AddHours(-1), "retaining-operator", "AccountCash", id);
        return new(source, id, hash, role, evidence);
    }

    private static AccountCashForecastRequestDto OtherScopeRequest(AccountCashForecastScopeDto otherScope, string runId)
    {
        var request = Request([], 100m) with { Scope = otherScope, RunId = runId };
        return request with
        {
            OpeningCash = request.OpeningCash! with { AccountId = otherScope.AccountId },
            ClosingCash = request.ClosingCash! with { AccountId = otherScope.AccountId }
        };
    }

    /// <summary>Recomposes the pre-partition single-file envelope exactly as the previous layout wrote it.</summary>
    private static byte[] LegacyStateBytes(params AccountCashForecastSnapshotDto[] snapshots)
    {
        var hash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(snapshots, AccountCashForecastJsonContext.Default.AccountCashForecastSnapshotDtoArray));
        return JsonSerializer.SerializeToUtf8Bytes(new AccountCashForecastStoreEnvelope(1, hash, snapshots),
            AccountCashForecastStoreJsonContext.Default.AccountCashForecastStoreEnvelope);
    }

    private string StoreDirectory => Path.Combine(_dataRoot, "asset-operations", "account-cash-forecasts");
    private string ScopeStatePath(AccountCashForecastScopeDto scope)
        => Path.Combine(StoreDirectory, "scopes", FileAccountCashForecastStore.ScopeFileName(scope) + ".json");
    private string ScopeLockPath(AccountCashForecastScopeDto scope)
        => Path.Combine(StoreDirectory, "scopes", FileAccountCashForecastStore.ScopeFileName(scope) + ".lock");

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }
}

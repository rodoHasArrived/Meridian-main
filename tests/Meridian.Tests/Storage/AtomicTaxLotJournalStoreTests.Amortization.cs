using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Equivalency;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.Storage;

public sealed partial class AtomicTaxLotJournalStoreTests
{
    private static readonly DateOnly AmortAcquired = new(2025, 1, 1);
    private static readonly DateOnly AmortAsOf = new(2026, 1, 1);
    private static readonly LedgerAccount AmortAccount = new("Investment lots", LedgerAccountType.Asset);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CanonicalAmortization_ConstantYield_AgreesWithIndependentlyDiscountedCashFlows(bool premium)
    {
        // Independent annual cash-flow present value. Premium: 10/1.05 + 110/1.05^2;
        // discount: 100/1.05^2. First-year basis is price*1.05 less the first coupon.
        var coupon = premium ? 10m : 0m;
        var price = decimal.Round(coupon / 1.05m + (100m + coupon) / (1.05m * 1.05m),
            12, MidpointRounding.ToEven);
        var expected = decimal.Round(price * 1.05m - coupon, 12, MidpointRounding.ToEven);
        var instruction = AmortPureInstruction(price, coupon, BondAmortizationMethod.ConstantYield, 0.05m);

        var result = OpenLotAmortization.Project(instruction);

        result.TransactionCostBasis.Should().Be(expected);
        result.FunctionalCostBasis.Should().Be(decimal.Round(expected * 1.1m, 12, MidpointRounding.ToEven));
        result.FunctionalMovement.Should().Be(result.FunctionalCostBasis - instruction.ExpectedLot.OpenFunctionalCostBasis);
        result.TransactionMovement.Should().BeApproximately(premium ? -4.535147392290m : 4.535147392290m, 0.000000000001m);
    }

    [Fact]
    public void CanonicalAmortization_RejectsMissingTermsUnsupportedMethodStaleEvidenceAndInconsistentYield()
    {
        var instruction = AmortPureInstruction(110m, 10m, BondAmortizationMethod.StraightLine, null);
        var invalid = new[]
        {
            instruction with { Security = instruction.Security with { CommonTerms = JsonSerializer.SerializeToElement(new { }) } },
            instruction with { SecurityEvidence = instruction.SecurityEvidence with { EvidenceVersion = 2 } },
            instruction with { SecurityEvidence = instruction.SecurityEvidence with { ContentHashSha256 = new string('f', 64) } },
            instruction with { ExpectedLot = instruction.ExpectedLot with { Acquisition = instruction.ExpectedLot.Acquisition with
            { FaceValueTerms = instruction.ExpectedLot.Acquisition.FaceValueTerms! with { AmortizationMethod = BondAmortizationMethod.AuctionRate } } } },
            instruction with { ExpectedLot = instruction.ExpectedLot with { Acquisition = instruction.ExpectedLot.Acquisition with
            { FaceValueTerms = new(100m, 1m, BondAmortizationMethod.ConstantYield, 0.05m) } } }
        };
        foreach (var item in invalid)
        {
            var act = () => OpenLotAmortization.Project(item);
            act.Should().Throw<ArgumentException>();
        }
    }

    [Fact]
    public void CanonicalAmortization_RoundsCumulativeTargetsWithoutAccumulatingRoundedPeriodDeltas()
    {
        var instruction = AmortPureInstruction(110m, 10m, BondAmortizationMethod.StraightLine, null)
            with
        { AsOfDate = new DateOnly(2025, 5, 1) };
        var first = OpenLotAmortization.Project(instruction);
        first.TransactionCostBasis.Should().Be(108.333333333333m);
        first.FunctionalCostBasis.Should().Be(119.166666666666m);
        var next = instruction with
        {
            AsOfDate = new DateOnly(2025, 9, 1),
            ExpectedLot = instruction.ExpectedLot with
            { OpenTransactionCostBasis = first.TransactionCostBasis, OpenFunctionalCostBasis = first.FunctionalCostBasis, Version = 2 }
        };
        var second = OpenLotAmortization.Project(next);
        second.TransactionCostBasis.Should().Be(106.666666666667m);
        second.FunctionalCostBasis.Should().Be(117.333333333334m);
        (first.FunctionalMovement + second.FunctionalMovement).Should().Be(second.FunctionalCostBasis - instruction.ExpectedLot.OpenFunctionalCostBasis);
        next.ExpectedLot.Acquisition.Should().BeEquivalentTo(instruction.ExpectedLot.Acquisition);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_PartialPremium_ReloadReplayAndJournalMovementTie()
        => await AssertAmortRoundTripAsync(premium: true);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_PartialDiscount_ReloadReplayAndJournalMovementTie()
        => await AssertAmortRoundTripAsync(premium: false);

    private static async Task AssertAmortRoundTripAsync(bool premium)
    {
        await using var fixture = await AmortFixture.CreateAsync(premium);
        var command = fixture.Command();
        var before = command.Amortization!.ExpectedLot;
        var result = await fixture.Store.AppendAssetPostingAsync(command);
        var reloaded = (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot();

        result.IsExactReplay.Should().BeFalse();
        result.Mutations.Should().ContainSingle();
        var mutation = result.Mutations.Single();
        mutation.MutationKind.Should().Be(AtomicTaxLotMutationKind.Amortization);
        mutation.QuantityDelta.Should().Be(0m);
        mutation.ExpectedVersion.Should().Be(before.Version);
        mutation.ResultVersion.Should().Be(before.Version + 1);
        mutation.RetainedEvidence.Should().Contain(command.Amortization.SecurityEvidence);
        reloaded.OpenQuantity.Should().Be(6_000m);
        reloaded.OpenTransactionCostBasis.Should().Be(premium ? 6_300m : 5_700m);
        reloaded.OpenFunctionalCostBasis.Should().Be(premium ? 6_930m : 6_270m);
        reloaded.Acquisition.Should().BeEquivalentTo(before.Acquisition);
        reloaded.Acquisition.AcquisitionFxRateToFunctional.Should().Be(1.1m);
        var assetMovement = result.Journal.Entry.Lines.Where(line => line.Account == AmortAccount)
            .Sum(line => line.Debit - line.Credit);
        assetMovement.Should().Be(reloaded.OpenFunctionalCostBasis - before.OpenFunctionalCostBasis);
        mutation.CostBasis.Should().Be(Math.Abs(assetMovement));
        var retained = (await fixture.Restart().GetAtomicTaxLotPostingAsync(command.MutationBatchId))!;
        JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(retained.Mutations.Single().LotAfter.BasisAdjustment!.Amortization),
            JsonSerializer.SerializeToElement(command.Amortization)).Should().BeTrue();

        var changedInstruction = command.Amortization! with { ExpectedBookPositionVersion = 2 };
        var changedReplay = (command with
        {
            Amortization = changedInstruction,
            Journal = command.Journal with
            { PostingCommand = command.Journal.PostingCommand! with { LotAmortization = changedInstruction } }
        }).WithComputedFingerprint();
        var collide = () => fixture.Restart().AppendAssetPostingAsync(changedReplay);
        await collide.Should().ThrowAsync<LedgerValidationException>().WithMessage("*identity collision*");

        // Exact retry remains recoverable even after the period is locked.
        await fixture.LockPeriodAsync();
        await fixture.Securities.UpsertProjectionAsync(fixture.Security with { Version = 2 });
        var replay = await fixture.Restart().AppendAssetPostingAsync(command);
        replay.IsExactReplay.Should().BeTrue();
        replay.Mutations.Single().MutationRecordId.Should().Be(mutation.MutationRecordId);
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().ContainSingle();
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().Version.Should().Be(before.Version + 1);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_LaterFifoDisposalRelievesAmortizedBasisAndReportingCertifiesIt()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var amortized = (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single();
        amortized.ToOpenLot().OpenFunctionalCostBasis.Should().Be(6_930m,
            "the premium lot carries its amortized basis, not quantity times acquisition unit cost");
        (amortized.OpenQuantity * amortized.UnitCost).Should().NotBe(6_930m);

        // A third of the remaining face relieves a third of the amortized basis.
        var partial = await fixture.CurrentBasisDisposalAsync(20m, new DateOnly(2026, 2, 1), "amort-current-partial");
        partial.Relief.FunctionalCostBasis.Should().Be(2_310m);
        partial.Relief.TransactionCostBasis.Should().Be(2_100m);
        var posted = await fixture.Store.AppendAssetPostingAsync(partial.Command);
        posted.Mutations.Single().CostBasis.Should().Be(2_310m);
        var remaining = (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot();
        remaining.OpenFunctionalCostBasis.Should().Be(4_620m);
        remaining.OpenTransactionCostBasis.Should().Be(4_200m);
        remaining.Acquisition.Should().BeEquivalentTo(amortized.ToOpenLot().Acquisition);
        (await fixture.Restart().AppendAssetPostingAsync(partial.Command)).IsExactReplay.Should().BeTrue();

        // Closing relieves exactly the amortized basis that remains.
        var closing = await fixture.CurrentBasisDisposalAsync(40m, new DateOnly(2026, 3, 1), "amort-current-closing");
        closing.Relief.FunctionalCostBasis.Should().Be(4_620m);
        await fixture.Store.AppendAssetPostingAsync(closing.Command);
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Should().BeEmpty();

        var journals = (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId))
            .ToDictionary(static item => item.Entry.JournalEntryId, static item => item.Entry);
        var history = await fixture.Store.GetTaxLotDisposalHistoryAsync(fixture.BookId,
            [partial.Command.Journal.Entry.JournalEntryId, closing.Command.Journal.Entry.JournalEntryId]);
        foreach (var (command, relief) in new[] { partial, closing })
        {
            var record = history.Single(item => item.MutationBatchId == command.MutationBatchId);
            CanonicalDisposalHistoryProjector.Project(record, journals[command.Journal.Entry.JournalEntryId],
                fixture.BookId, "USD").CostBasis.Should().Be(relief.FunctionalCostBasis);
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_AfterPartialDisposals_ContinuesAndReportsCurrentBasis()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var first = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var partial = await fixture.CurrentBasisDisposalAsync(20m, new DateOnly(2026, 2, 1), "amort-continue-first");
        await fixture.Store.AppendAssetPostingAsync(partial.Command);
        var second = await fixture.CurrentBasisDisposalAsync(10m, new DateOnly(2026, 2, 15), "amort-continue-second");
        await fixture.Store.AppendAssetPostingAsync(second.Command);
        var survivor = (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single();
        survivor.BasisAdjustment!.Reason.Should().Be(OpenLotBasisAdjustmentReasons.DisposalRelief);
        survivor.ToOpenLot().OpenTransactionCostBasis.Should().Be(3_150m);
        survivor.ToOpenLot().OpenFunctionalCostBasis.Should().Be(3_465m);

        var next = fixture.Command(expectedLot: survivor.ToOpenLot(), asOf: new DateOnly(2026, 3, 1));
        var posted = await fixture.Restart().AppendAssetPostingAsync(next);
        var amortized = posted.MutatedLots.Single().ToOpenLot();
        // Fourteen of twenty-four 30/360 months have elapsed: 3,300 - 300 * 14 / 24.
        amortized.OpenTransactionCostBasis.Should().Be(3_125m);
        amortized.OpenFunctionalCostBasis.Should().Be(3_437.5m);
        amortized.OpenQuantity.Should().Be(3_000m);
        amortized.Acquisition.Should().BeEquivalentTo(first.MutatedLots.Single().Acquisition);
        (await fixture.Restart().AppendAssetPostingAsync(next)).IsExactReplay.Should().BeTrue();

        var closing = await fixture.CurrentBasisDisposalAsync(30m, new DateOnly(2026, 4, 1), "amort-continue-closing");
        closing.Relief.TransactionCostBasis.Should().Be(3_125m);
        closing.Relief.FunctionalCostBasis.Should().Be(3_437.5m);
        var closed = await fixture.Store.AppendAssetPostingAsync(closing.Command);
        var history = (await fixture.Store.GetTaxLotDisposalHistoryAsync(fixture.BookId,
            [closed.Journal.Entry.JournalEntryId])).Single();
        CanonicalDisposalHistoryProjector.Project(history, closed.Journal.Entry, fixture.BookId, "USD")
            .CostBasis.Should().Be(3_437.5m);
        (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Should().BeEmpty();
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(5);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_AfterPartialDisposal_ReversalRestoresReliefAndApprovedRebookContinues()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: false);
        await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var partial = await fixture.CurrentBasisDisposalAsync(20m, new DateOnly(2026, 2, 1), "amort-rebook-partial");
        var disposed = await fixture.Store.AppendAssetPostingAsync(partial.Command);
        var survivor = disposed.MutatedLots.Single();
        var date = new DateOnly(2026, 4, 1);
        var next = fixture.Command(expectedLot: survivor.ToOpenLot(), asOf: date);
        var posted = await fixture.Restart().AppendAssetPostingAsync(next);
        posted.MutatedLots.Single().ToOpenLot().OpenTransactionCostBasis.Should().Be(3_850m);
        posted.MutatedLots.Single().ToOpenLot().OpenFunctionalCostBasis.Should().Be(4_235m);
        var reversal = fixture.Reverse(posted);
        var reversed = await fixture.Restart().AppendAssetPostingAsync(reversal);
        var restored = reversed.MutatedLots.Single();
        restored.BasisAdjustment.Should().BeEquivalentTo(survivor.BasisAdjustment);
        restored.ToOpenLot().OpenTransactionCostBasis.Should().Be(3_800m);
        restored.ToOpenLot().OpenFunctionalCostBasis.Should().Be(4_180m);
        await AssertAmortizationRefusedAsync(fixture,
            fixture.Command(expectedLot: restored.ToOpenLot(), asOf: date), restored, journalCount: 4);

        var rebook = fixture.Command(expectedLot: restored.ToOpenLot(), asOf: date, corrects: reversed);
        var rebooked = await fixture.Restart().AppendAssetPostingAsync(rebook);
        rebooked.MutatedLots.Single().ToOpenLot().OpenTransactionCostBasis.Should().Be(3_850m);
        rebooked.MutatedLots.Single().ToOpenLot().OpenFunctionalCostBasis.Should().Be(4_235m);
        rebooked.MutatedLots.Single().Acquisition.Should().BeEquivalentTo(survivor.Acquisition);
        (await fixture.Restart().AppendAssetPostingAsync(reversal)).IsExactReplay.Should().BeTrue();
        (await fixture.Restart().AppendAssetPostingAsync(rebook)).IsExactReplay.Should().BeTrue();
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(5);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_AfterPartialDisposal_RequiresExactRetainedBasisHistory()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var partial = await fixture.CurrentBasisDisposalAsync(20m, new DateOnly(2026, 2, 1), "amort-history-partial");
        var receipt = await fixture.Store.AppendAssetPostingAsync(partial.Command);
        var current = receipt.MutatedLots.Single();
        var mutation = receipt.Mutations.Single();
        var before = mutation.LotBefore!;
        var date = new DateOnly(2026, 4, 1);
        foreach (var invalid in new AtomicTaxLotJournalResult?[]
        {
            null,
            receipt with { MutationBatchId = Guid.NewGuid() },
            receipt with { ReliefMethod = "AverageCost" },
            receipt with { Mutations = [] },
            receipt with { Mutations = [mutation, mutation] },
            receipt with { Mutations = [mutation with { LotBefore = null }] },
            receipt with { Mutations = [mutation with { ResultVersion = mutation.ResultVersion + 1 }] },
            receipt with { Mutations = [mutation with { CostBasis = mutation.CostBasis + 1m }] },
            receipt with { Mutations = [mutation with { LotBefore = before with { LedgerBookId = Guid.NewGuid() } }] },
            receipt with { Mutations = [mutation with { LotAfter = current with { OpenQuantity = current.OpenQuantity + 1m } }] },
            receipt with { Mutations = [mutation with { LotBefore = before with
                { BasisAdjustment = before.BasisAdjustment! with { Reason = OpenLotBasisAdjustmentReasons.AverageCostRedistribution } } }] }
        })
        {
            var validate = () => PostgresLedgerJournalStore.ValidateAmortizationBasisHistoryAsync(current, date,
                _ => Task.FromResult(invalid));
            await validate.Should().ThrowAsync<LedgerValidationException>();
        }
        var repeatPeriod = () => PostgresLedgerJournalStore.ValidateAmortizationBasisHistoryAsync(current, AmortAsOf,
            _ => Task.FromResult<AtomicTaxLotJournalResult?>(receipt));
        await repeatPeriod.Should().ThrowAsync<LedgerValidationException>().WithMessage("*later period*");
        await AssertAmortizationRefusedAsync(fixture,
            fixture.Command(expectedLot: current.ToOpenLot(), asOf: new DateOnly(2026, 1, 15)), current, journalCount: 2);
        (await fixture.Store.GetAtomicTaxLotPostingAsync(receipt.MutationBatchId))!.Mutations
            .Should().BeEquivalentTo(receipt.Mutations, options => AmortizationSnapshotOptions(options));
        await fixture.Restart().AppendAssetPostingAsync(fixture.Command(expectedLot: current.ToOpenLot(), asOf: date));
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(3);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReferenceChangesAndLockedPeriod_LeaveNoJournalOrMutation()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        await fixture.Securities.UpsertProjectionAsync(fixture.Security with { Version = 2 });
        var stale = () => fixture.Store.AppendAssetPostingAsync(command);
        await stale.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*stale*");
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
        (await fixture.Store.GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot().Should().BeEquivalentTo(command.Amortization!.ExpectedLot);

        // Keep the closed-period refusal independent of the stale-reference scenario: projection
        // versions are monotonic, so writing the original v1 definition cannot reset v2 evidence.
        await using var lockedFixture = await AmortFixture.CreateAsync(premium: true);
        await lockedFixture.LockPeriodAsync();
        var lockedCommand = lockedFixture.Command();
        var locked = () => lockedFixture.Store.AppendAssetPostingAsync(lockedCommand);
        await locked.Should().ThrowAsync<LedgerValidationException>().WithMessage("*closed*");
        (await lockedFixture.Store.GetByPeriodAsync(lockedFixture.Period.PeriodId)).Should().BeEmpty();
        (await lockedFixture.Store.GetAtomicTaxLotPostingAsync(lockedCommand.MutationBatchId)).Should().BeNull();
        (await lockedFixture.Store.ListOpenTaxLotsAsync(lockedFixture.BookId, AmortAccount)).Single().ToOpenLot()
            .Should().BeEquivalentTo(lockedCommand.Amortization!.ExpectedLot);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_LaterMutationFailure_RollsBackJournalBasisEvidenceAndSupportsRetry()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var injection = connection.CreateCommand();
        injection.CommandText = $"""
            create function "{fixture.Options.SchemaName}".reject_test_amortization() returns trigger
            language plpgsql as $$ begin raise exception 'injected amortization mutation failure'; end $$;
            create trigger reject_test_amortization before insert on "{fixture.Options.SchemaName}".tax_lot_mutations
            for each row when (new.mutation_kind = 'Amortization')
            execute function "{fixture.Options.SchemaName}".reject_test_amortization();
            """;
        await injection.ExecuteNonQueryAsync();
        var fail = () => fixture.Store.AppendAssetPostingAsync(command);
        await fail.Should().ThrowAsync<PostgresException>().WithMessage("*injected amortization mutation failure*");
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
        (await fixture.Store.GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot().Should().BeEquivalentTo(command.Amortization!.ExpectedLot);
        injection.CommandText = $"drop trigger reject_test_amortization on \"{fixture.Options.SchemaName}\".tax_lot_mutations";
        await injection.ExecuteNonQueryAsync();
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ConcurrentReviewedCommands_CommitOnceAndRejectStaleLot()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var first = fixture.Command();
        var second = fixture.Command();
        async Task<bool> AttemptAsync(AtomicTaxLotJournalCommand command)
        {
            try
            { await fixture.Restart().AppendAssetPostingAsync(command); return true; }
            catch (LedgerValidationException) { return false; }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure) { return false; }
        }
        var outcomes = await Task.WhenAll(AttemptAsync(first), AttemptAsync(second));
        outcomes.Count(value => value).Should().Be(1);
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().ContainSingle();
        var loser = outcomes[0] ? second : first;
        var stale = () => fixture.Restart().AppendAssetPostingAsync(loser);
        await stale.Should().ThrowAsync<LedgerValidationException>().WithMessage("*lot version or carrying basis changed*");
        (await fixture.Store.GetAtomicTaxLotPostingAsync(loser.MutationBatchId)).Should().BeNull();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_BalancedJournalWithWrongCarryingMovement_RollsBackAllWrites()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command(amountOffset: 1m);
        var fail = () => fixture.Store.AppendAssetPostingAsync(command);
        await fail.Should().ThrowAsync<LedgerValidationException>();
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
        (await fixture.Store.GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot().Should().BeEquivalentTo(command.Amortization!.ExpectedLot);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ChangedAcquisitionCurrencyFxOrTransactionMovement_LeavesNoWrites()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        var entry = command.Journal.Entry;
        var substitutions = new (string Currency, decimal FxRate, decimal TransactionOffset)[]
        {
            ("USD", 1m, 0m),
            ("EUR", 1m, 0m),
            ("EUR", 1.1m, 0.001m)
        };
        foreach (var substitution in substitutions)
        {
            // Each replacement still balances and satisfies the ordinary leg conversion
            // tolerance. Canonical amortization must bind the original acquisition evidence.
            var lines = entry.Lines.Select(line =>
            {
                var amount = (line.Debit + line.Credit) / substitution.FxRate + substitution.TransactionOffset;
                return new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp, line.Account,
                    line.Debit, line.Credit, line.Description, line.Dimensions,
                    new LedgerEntryCurrency(substitution.Currency, "USD", line.Debit > 0m ? amount : 0m,
                        line.Credit > 0m ? amount : 0m, substitution.FxRate));
            }).ToArray();
            var changed = (command with
            {
                Journal = command.Journal with
                {
                    Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, lines, entry.Metadata)
                }
            }).WithComputedFingerprint();
            var post = () => fixture.Restart().AppendAssetPostingAsync(changed);

            await post.Should().ThrowAsync<LedgerValidationException>();
            (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
            (await fixture.Store.GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
            (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot()
                .Should().BeEquivalentTo(command.Amortization!.ExpectedLot);
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ChangedBookPositionVersion_RequiresFreshReviewedInputs()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        await fixture.AdvancePositionAsync();
        var stale = () => fixture.Restart().AppendAssetPostingAsync(command);
        await stale.Should().ThrowAsync<LedgerValidationException>().WithMessage("*book-position version*stale*");
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
        (await fixture.Store.GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_MissingOrUnknownCalculationVersion_RefusesNewPostingWithoutMutation()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        foreach (var version in new string?[] { null, "unknown-amortization-model" })
        {
            var instruction = command.Amortization! with { CalculationVersion = version };
            var invalid = command with
            {
                Amortization = instruction,
                Journal = command.Journal with
                { PostingCommand = command.Journal.PostingCommand! with { LotAmortization = instruction } }
            };
            // Historical v1 still has a valid canonical fingerprint. Unknown versions fail
            // command normalization before fingerprint calculation or database access.
            if (version is null)
                invalid = invalid.WithComputedFingerprint();
            var post = () => fixture.Restart().AppendAssetPostingAsync(invalid);
            await post.Should().ThrowAsync<LedgerValidationException>().WithMessage(version is null
                ? "New amortization postings require a fresh preview using the current calculation version."
                : "Amortization calculation version is unsupported.");
            await AssertAmortizationUnchangedAsync(fixture, command);
        }
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_AliasInsertedAfterPreviewWithUnchangedSecurityVersion_RefusesPosting()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        var at = new DateTimeOffset(AmortAsOf.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
        await fixture.Securities.UpsertAliasAsync(new(Guid.NewGuid(), fixture.Security.SecurityId,
            "Ticker", "AMORT-UPDATED", null, SecurityAliasScope.Operations, "Reviewed alias addition",
            "reference-reviewer", at, at, null, true));
        var current = (await fixture.Securities.GetProjectionAsync(fixture.Security.SecurityId))!;
        current.Version.Should().Be(command.Amortization!.Security.Version);
        OpenLotAmortization.SecurityHash(current).Should().NotBe(OpenLotAmortization.SecurityHash(command.Amortization.Security));

        var post = () => fixture.Restart().AppendAssetPostingAsync(command);
        await post.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master*stale*");
        await AssertAmortizationUnchangedAsync(fixture, command);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_RequiresExplicitGovernedSourceAndExactReviewedInstruction()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        var posting = command.Journal.PostingCommand!;
        var legacy = posting with
        {
            SourceEventType = null,
            BookContext = null,
            BookPositionId = null,
            EconomicEvent = null,
            ProjectionLineage = null,
            RulePackReference = null,
            Evidence = [],
            LotAmortization = null
        };
        var eventOnly = posting.Evidence.Where(item => item.SubjectType == AssetAccountingEvidenceSubjects.Event).ToArray();
        var incomeType = AssetAccountingEventTypeNames.For(AssetAccountingEventKindDto.Income);
        AccountingPostingCommandDto?[] variants =
        [
            null,
            legacy,
            legacy with { SourceEventType = "" },
            legacy with { SourceEventType = "  " },
            legacy with { SourceEventType = "LegacyAmortization" },
            legacy with { SourceEventType = "AssetAccounting.Unknown" },
            posting with
            {
                SourceEventType = incomeType, LotAmortization = null, Evidence = eventOnly,
                EconomicEvent = posting.EconomicEvent! with { EventType = incomeType }
            },
            posting with { LotAmortization = null, Evidence = eventOnly },
            posting with { LotAmortization = command.Amortization! with { ExpectedBookPositionVersion = 2 } }
        ];
        // Even hosts permitting legacy generic journal writes must require the complete
        // governed instruction for amortization. Every variant is otherwise normalizable.
        var compatibilityStore = new PostgresLedgerJournalStore(new LedgerJournalStoreOptions
        { ConnectionString = fixture.Options.ConnectionString, SchemaName = fixture.Options.SchemaName },
            postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        foreach (var changed in variants)
        {
            var invalid = (command with { Journal = command.Journal with { PostingCommand = changed } }).WithComputedFingerprint();
            var post = () => compatibilityStore.AppendAssetPostingAsync(invalid);
            await post.Should().ThrowAsync<LedgerValidationException>()
                .WithMessage("The governed journal must retain the exact reviewed canonical amortization inputs.");
            await AssertAmortizationUnchangedAsync(fixture, command);
        }

        var missingAtomicInstruction = (command with { Amortization = null }).WithComputedFingerprint();
        var missing = () => fixture.Restart().AppendAssetPostingAsync(missingAtomicInstruction);
        await missing.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("Atomic amortization requires retained reviewed lot and Security Master inputs.");
        await AssertAmortizationUnchangedAsync(fixture, command);
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeFalse();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_RequiresExactAcquisitionAndSecurityEvidenceAtBothBoundaries()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var command = fixture.Command();
        var posting = command.Journal.PostingCommand!;
        foreach (var reviewed in command.Amortization!.ExpectedLot.Acquisition.Evidence.Append(command.Amortization.SecurityEvidence))
        {
            AtomicTaxLotJournalCommand[] variants =
            [
                command with { RetainedEvidence = command.RetainedEvidence.Where(item => item.EvidenceId != reviewed.EvidenceId).ToArray() },
                command with { RetainedEvidence = command.RetainedEvidence.Select(item => item.EvidenceId == reviewed.EvidenceId
                    ? item with { ContentHashSha256 = new string('f', 64) } : item).ToArray() },
                command with { Journal = command.Journal with { PostingCommand = posting with
                    { Evidence = posting.Evidence.Where(item => item.EvidenceId != reviewed.EvidenceId).ToArray() } } },
                command with { Journal = command.Journal with { PostingCommand = posting with
                    { Evidence = posting.Evidence.Select(item => item.EvidenceId == reviewed.EvidenceId
                        ? item with { SourceReference = "different-reference", EffectiveDate = posting.EffectiveDate } : item).ToArray() } } },
                command with { Journal = command.Journal with { PostingCommand = posting with
                    { Evidence = posting.Evidence.Select(item => item.EvidenceId == reviewed.EvidenceId
                        ? item with { Kind = AccountingPostingEvidenceKindDto.Approval, EffectiveDate = posting.EffectiveDate } : item).ToArray() } } }
            ];
            foreach (var variant in variants)
            {
                var invalid = variant.WithComputedFingerprint();
                var post = () => fixture.Restart().AppendAssetPostingAsync(invalid);
                await post.Should().ThrowAsync<LedgerValidationException>()
                    .WithMessage("Amortization must bind the exact journal scope, effective date, acquisition and reference evidence.");
                await AssertAmortizationUnchangedAsync(fixture, command);
            }
        }
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeFalse();
    }

    private static async Task AssertAmortizationUnchangedAsync(AmortFixture fixture, AtomicTaxLotJournalCommand command)
    {
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().BeEmpty();
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement((await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().ToOpenLot()),
            JsonSerializer.SerializeToElement(command.Amortization!.ExpectedLot)).Should().BeTrue();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_PremiumCorrection_RestoresPriorBasisAndRebooksWithMonotonicVersions()
        => await AssertAmortCorrectionRoundTripAsync(premium: true);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_DiscountCorrection_RestoresPriorBasisAndRebooksWithMonotonicVersions()
        => await AssertAmortCorrectionRoundTripAsync(premium: false);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_FirstPremiumCorrection_RestoresNullBasisAndRebooksWithMonotonicVersions()
        => await AssertAmortCorrectionRoundTripAsync(premium: true, hasPriorAdjustment: false);

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_FirstDiscountCorrection_RestoresNullBasisAndRebooksWithMonotonicVersions()
        => await AssertAmortCorrectionRoundTripAsync(premium: false, hasPriorAdjustment: false);

    private static async Task AssertAmortCorrectionRoundTripAsync(bool premium, bool hasPriorAdjustment = true)
    {
        await using var fixture = await AmortFixture.CreateAsync(premium);
        var first = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var original = hasPriorAdjustment
            ? await fixture.Restart().AppendAssetPostingAsync(fixture.Command(
                expectedLot: first.MutatedLots.Single().ToOpenLot(), asOf: new DateOnly(2026, 7, 1)))
            : first;
        var originalMutation = original.Mutations.Single();
        if (hasPriorAdjustment)
            originalMutation.LotBefore!.BasisAdjustment.Should().NotBeNull();
        else
            originalMutation.LotBefore!.BasisAdjustment.Should().BeNull();
        var reversalCommand = fixture.Reverse(original);

        var reversed = await fixture.Restart().AppendAssetPostingAsync(reversalCommand);
        var restored = (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single();

        reversed.CorrectsMutationBatchId.Should().Be(original.MutationBatchId);
        reversed.Journal.SourceJournalEntryId.Should().Be(original.Journal.Entry.JournalEntryId);
        reversed.Mutations.Single().CorrectsMutationBatchId.Should().Be(original.MutationBatchId);
        restored.ToOpenLot().Should().BeEquivalentTo(originalMutation.LotBefore!.ToOpenLot() with
        { Version = originalMutation.ResultVersion + 1 }, options => AmortizationSnapshotOptions(options));
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(restored.BasisAdjustment),
            JsonSerializer.SerializeToElement(originalMutation.LotBefore.BasisAdjustment)).Should().BeTrue();
        foreach (var line in original.Journal.Entry.Lines)
        {
            var inverse = reversed.Journal.Entry.Lines.Single(candidate => candidate.Account == line.Account);
            inverse.Debit.Should().Be(line.Credit);
            inverse.Credit.Should().Be(line.Debit);
            inverse.Dimensions.Should().BeEquivalentTo(line.Dimensions);
            inverse.Currency.Should().BeEquivalentTo(new LedgerEntryCurrency(line.Currency!.TransactionCurrency,
                line.Currency.FunctionalCurrency, line.Currency.TransactionCredit, line.Currency.TransactionDebit,
                line.Currency.FxRateToFunctional));
        }
        var reverseReplay = await fixture.Restart().AppendAssetPostingAsync(reversalCommand);
        reverseReplay.IsExactReplay.Should().BeTrue();
        reverseReplay.Mutations.Single().MutationRecordId.Should().Be(reversed.Mutations.Single().MutationRecordId);

        // A same-date rebook is governed by the reversal lineage, rather than being mistaken
        // for a second ordinary posting of the original period's amortization.
        var rebookCommand = fixture.Command(expectedLot: restored.ToOpenLot(),
            asOf: reversalCommand.Amortization!.AsOfDate, corrects: reversed);
        var rebooked = await fixture.Restart().AppendAssetPostingAsync(rebookCommand);
        var reloaded = (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single();
        rebooked.CorrectsMutationBatchId.Should().Be(reversed.MutationBatchId);
        rebooked.Journal.SourceJournalEntryId.Should().Be(reversed.Journal.Entry.JournalEntryId);
        reloaded.ToOpenLot().Should().BeEquivalentTo(originalMutation.LotAfter.ToOpenLot() with
        { Version = originalMutation.ResultVersion + 2 }, options => AmortizationSnapshotOptions(options));
        reloaded.BasisAdjustment!.MutationBatchId.Should().Be(rebooked.MutationBatchId);

        await fixture.LockPeriodAsync();
        (await fixture.Restart().AppendAssetPostingAsync(reversalCommand)).IsExactReplay.Should().BeTrue();
        (await fixture.Restart().AppendAssetPostingAsync(rebookCommand)).IsExactReplay.Should().BeTrue();
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(hasPriorAdjustment ? 4 : 3);
        (await fixture.Store.ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single().Version
            .Should().Be(originalMutation.ResultVersion + 2);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_UngovernedRemovalCannotUseVersionIncrementOrAnUnrelatedRetainedBatch()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var mutationStamp in new[]
        {
            "",
            ", version = version + 1",
            ", version = version + 1, last_mutation_batch_id = @unrelated_batch"
        })
        {
            await using var removal = connection.CreateCommand();
            removal.CommandText = $"""
                update "{fixture.Options.SchemaName}".tax_lots
                set basis_adjustment = null {mutationStamp}
                where tax_lot_record_id = @lot;
                """;
            removal.Parameters.AddWithValue("lot", original.MutatedLots.Single().TaxLotRecordId);
            removal.Parameters.AddWithValue("unrelated_batch", original.Mutations.Single().LotBefore!.LastMutationBatchId!.Value);
            var remove = () => removal.ExecuteNonQueryAsync();
            await remove.Should().ThrowAsync<PostgresException>()
                .WithMessage("*Governed lot basis adjustments cannot be removed*");
            (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single()
                .Should().BeEquivalentTo(original.MutatedLots.Single(), options => AmortizationSnapshotOptions(options));
        }
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().ContainSingle();
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(original.MutationBatchId))!.Mutations.Should().ContainSingle();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReversalRejectsForgedRestorationWithoutChangingRetainedState()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var before = original.Mutations.Single().LotBefore!.ToOpenLot();
        var command = fixture.Reverse(original, before with
        {
            OpenTransactionCostBasis = before.OpenTransactionCostBasis + 1m,
            OpenFunctionalCostBasis = before.OpenFunctionalCostBasis + 1.1m
        });

        await AssertAmortizationRefusedAsync(fixture, command, original.MutatedLots.Single(), journalCount: 1);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReversalRejectsStaleOriginalAfterLaterAmortization()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var later = await fixture.Restart().AppendAssetPostingAsync(fixture.Command(
            expectedLot: original.MutatedLots.Single().ToOpenLot(), asOf: new DateOnly(2026, 7, 1)));

        await AssertAmortizationRefusedAsync(fixture, fixture.Reverse(original), later.MutatedLots.Single(), journalCount: 2);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReversalCannotSubstituteAnotherRetainedJournal()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var command = fixture.Reverse(original);
        var otherJournal = original.Mutations.Single().LotBefore!.SourceJournalEntryId!.Value;
        var instruction = command.Amortization! with
        { Reversal = command.Amortization.Reversal! with { JournalEntryId = otherJournal } };
        var forged = (command with
        {
            Amortization = instruction,
            Journal = command.Journal with
            {
                SourceJournalEntryId = otherJournal,
                PostingCommand = command.Journal.PostingCommand! with
                { SourceJournalEntryId = otherJournal, LotAmortization = instruction }
            }
        }).WithComputedFingerprint();

        var post = () => fixture.Restart().AppendAssetPostingAsync(forged);
        await post.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("Correction journal lineage must identify the journal retained by the corrected tax-lot batch.");
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().ContainSingle();
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(forged.MutationBatchId)).Should().BeNull();
        (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single()
            .Should().BeEquivalentTo(original.MutatedLots.Single(), options => AmortizationSnapshotOptions(options));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_SameDateAfterReversalRequiresApprovedRebookLineage()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var reversed = await fixture.Restart().AppendAssetPostingAsync(fixture.Reverse(original));
        var restored = reversed.MutatedLots.Single();
        var ordinary = fixture.Command(expectedLot: restored.ToOpenLot());

        var post = () => fixture.Restart().AppendAssetPostingAsync(ordinary);
        await post.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage("Same-date amortization after reversal requires approved rebook lineage*");
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(2);
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(ordinary.MutationBatchId)).Should().BeNull();
        (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single()
            .Should().BeEquivalentTo(restored, options => AmortizationSnapshotOptions(options));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReversalRequiresExactOriginalOffsetAccountDimensionsAndCurrency()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: false);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        foreach (var defect in new[] { "account", "dimensions", "currency" })
        {
            var command = fixture.Reverse(original);
            var entry = command.Journal.Entry;
            var lines = entry.Lines.Select(line => line.Account == AmortAccount ? line : new LedgerEntry(
                line.EntryId, line.JournalEntryId, line.Timestamp,
                defect == "account" ? new LedgerAccount("Other amortization income", LedgerAccountType.Revenue) : line.Account,
                line.Debit, line.Credit, line.Description,
                defect == "dimensions" ? line.Dimensions! with { FundId = "other-fund" } : line.Dimensions,
                defect == "currency" ? new LedgerEntryCurrency("GBP", line.Currency!.FunctionalCurrency,
                    line.Currency.TransactionDebit, line.Currency.TransactionCredit, line.Currency.FxRateToFunctional) : line.Currency)).ToArray();
            command = (command with
            {
                Journal = command.Journal with
                { Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, lines, entry.Metadata) }
            }).WithComputedFingerprint();

            await AssertAmortizationRefusedAsync(fixture, command, original.MutatedLots.Single(), journalCount: 1);
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task CanonicalAmortization_ReversalLateFailureRollsBackJournalRestorationAndEvidenceThenRetries()
    {
        await using var fixture = await AmortFixture.CreateAsync(premium: true);
        var original = await fixture.Store.AppendAssetPostingAsync(fixture.Command());
        var command = fixture.Reverse(original);
        await using var connection = new NpgsqlConnection(fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var injection = connection.CreateCommand();
        injection.CommandText = $"""
            create function "{fixture.Options.SchemaName}".reject_test_amort_reversal() returns trigger
            language plpgsql as $$ begin raise exception 'injected amortization reversal failure'; end $$;
            create trigger reject_test_amort_reversal before insert on "{fixture.Options.SchemaName}".tax_lot_mutations
            for each row when (new.mutation_kind = 'Amortization')
            execute function "{fixture.Options.SchemaName}".reject_test_amort_reversal();
            """;
        await injection.ExecuteNonQueryAsync();
        var fail = () => fixture.Restart().AppendAssetPostingAsync(command);
        await fail.Should().ThrowAsync<PostgresException>().WithMessage("*injected amortization reversal failure*");
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().ContainSingle();
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single()
            .Should().BeEquivalentTo(original.MutatedLots.Single(), options => AmortizationSnapshotOptions(options));
        injection.CommandText = $"drop trigger reject_test_amort_reversal on \"{fixture.Options.SchemaName}\".tax_lot_mutations";
        await injection.ExecuteNonQueryAsync();
        var reversed = await fixture.Restart().AppendAssetPostingAsync(command);
        reversed.IsExactReplay.Should().BeFalse();
        reversed.MutatedLots.Single().BasisAdjustment.Should().BeNull();
        reversed.MutatedLots.Single().ToOpenLot().Should().BeEquivalentTo(original.Mutations.Single().LotBefore!.ToOpenLot() with
        { Version = original.Mutations.Single().ResultVersion + 1 }, options => AmortizationSnapshotOptions(options));
        (await fixture.Restart().AppendAssetPostingAsync(command)).IsExactReplay.Should().BeTrue();
        (await fixture.Store.GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(2);
    }

    private static async Task AssertAmortizationRefusedAsync(AmortFixture fixture,
        AtomicTaxLotJournalCommand command, LedgerTaxLotRecord unchangedLot, int journalCount)
    {
        var post = () => fixture.Restart().AppendAssetPostingAsync(command);
        await post.Should().ThrowAsync<LedgerValidationException>();
        (await fixture.Restart().GetByPeriodAsync(fixture.Period.PeriodId)).Should().HaveCount(journalCount);
        (await fixture.Restart().GetAtomicTaxLotPostingAsync(command.MutationBatchId)).Should().BeNull();
        (await fixture.Restart().ListOpenTaxLotsAsync(fixture.BookId, AmortAccount)).Single()
            .Should().BeEquivalentTo(unchangedLot, options => AmortizationSnapshotOptions(options));
    }

    private static EquivalencyOptions<T> AmortizationSnapshotOptions<T>(EquivalencyOptions<T> options)
        => options.Using<JsonElement>(context =>
                JsonElement.DeepEquals(context.Subject, context.Expectation).Should().BeTrue())
            .WhenTypeIs<JsonElement>();

    internal static OpenLotAmortizationInstructionDto AmortPureInstruction(decimal price, decimal coupon,
        BondAmortizationMethod method, decimal? yield)
    {
        var security = AmortSecurity(TestSecurityId, coupon);
        var lotId = Guid.NewGuid();
        var evidence = BuildEvidence("amort-acquisition", 'a') with
        { EffectiveDate = AmortAcquired, SubjectType = "OpenLotAcquisition", SubjectId = lotId.ToString("D") };
        var functionalBasis = decimal.Round(price * 1.1m, 12, MidpointRounding.ToEven);
        var acquisition = new OpenLotAcquisitionDto(LotQuantityBasis.Face, "EUR", "USD", 1.1m,
            price, functionalBasis, AmortAcquired, new(100m, 1m, method, yield), [evidence]);
        return new(new OpenLotDto(lotId, TestSecurityId, TestBookPositionId, Guid.NewGuid(), "worked-lot", AmortAcquired,
            100m, 100m, price, functionalBasis, 1, acquisition), security, AmortSecurityEvidence(security), 1, AmortAsOf);
    }

    private static SecurityProjectionRecord AmortSecurity(Guid id, decimal coupon = 10m)
    {
        var empty = JsonSerializer.SerializeToElement(new { });
        return new(id, "Bond", SecurityStatusDto.Active, "Worked fixed-rate bullet", "EUR", "ISIN", "TESTAMORT",
            JsonSerializer.SerializeToElement(new
            {
                maturityDate = "2027-01-01",
                dayCountConvention = "30/360",
                couponRate = coupon,
                paymentFrequency = "annual",
                couponType = coupon == 0m ? "ZeroCoupon" : "Fixed",
                isCallable = false
            }),
            SecurityTermsEnvelope.StampDeclaredFormat(empty), empty, 1, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), null, [], []);
    }

    private static RetainedEvidenceIdentityDto AmortSecurityEvidence(SecurityProjectionRecord security)
        => BuildEvidence("amort-security", 'b') with
        {
            ContentHashSha256 = OpenLotAmortization.SecurityHash(security),
            EffectiveDate = AmortAcquired,
            SubjectType = "SecurityMasterProjection",
            SubjectId = security.SecurityId.ToString("D"),
            EvidenceVersion = security.Version
        };

    private sealed class AmortFixture : IAsyncDisposable
    {
        private readonly PostgresTestServer _server;
        public LedgerJournalStoreOptions Options { get; }
        public PostgresSecurityMasterStore Securities { get; }
        public string SecuritySchema { get; private set; } = null!;
        public PostgresAssetOperationsProjectionStore Positions { get; }
        public PostgresLedgerJournalStore Store { get; }
        public AccountingBasisKindDto AccountingBasis { get; }
        public Guid? OrganizationId { get; }
        public SecurityProjectionRecord Security { get; private set; } = null!;

        public async Task RetireSourceAsync()
        {
            await Securities.UpsertProjectionAsync(Security with
            {
                Version = Security.Version + 1,
                Status = SecurityStatusDto.Inactive,
                EffectiveTo = new DateTimeOffset(AmortAsOf.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            });
            Security = (await Securities.GetProjectionAsync(Security.SecurityId))!;
        }
        public Guid BookId { get; } = Guid.NewGuid();
        public Guid PositionId { get; } = Guid.NewGuid();
        public LedgerAccountingPeriod Period { get; private set; } = null!;
        public LedgerAccountingPeriod AcquisitionPeriod { get; private set; } = null!;
        public LedgerTaxLotRecord Lot { get; private set; } = null!;
        private AccountingBookContextDto BookContext { get; set; } = null!;

        /// <summary>
        /// A same-currency USD pool booked below factor one (the worked factor-paydown lot) instead
        /// of the EUR/USD bullet bond with a partial disposal; the journal and successor builders
        /// follow <see cref="TransactionCurrency"/> and <see cref="FxRate"/> accordingly.
        /// </summary>
        public bool FactorPool { get; }
        public decimal? IncomeIndexRatio { get; }
        public decimal IncomePurchasedAccrued { get; }
        public string? IncomeAccrualPolicyVersion { get; }
        public Guid IncomeAccountId { get; private set; }
        public IBondIncomeService? IncomeAuthority { get; set; }
        public IBondCouponRecognitionService? CouponAuthority { get; set; }
        public string TransactionCurrency => FactorPool ? "USD" : "EUR";
        public decimal FxRate => FactorPool ? 1m : 1.1m;

        private AmortFixture(PostgresTestServer server, LedgerJournalStoreOptions options,
            PostgresSecurityMasterStore securities, PostgresAssetOperationsProjectionStore positions,
            AccountingBasisKindDto accountingBasis, Guid? organizationId, bool factorPool, decimal? incomeIndexRatio = null,
            decimal incomePurchasedAccrued = 0m, string? incomeAccrualPolicyVersion = null)
        {
            _server = server;
            Options = options;
            Securities = securities;
            Positions = positions;
            AccountingBasis = accountingBasis;
            OrganizationId = organizationId;
            FactorPool = factorPool;
            IncomeIndexRatio = incomeIndexRatio;
            IncomePurchasedAccrued = incomePurchasedAccrued;
            IncomeAccrualPolicyVersion = incomeAccrualPolicyVersion;
            if (incomeIndexRatio is not null)
                IncomeAuthority = NSubstitute.Substitute.For<IBondIncomeService>();
            Store = Restart();
        }

        // Keep real lot/security/position authority while isolating these financial scenarios
        // from the independently tested lifecycle and intercompany onboarding prerequisites.
        public PostgresLedgerJournalStore Restart() => new(Options,
            backfillSecurityMaster: () => Securities, backfillPositions: () => Positions,
            bondIncomeAuthority: () => IncomeAuthority, couponRecognitionAuthority: () => CouponAuthority,
            postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);

        public async Task LockPeriodAsync()
            => Period = await Store.SavePeriodAsync(Period with { Status = "HardClosed", ClosedAt = DateTimeOffset.UtcNow }, Period.Version);

        public async Task AdvancePositionAsync()
        {
            var snapshot = await Positions.GetSecurityAsync(Security.SecurityId);
            var position = snapshot.BookPositions.Single();
            await Positions.UpsertAsync(snapshot.InstrumentRoles.Single(), position with { Version = position.Version + 1 },
                null, position.Version, new("independent-controller", "evidence://position-revision", "Review current position", DateTimeOffset.UtcNow));
        }

        public static async Task<AmortFixture> CreateAsync(bool premium,
            AccountingBasisKindDto accountingBasis = AccountingBasisKindDto.Primary, Guid? organizationId = null,
            bool factorPool = false, BondAmortizationMethod factorAmortization = BondAmortizationMethod.NoAmortization,
            bool declaredEconomics = false, decimal? incomeIndexRatio = null, decimal incomePurchasedAccrued = 0m,
            string? incomeAccrualPolicyVersion = null)
        {
            var server = await PostgresTestServer.CreateFromTemplateAsync("MERIDIAN_LEDGER_CONNECTION_STRING", LedgerTestTemplate.Template);
            var cloned = server.ClonedFromTemplate;
            var options = new LedgerJournalStoreOptions
            {
                ConnectionString = server.ConnectionString,
                SchemaName = cloned ? LedgerTestTemplate.LedgerSchema : server.CreateSchemaName("amort_ledger"),
                RequireGovernedPostingCommand = true,
                RequireExpectedVersion = true
            };
            var securityOptions = LedgerTestTemplate.SecurityOptions(server.ConnectionString,
                cloned ? LedgerTestTemplate.SecuritySchema : server.CreateSchemaName("amort_security"));
            var assetOptions = LedgerTestTemplate.PositionOptions(server.ConnectionString,
                cloned ? LedgerTestTemplate.PositionsSchema : server.CreateSchemaName("amort_asset"));
            try
            {
                await new LedgerMigrationRunner(options).EnsureMigratedAsync();
                if (!cloned)
                {
                    await new SecurityMasterMigrationRunner(securityOptions).EnsureMigratedAsync();
                    await new AssetOperationsMigrationRunner(assetOptions).EnsureMigratedAsync();
                }
                var fixture = new AmortFixture(server, options, new(securityOptions), new(assetOptions), accountingBasis, organizationId, factorPool,
                    incomeIndexRatio, incomePurchasedAccrued, incomeAccrualPolicyVersion)
                { SecuritySchema = securityOptions.Schema };
                await fixture.SeedAsync(premium, factorAmortization, declaredEconomics);
                return fixture;
            }
            catch { await server.DisposeAsync(); throw; }
        }

        private async Task SeedAsync(bool premium, BondAmortizationMethod factorAmortization, bool declaredEconomics)
        {
            var ownerId = Guid.NewGuid();
            if (IncomeIndexRatio is not null)
                IncomeAccountId = ownerId;
            var ownerKind = IncomeIndexRatio is null ? FundStructureNodeKindDto.Fund : FundStructureNodeKindDto.Account;
            var at = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
            await Store.SaveLedgerBookAsync(new(BookId, "amort-fund", ownerId, ownerKind,
                "Amortization book", "USD", at, at, AccountingBasis: AccountingBasis,
                AccountingPolicyId: "amort-policy", AccountingPolicyVersion: "1"));
            var acquisitionPeriod = await Store.SavePeriodAsync(new(Guid.NewGuid(), BookId, 2025, 1, "2025",
                AmortAcquired, new DateOnly(2025, 12, 31), "Open", at, null, 0), 0);
            AcquisitionPeriod = acquisitionPeriod;
            Period = await Store.SavePeriodAsync(new(Guid.NewGuid(), BookId, 2026, 1, "2026",
                AmortAsOf, new DateOnly(2026, 12, 31), "Open", at, null, 0), 0);
            Security = FactorPool
                ? AmortSecurity(Guid.NewGuid()) with { Currency = "USD", DisplayName = "Worked factor pool" }
                : AmortSecurity(Guid.NewGuid());
            if (declaredEconomics)
                Security = Security with
                {
                    CommonTerms = JsonSerializer.SerializeToElement(new { }),
                    AssetSpecificTerms = JsonSerializer.SerializeToElement(new
                    {
                        termsFormat = "flat",
                        assetClassTermsVersion = 3,
                        issueDate = "2025-01-01",
                        maturity = "2027-01-01",
                        couponType = "Fixed",
                        couponRate = 10m,
                        dayCount = "30/360",
                        par = 100m,
                        paymentFrequency = "Annual",
                        isCallable = false,
                        scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
                    })
                };
            await Securities.UpsertProjectionAsync(Security);
            Security = (await Securities.GetProjectionAsync(Security.SecurityId))!;
            var evidence = BuildEvidence("amort-owned-source", 'a') with { EffectiveDate = AmortAcquired };
            var origin = new EconomicEventReferenceDto(Guid.NewGuid(), "Trade", 1, AmortAcquired, at, "custodian", "trade-amort")
            { SecurityId = Security.SecurityId, BookPositionId = PositionId, RetainedEvidence = [evidence], EvidenceLinks = [evidence.EvidenceUri] };
            var roleId = Guid.NewGuid();
            var role = new InstrumentRoleDto(roleId, Security.SecurityId, "amort-fund", ownerKind.ToString(), InstrumentRoleKinds.Holder,
                InstrumentAccountingSides.Debit, InstrumentEconomicSides.Asset, AmortAcquired, OriginEvent: origin, EvidenceLinks: [evidence.EvidenceUri]);
            var book = new AccountingBookContextDto(BookId, "amort-fund", ownerId, ownerKind,
                "Amortization book", "USD", AccountingBasis, "amort-policy", "1")
            {
                Dimensions = OrganizationId is { } organizationId
                    ? new LedgerDimensionSetDto(FundId: "amort-fund", OrganizationId: organizationId.ToString("D"),
                        BookId: BookId.ToString("D")) : null
            };
            BookContext = book with { PeriodId = Period.PeriodId };
            await Positions.UpsertAsync(role, new BookPositionDto(PositionId, Security.SecurityId, roleId, book,
                BookPositionSides.Long, "Active", AmortAcquired, OriginEvent: origin, EvidenceLinks: [evidence.EvidenceUri])
            { RetainedEvidence = [evidence] }, null, 0, new("independent-controller", "evidence://position-approval", "Review owned position", at));
            if (FactorPool)
            {
                // The worked lot: 1,000,000 of par booked at factor 0.95 (950,000 of face) at 101.5,
                // cost 964,250, USD throughout; nothing has been relieved yet.
                Lot = await AcquireFactorLotAsync("factor-pool-lot", 950_000m, AmortAcquired, amortizationMethod: factorAmortization,
                    pricePercentOfPar: IncomeIndexRatio is { } ratio ? 100m * ratio : 101.5m);
                await Store.SaveTaxLotPolicyAsync(new(Guid.NewGuid(), BookId, Lot.Account, LedgerTaxLotReliefMethod.Fifo,
                    "amort-fifo-v1", AmortAcquired, at, at));
                return;
            }
            var price = premium ? 110m : 90m;
            var lotId = Guid.NewGuid();
            var source = BuildEvidence("amort-acquisition", 'a') with
            { EffectiveDate = AmortAcquired, SubjectType = "OpenLotAcquisition", SubjectId = lotId.ToString("D") };
            var acquisition = new OpenLotAcquisitionDto(LotQuantityBasis.Face, "EUR", "USD", 1.1m,
                price * 100m, price * 110m, AmortAcquired, new(100m, 1m, BondAmortizationMethod.StraightLine, null), [source]);
            var batchId = Guid.NewGuid();
            var journal = Journal(acquisitionPeriod, AmortAcquired, "amort-acquisition", price * 100m, price * 110m, assetDebit: true);
            var raw = new LedgerTaxLotRecord(lotId, BookId, AmortAccount, "amort-face-lot", AmortAcquired,
                100m, 100m, price * 1.1m, "USD", at, at, journal.Entry.JournalEntryId, source.EvidenceId, 1,
                batchId, batchId, Security.SecurityId, PositionId, OriginalFace: 10_000m, BookedFactor: 1m, ParBasis: 100m, Acquisition: acquisition);
            Lot = (await Store.AppendAssetPostingAsync(AtomicTaxLotJournalCommand.Create(batchId, BookId, journal,
                journal.SourceEventId!.Value, "amort-acquisition", acquisitionPeriod.Version, AtomicTaxLotMutationKind.Acquisition,
                [source], acquisitionLot: raw, referenceVersions: new(Security.Version, 1)))).MutatedLots.Single();
            await Store.SaveTaxLotPolicyAsync(new(Guid.NewGuid(), BookId, AmortAccount, LedgerTaxLotReliefMethod.Fifo,
                "amort-fifo-v1", AmortAcquired, at, at));
            var disposalJournal = Journal(acquisitionPeriod, new DateOnly(2025, 6, 1), "amort-partial-disposal",
                price * 40m, price * 44m, assetDebit: false);
            Lot = (await Store.AppendAssetPostingAsync(AtomicTaxLotJournalCommand.Create(Guid.NewGuid(), BookId, disposalJournal,
                disposalJournal.SourceEventId!.Value, "amort-partial-disposal", acquisitionPeriod.Version, AtomicTaxLotMutationKind.Disposal,
                [source], disposalSelections: [new(Lot.TaxLotRecordId, Lot.LotId, Lot.Version, 100m, 40m, 0,
                    source.EvidenceId, price * 1.1m, price * 44m)], reliefMethod: "Fifo", policyRevision: "amort-fifo-v1", referenceVersions: new(Security.Version, 1)))).MutatedLots.Single();
        }

        /// <summary>
        /// Acquires a same-currency USD face lot booked at factor 0.95 at 101.5 into the fixture
        /// account (or <paramref name="account"/>): quantity is face per 100, so a 950,000 booked face
        /// is 9,500 units at unit cost 101.5. The lot opens at its booked factor.
        /// </summary>
        public async Task<LedgerTaxLotRecord> AcquireFactorLotAsync(string lotId, decimal originalFace, DateOnly acquired,
            LedgerAccount? account = null, decimal pricePercentOfPar = 101.5m, decimal bookedFactor = 0.95m,
            BondAmortizationMethod amortizationMethod = BondAmortizationMethod.NoAmortization)
        {
            var at = new DateTimeOffset(acquired.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var id = Guid.NewGuid();
            var basis = originalFace * pricePercentOfPar / 100m;
            var quantity = originalFace / LedgerTaxLotFaceValueTerms.LedgerLotParBasis;
            var source = BuildEvidence("factor-acquisition-" + id.ToString("N"), 'a') with
            { EffectiveDate = acquired, SubjectType = "OpenLotAcquisition", SubjectId = id.ToString("D") };
            var acquisition = new OpenLotAcquisitionDto(LotQuantityBasis.Face, "USD", "USD", 1m, basis, basis, acquired,
                new(100m, bookedFactor, amortizationMethod, null), [source]);
            if (IncomeIndexRatio is { } ratio)
                acquisition = acquisition with
                {
                    BondIncome = new(source.RetainedAtUtc, basis, IncomePurchasedAccrued, ratio, [],
                    [source, AmortSecurityEvidence(Security)])
                    { AccrualPolicyVersion = IncomeAccrualPolicyVersion }
                };
            var batchId = Guid.NewGuid();
            account ??= IncomeIndexRatio is null ? AmortAccount : AmortAccount with { FinancialAccountId = IncomeAccountId.ToString("D") };
            var journal = Journal(AcquisitionPeriod, acquired, "factor-acquisition:" + id.ToString("N"), basis, basis, assetDebit: true,
                account, IncomeIndexRatio is null ? null : lotId);
            if (IncomePurchasedAccrued != 0m)
            {
                var old = journal.Entry;
                var originalCash = old.Lines.Single(line => line.Credit > 0m);
                var cash = new LedgerEntry(originalCash.EntryId, old.JournalEntryId, at, originalCash.Account,
                    0m, basis + IncomePurchasedAccrued, originalCash.Description, originalCash.Dimensions,
                    new("USD", "USD", 0m, basis + IncomePurchasedAccrued, 1m));
                var purchased = new LedgerEntry(Guid.NewGuid(), old.JournalEntryId, at,
                    new(IncomePurchasedAccrued > 0m ? "TerminalReceivable" : "TerminalPayable",
                        IncomePurchasedAccrued > 0m ? LedgerAccountType.Asset : LedgerAccountType.Liability,
                        FinancialAccountId: IncomeAccountId.ToString("D")),
                    Math.Max(IncomePurchasedAccrued, 0m), Math.Max(-IncomePurchasedAccrued, 0m),
                    old.Description, originalCash.Dimensions,
                    new("USD", "USD", Math.Max(IncomePurchasedAccrued, 0m), Math.Max(-IncomePurchasedAccrued, 0m), 1m));
                journal = journal with
                {
                    Entry = new(old.JournalEntryId, old.Timestamp, old.Description,
                    old.Lines.Where(line => line.EntryId != originalCash.EntryId).Append(cash).Append(purchased).ToArray(), old.Metadata)
                };
            }
            var raw = new LedgerTaxLotRecord(id, BookId, account, lotId, acquired, quantity, quantity, pricePercentOfPar,
                "USD", at, at, journal.Entry.JournalEntryId, source.EvidenceId, 1, batchId, batchId, Security.SecurityId, PositionId,
                OriginalFace: originalFace, BookedFactor: bookedFactor, ParBasis: 100m, Acquisition: acquisition);
            var position = (await Positions.GetBookPositionAsync(PositionId))!;
            return (await Store.AppendAssetPostingAsync(AtomicTaxLotJournalCommand.Create(batchId, BookId, journal,
                journal.SourceEventId!.Value, journal.Entry.Metadata.IdempotencyKey!, AcquisitionPeriod.Version,
                AtomicTaxLotMutationKind.Acquisition, [source], acquisitionLot: raw,
                referenceVersions: new(Security.Version, position.Version)))).MutatedLots.Single();
        }

        public AtomicTaxLotJournalCommand Command(decimal amountOffset = 0m, OpenLotDto? expectedLot = null,
            DateOnly? asOf = null, OpenLotAmortizationReversalDto? reversal = null,
            AtomicTaxLotJournalResult? corrects = null, bool remainingFace = false, bool automaticYieldToWorst = false,
            string calculationVersion = OpenLotAmortization.ModelVersion,
            OpenLotAmortizationInstructionDto? adoptedInstruction = null)
        {
            var instruction = adoptedInstruction ?? new OpenLotAmortizationInstructionDto(expectedLot ?? Lot.ToOpenLot(), Security,
                AmortSecurityEvidence(Security), 1, asOf ?? AmortAsOf,
                CalculationVersion: calculationVersion, Reversal: reversal);
            if (remainingFace || automaticYieldToWorst)
                instruction = instruction with
                {
                    CalculationVersion = OpenLotAmortization.ExtendedModelVersion,
                    AmortizeRemainingFace = remainingFace,
                    YieldToWorst = automaticYieldToWorst ? OpenLotYieldToWorst.Select(instruction.ExpectedLot, Security) : null
                };
            var projection = OpenLotAmortization.Project(instruction);
            var key = "amort-period:" + Guid.NewGuid().ToString("N");
            var journal = Journal(Period, instruction.AsOfDate, key, Math.Abs(projection.TransactionMovement) + amountOffset,
                Math.Abs(projection.FunctionalMovement) + amountOffset * 1.1m, projection.FunctionalMovement > 0m,
                assetAccount: instruction.BondIncome is null ? null : Lot.Account,
                adoptedLotId: instruction.BondIncome is null ? null : instruction.ExpectedLot.LotId);
            var eventId = journal.SourceEventId!.Value;
            var eventEvidence = BuildEvidence("amort-event-" + eventId.ToString("N"), 'c') with
            { EffectiveDate = instruction.AsOfDate, SubjectType = AssetAccountingEvidenceSubjects.Event, SubjectId = eventId.ToString("D") };
            RetainedEvidenceIdentityDto[] evidence = [.. instruction.ExpectedLot.Acquisition.Evidence, instruction.SecurityEvidence, eventEvidence];
            var eventType = AssetAccountingEventTypeNames.For(AssetAccountingEventKindDto.DepreciationAmortization);
            var economicEvent = new EconomicEventReferenceDto(eventId, eventType, 1, instruction.AsOfDate,
                journal.Entry.Timestamp, eventEvidence.SourceSystem, eventEvidence.SourceReference,
                SourceContentHash: eventEvidence.ContentHashSha256)
            {
                SecurityId = Security.SecurityId,
                BookPositionId = PositionId,
                RetainedEvidence = evidence,
                EvidenceLinks = evidence.Select(item => item.EvidenceUri).ToArray()
            };
            var lineage = new ProjectionLineageDto(Guid.NewGuid(), null, "canonical-lot-amortization",
                instruction.CalculationVersion!, "amortization-v1", "base", instruction.AsOfDate,
                journal.Entry.Timestamp, eventEvidence.SourceSystem, eventEvidence.SourceReference, economicEvent)
            { BookPositionId = PositionId, RetainedEvidence = evidence, EvidenceLinks = economicEvent.EvidenceLinks };
            var posting = journal.PostingCommand! with
            {
                SourceEventType = eventType,
                BookContext = BookContext,
                BookPositionId = PositionId,
                EconomicEvent = economicEvent,
                ProjectionLineage = lineage,
                RulePackReference = new("canonical-amortization", "1", "amortization", "1"),
                LotAmortization = instruction,
                Evidence = evidence.Select(item => new AccountingPostingEvidenceReferenceDto(item.EvidenceId,
                    item.EvidenceUri, AccountingPostingEvidenceKindDto.Source, item.SourceSystem, item.RetainedAtUtc,
                    item.RetainedBy, item.SubjectId, item.ContentHashSha256, SourceReference: item.SourceReference,
                    Reviewer: item.ReviewedBy, ReviewedAtUtc: item.ReviewedAtUtc, EffectiveDate: item.EffectiveDate,
                    EvidenceVersion: item.EvidenceVersion, ReviewStatus: item.ReviewStatus, SubjectType: item.SubjectType)).ToArray(),
                Intent = reversal is not null ? AccountingPostingIntentDto.Reversal
                    : corrects is not null ? AccountingPostingIntentDto.Rebook : AccountingPostingIntentDto.Adjustment,
                SourceJournalEntryId = corrects?.Journal.Entry.JournalEntryId
            };
            journal = journal with
            {
                AccountingPolicyId = BookContext.AccountingPolicyId,
                AccountingPolicyVersion = BookContext.AccountingPolicyVersion,
                RuleId = "amortization",
                RuleVersion = "1",
                PostingCommand = posting,
                SourceJournalEntryId = posting.SourceJournalEntryId,
                PostingKind = LedgerPostingKindDto.Adjustment,
                AdjustmentApproval = corrects is null ? null : new LedgerAdjustmentApprovalMetadataDto(
                    posting.ApprovalId!, LedgerAdjustmentApprovalStatusDto.Approved, "independent-controller",
                    journal.Entry.Timestamp, "amortization-correction", EvidenceLink: "evidence://amortization/correction-approval")
            };
            return AtomicTaxLotJournalCommand.Create(Guid.NewGuid(), BookId, journal, journal.SourceEventId!.Value,
                key, Period.Version, AtomicTaxLotMutationKind.Amortization,
                evidence, correctsMutationBatchId: corrects?.MutationBatchId, amortization: instruction);
        }

        public AtomicTaxLotJournalCommand Reverse(AtomicTaxLotJournalResult original,
            OpenLotDto? restoresLot = null)
        {
            var mutation = original.Mutations.Single();
            return Command(expectedLot: mutation.LotAfter.ToOpenLot(),
                asOf: mutation.LotAfter.BasisAdjustment!.Amortization!.AsOfDate,
                reversal: new(original.MutationBatchId, original.Journal.Entry.JournalEntryId,
                    restoresLot ?? mutation.LotBefore!.ToOpenLot()), corrects: original);
        }

        /// <summary>
        /// A FIFO disposal of the current (possibly amortized) lot, priced at its certified current
        /// canonical basis so the sale books no gain or loss.
        /// </summary>
        public async Task<(AtomicTaxLotJournalCommand Command, OpenLotReliefResultDto Relief)> CurrentBasisDisposalAsync(
            decimal quantity, DateOnly date, string key)
        {
            var lot = (await Store.ListOpenTaxLotsAsync(BookId, AmortAccount)).Single();
            var canonical = lot.ToOpenLot();
            var relief = new OpenLotReliefService().Select([canonical],
                quantity * LedgerTaxLotFaceValueTerms.LedgerLotParBasis, OpenLotReliefMethod.Fifo);
            var source = canonical.Acquisition.Evidence.Single();
            var journal = Journal(Period, date, key, relief.TransactionCostBasis, relief.FunctionalCostBasis, assetDebit: false);
            return (AtomicTaxLotJournalCommand.Create(Guid.NewGuid(), BookId, journal, journal.SourceEventId!.Value, key,
                Period.Version, AtomicTaxLotMutationKind.Disposal, [source],
                disposalSelections: [new(lot.TaxLotRecordId, lot.LotId, lot.Version, lot.OpenQuantity, quantity, 0,
                    source.EvidenceId, lot.UnitCost, relief.FunctionalCostBasis)],
                reliefMethod: "Fifo", policyRevision: "amort-fifo-v1",
                referenceVersions: new(Security.Version, (await Positions.GetBookPositionAsync(PositionId))!.Version)), relief);
        }

        private LedgerJournalEntryWrite Journal(LedgerAccountingPeriod period, DateOnly date, string key,
            decimal transactionAmount, decimal functionalAmount, bool assetDebit, LedgerAccount? assetAccount = null,
            string? adoptedLotId = null)
        {
            var id = Guid.NewGuid();
            var sourceId = Guid.NewGuid();
            var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var dimensions = Dimensions(Security.SecurityId, PositionId);
            if (adoptedLotId is not null)
                dimensions = dimensions with { TaxLotId = adoptedLotId };
            var offset = key.StartsWith("amort-period:", StringComparison.Ordinal)
                ? new LedgerAccount("Amortization income", LedgerAccountType.Revenue)
                : IncomeIndexRatio is null ? new LedgerAccount("Cash", LedgerAccountType.Asset)
                    : LedgerAccounts.CashAccount(IncomeAccountId.ToString("D"));
            LedgerEntry Leg(LedgerAccount account, bool debit) => new(Guid.NewGuid(), id, at, account,
                debit ? functionalAmount : 0m, debit ? 0m : functionalAmount, "Canonical lot movement", dimensions: dimensions,
                currency: new(TransactionCurrency, "USD", debit ? transactionAmount : 0m, debit ? 0m : transactionAmount, FxRate));
            var entry = new JournalEntry(id, at, "Canonical lot movement", [Leg(assetAccount ?? AmortAccount, assetDebit), Leg(offset, !assetDebit)],
                new(SecurityId: Security.SecurityId, EffectiveDate: date, IdempotencyKey: key, Tags: SecurityMasterLineageTags(Security.SecurityId)));
            var posting = new AccountingPostingCommandDto(Guid.NewGuid(), BookId, period.PeriodId, date, at, key,
                IncomeIndexRatio is not null && key.StartsWith("factor-acquisition:", StringComparison.Ordinal)
                    ? AccountingPostingIntentDto.Originating : AccountingPostingIntentDto.Adjustment,
                sourceId, ExpectedVersion: period.Version,
                ApprovalState: AccountingPostingApprovalStateDto.Approved, ApprovalId: "independent-controller-review",
                OperatorRationale: "Independently reviewed fixture economics and owned retained evidence.", LedgerBookId: BookId)
            { Actor = "independent-controller" };
            return new(entry, BookId, period.PeriodId, AccountingBasis: AccountingBasis,
                AccountingPolicyId: "amort-policy", AccountingPolicyVersion: "1",
                SourceEventId: sourceId, LedgerBookId: BookId, PostingCommand: posting);
        }

        public LedgerLineDimensionSet Dimensions(Guid securityId, Guid positionId)
        {
            var dimensions = new LedgerLineDimensionSet(InstrumentId: securityId) { PositionId = positionId };
            if (IncomeIndexRatio is not null)
                dimensions = dimensions with { BookId = BookId.ToString("D"), AccountId = IncomeAccountId.ToString("D") };
            return OrganizationId is { } organizationId
                ? dimensions with { FundId = "amort-fund", OrganizationId = organizationId.ToString("D"), BookId = BookId.ToString("D") }
                : dimensions;
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}

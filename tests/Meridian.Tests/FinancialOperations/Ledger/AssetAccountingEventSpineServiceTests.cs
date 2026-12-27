using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.FinancialOperations.Ledger;
using Meridian.Instruments.AssetOperations;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.AssetOperations;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Ledger;

public sealed partial class AssetAccountingEventSpineServiceTests
{
    private static readonly JsonSerializerOptions CanonicalJsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task CorporateAction_MapsProjectsDraftsAndPostsSuccessorsWithIndependentApprovalAndExactReplay()
        => await AssertSuccessorWorkflowAsync(null, null, successorIsEffective: true);

    [Theory]
    [InlineData(1, null, false)]
    [InlineData(null, -1, false)]
    [InlineData(0, null, true)]
    [InlineData(null, 0, true)]
    [InlineData(0, 0, true)]
    public async Task CorporateAction_RequiresSuccessorSecurityEffectiveOnEventDateBeforeDrafting(
        int? effectiveFromDayOffset, int? effectiveToDayOffset, bool successorIsEffective)
        => await AssertSuccessorWorkflowAsync(effectiveFromDayOffset, effectiveToDayOffset, successorIsEffective);

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task CorporateAction_RequiresSourceSecurityEffectiveOnBackdatedEventBeforeProjectionAndDrafting(
        int sourceEffectiveFromDayOffset, bool retainProjectionBeforeSourceCheck)
        => await AssertSuccessorWorkflowAsync(null, null, true,
            sourceEffectiveFromDayOffset: sourceEffectiveFromDayOffset,
            retainProjectionBeforeSourceCheck: retainProjectionBeforeSourceCheck);

    [Theory]
    [InlineData("earlier", false)]
    [InlineData("unchanged", false)]
    [InlineData("later", false)]
    [InlineData("other-lot", true)]
    [InlineData("missing-provider", false)]
    [InlineData("future-sale", false)]
    [InlineData("ancestor-earlier", false)]
    [InlineData("ancestor-unchanged", false)]
    [InlineData("ancestor-later", false)]
    [InlineData("ancestor-clear", true)]
    [InlineData("legacy-ancestor-earlier", false)]
    [InlineData("legacy-birth-ancestor-earlier", false)]
    [InlineData("legacy-birth-ancestor-clear", true)]
    [InlineData("missing-birth-receipt", false)]
    [InlineData("missing-ancestor", false)]
    [InlineData("cyclic-ancestor", false)]
    public async Task CorporateAction_RequiresRetainedHoldingPeriodCarryBeforeDrafting(string scenario, bool canDraft)
        => await AssertSuccessorWorkflowAsync(null, null, true, scenario, canDraft);

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task CorporateAction_SourceEndDateUsesEconomicDateInclusively(
        int sourceEffectiveToDayOffset, bool retainProjectionBeforeSourceCheck)
        => await AssertSuccessorWorkflowAsync(null, null, true,
            sourceEffectiveToDayOffset: sourceEffectiveToDayOffset,
            retainProjectionBeforeSourceCheck: retainProjectionBeforeSourceCheck);

    [Theory]
    [InlineData("source", false)]
    [InlineData("source", true)]
    [InlineData("target", false)]
    [InlineData("target", true)]
    [InlineData("missing-provider", false)]
    [InlineData("missing-provider", true)]
    public async Task CorporateAction_RequiresCurrentFullSecurityHashesAtProjectionAndDraft(
        string securityScenario, bool changeAfterProjection)
        => await AssertSuccessorWorkflowAsync(null, null, true,
            securityScenario: securityScenario, changeAfterProjection: changeAfterProjection);

    [Theory]
    [InlineData("open", false)]
    [InlineData("closed", false)]
    [InlineData("account-name", true)]
    [InlineData("account-type", true)]
    [InlineData("symbol", true)]
    [InlineData("financial-account", true)]
    [InlineData("book", true)]
    [InlineData("null-empty", false)]
    [InlineData("missing-provider", false)]
    public async Task CorporateAction_RetainedLabelsUseEntireAccountAcrossStatusesBeforeDraftAndRetry(
        string labelScenario, bool labelAllowsDraft)
        => await AssertSuccessorWorkflowAsync(null, null, true,
            labelScenario: labelScenario, labelAllowsDraft: labelAllowsDraft);

    private static async Task AssertSuccessorWorkflowAsync(
        int? effectiveFromDayOffset, int? effectiveToDayOffset, bool successorIsEffective,
        string? carryScenario = null, bool carryAllowsDraft = true,
        int? sourceEffectiveFromDayOffset = null, bool retainProjectionBeforeSourceCheck = false,
        int? sourceEffectiveToDayOffset = null, string? securityScenario = null, bool changeAfterProjection = false,
        string? labelScenario = null, bool labelAllowsDraft = true)
    {
        var baseline = BuildFixture(AssetAccountingEventKindDto.CorporateAction);
        var original = OpenLotSuccessorTestData.Predecessor();
        var source = original with
        {
            SecurityId = baseline.Security.SecurityId,
            BookPositionId = baseline.Position.PositionId,
            LedgerBookId = baseline.Book.LedgerBookId,
            Acquisition = original.Acquisition with { QuantityBasis = LotQuantityBasis.Units, FaceValueTerms = null }
        };
        var legacyBirth = carryScenario is "legacy-birth-ancestor-earlier" or "legacy-birth-ancestor-clear";
        if (legacyBirth)
            source = source with
            {
                OpenTransactionCostBasis = source.Acquisition.TransactionCostBasis * source.OpenQuantity / source.OriginalQuantity,
                OpenFunctionalCostBasis = source.Acquisition.FunctionalCostBasis * source.OpenQuantity / source.OriginalQuantity
            };
        var ancestorId = Guid.NewGuid();
        var hasAncestor = carryScenario is "ancestor-earlier" or "ancestor-unchanged" or "ancestor-later"
            or "ancestor-clear" or "missing-ancestor" or "cyclic-ancestor";
        if (hasAncestor)
            source = source with
            {
                Acquisition = source.Acquisition with
                {
                    CorporateActionLineage = new OpenLotCorporateActionLineageDto(Guid.NewGuid(),
                        CorporateActionAccountingTypeDto.RegS144AExchange, new DateOnly(2026, 7, 1), ancestorId,
                        1, 100m, CorporateActionSuccessorRoleDto.Successor, [])
                }
            };
        var sourceSecurity = baseline.Security with { Currency = "EUR" };
        var target = OpenLotSuccessorTestData.Successor(source, 1m);
        target = target with { Lot = target.Lot with { Acquisition = target.Lot.Acquisition with { CorporateActionLineage = null } } };
        var targetSecurity = sourceSecurity with { SecurityId = target.Lot.SecurityId, Version = target.ExpectedSecurityVersion };
        target = target with { ExpectedSecurityHash = new string('b', 64) };
        var instruction = OpenLotSuccessorTestData.Build(source, [target],
            expectedPositionVersion: baseline.Position.Version, expectedSecurityVersion: sourceSecurity.Version,
            periodId: baseline.Period.PeriodId, expectedSecurityHash: new string('a', 64),
            expectedPeriodVersion: baseline.Period.Version,
            effectiveDate: sourceEffectiveFromDayOffset.HasValue || sourceEffectiveToDayOffset.HasValue
                ? OpenLotSuccessorTestData.EffectiveDate.AddDays(-2) : null);
        var effectiveDate = instruction.Projection.EconomicEvent!.EffectiveDate;
        if (sourceEffectiveFromDayOffset is { } sourceOffset)
            sourceSecurity = sourceSecurity with
            {
                EffectiveFrom = new DateTimeOffset(effectiveDate.AddDays(sourceOffset).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
            };
        if (sourceEffectiveToDayOffset is { } sourceToOffset)
            sourceSecurity = sourceSecurity with
            {
                EffectiveTo = new DateTimeOffset(effectiveDate.AddDays(sourceToOffset).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
            };
        targetSecurity = targetSecurity with
        {
            EffectiveFrom = effectiveFromDayOffset is { } fromOffset
                ? new DateTimeOffset(effectiveDate.AddDays(fromOffset).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
                : targetSecurity.EffectiveFrom,
            EffectiveTo = effectiveToDayOffset is { } toOffset
                ? new DateTimeOffset(effectiveDate.AddDays(toOffset).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
                : targetSecurity.EffectiveTo
        };
        var sourceProjection = SuccessorSecurityProjection(sourceSecurity);
        var targetProjection = SuccessorSecurityProjection(targetSecurity);
        target = target with { ExpectedSecurityHash = OpenLotAmortization.SecurityHash(targetProjection) };
        instruction = instruction with
        {
            ExpectedSecurityHash = OpenLotAmortization.SecurityHash(sourceProjection),
            Successors = [target]
        };
        var securityProjections = Substitute.For<ISecurityMasterStore>();
        securityProjections.GetProjectionAsync(source.SecurityId, Arg.Any<CancellationToken>()).Returns(sourceProjection);
        securityProjections.GetProjectionAsync(target.Lot.SecurityId, Arg.Any<CancellationToken>()).Returns(targetProjection);

        var mapped = new CorporateActionAssetAccountingEventMapper().Map(
            OpenLotSuccessorTestData.MapRequest(instruction, baseline.Request.Scope.Dimensions));
        mapped.IsMapped.Should().BeTrue("{0}", string.Join("; ", mapped.Blockers.Select(item => item.Message)));
        var fixture = baseline with
        {
            Request = mapped.Projection!.Event,
            Security = sourceSecurity,
            Position = baseline.Position with
            {
                OriginEvent = mapped.Projection.Event.EconomicEvent,
                ProjectionLineage = mapped.Projection.Event.ProjectionLineage,
                RetainedEvidence = mapped.Projection.Event.RetainedEvidence
            },
            Period = baseline.Period with
            {
                PeriodNo = 8,
                Label = "August 2026",
                StartDate = new DateOnly(2026, 8, 1),
                EndDate = new DateOnly(2026, 8, 31)
            }
        };
        var sourceRecord = new LedgerTaxLotRecord(source.TaxLotRecordId, source.LedgerBookId,
            new LedgerAccount("Assets:Investment", LedgerAccountType.Asset, Symbol: null, FinancialAccountId: "custody-main"), source.LotId, source.AcquiredDate,
            source.OriginalQuantity, source.OpenQuantity, source.Acquisition.TransactionCostBasis / source.OriginalQuantity,
            source.Acquisition.AcquisitionCurrency, fixture.Request.ProjectedAtUtc, fixture.Request.ProjectedAtUtc,
            Version: source.Version, SecurityId: source.SecurityId, BookPositionId: source.BookPositionId,
            Acquisition: source.Acquisition, BasisAdjustment: new OpenLotBasisAdjustmentDto(Guid.NewGuid(),
                OpenLotBasisAdjustmentReasons.Amortization, source.OpenQuantity, source.OpenTransactionCostBasis, source.OpenFunctionalCostBasis));
        sourceRecord.ToOpenLot().Should().BeEquivalentTo(source);
        var ancestorRecord = sourceRecord with
        {
            TaxLotRecordId = ancestorId,
            LotId = $"ancestor-{ancestorId:D}",
            Acquisition = source.Acquisition with
            {
                CorporateActionLineage = carryScenario == "cyclic-ancestor"
                    ? source.Acquisition.CorporateActionLineage! with { PredecessorTaxLotRecordId = source.TaxLotRecordId }
                    : null,
                Evidence = source.Acquisition.Evidence.Select(evidence => evidence with
                {
                    SubjectId = ancestorId.ToString("D")
                }).ToArray()
            }
        };
        if (carryScenario == "legacy-ancestor-earlier")
            sourceRecord = sourceRecord with
            {
                BasisAdjustment = sourceRecord.BasisAdjustment! with
                {
                    CorporateAction = instruction with { ExpectedLot = ancestorRecord.ToOpenLot() }
                }
            };
        if (legacyBirth || carryScenario == "missing-birth-receipt")
            sourceRecord = sourceRecord with { OriginatingMutationBatchId = Guid.NewGuid() };
        if (legacyBirth)
        {
            sourceRecord = sourceRecord with { BasisAdjustment = null };
            sourceRecord.ToOpenLot().Should().BeEquivalentTo(source);
        }

        var retained = new Dictionary<long, AssetAccountingEventProjectionRecord>();
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.AppendAsync(Arg.Any<AssetAccountingEventSpineDto>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var spine = call.ArgAt<AssetAccountingEventSpineDto>(0);
                retained.Add(spine.SpineVersion, new AssetAccountingEventProjectionRecord(spine, ComputeFingerprint(spine)));
                return new AssetAccountingEventAppendResult(spine, ComputeFingerprint(spine), false);
            });
        eventStore.GetAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(call => retained.GetValueOrDefault(call.ArgAt<long>(2)));
        eventStore.GetLatestAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => retained.Count == 0 ? null : retained[retained.Keys.Max()]);
        var positions = Substitute.For<IInstrumentPositionProjectionStore>();
        positions.GetBookPositionAsync(source.BookPositionId, Arg.Any<CancellationToken>()).Returns(fixture.Position);
        positions.GetBookPositionAsync(target.Lot.BookPositionId, Arg.Any<CancellationToken>()).Returns(fixture.Position with
        {
            PositionId = target.Lot.BookPositionId,
            SecurityId = target.Lot.SecurityId,
            Version = target.ExpectedBookPositionVersion
        });
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetRecordedByIdAsOfAsync(source.SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(retainProjectionBeforeSourceCheck ? baseline.Security with { Currency = "EUR" } : sourceSecurity);
        securities.GetRecordedByIdAsOfAsync(target.Lot.SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(targetSecurity);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.GetBookAsOfAsync(fixture.Book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>()).Returns([fixture.Period]);
        var policies = Substitute.For<IAccountingPolicyService>();
        policies.ResolvePolicyAsync(Arg.Any<AccountingPolicyQuery>(), Arg.Any<CancellationToken>()).Returns(BuildPolicy());
        var configuration = Substitute.For<IAccountingConfigurationService>();
        configuration.DryRunPostingRuleAsync(Arg.Any<RuleDryRunRequestDto>(), Arg.Any<CancellationToken>()).Returns(BuildMatchingDryRun(fixture));
        var ledger = carryScenario == "missing-provider"
            ? Substitute.For<ILedgerJournalStore>()
            : Substitute.For<ILedgerJournalStore, IWashSaleDeferralStore>();
        var lots = new List<LedgerTaxLotRecord> { sourceRecord };
        if ((hasAncestor && carryScenario != "missing-ancestor") || carryScenario == "legacy-ancestor-earlier" || legacyBirth)
            lots.Add(ancestorRecord);
        ledger.GetTaxLotsByIdsAsync(source.LedgerBookId, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => lots.Where(lot => call.ArgAt<IReadOnlyList<Guid>>(1).Contains(lot.TaxLotRecordId)).ToArray());
        var labelLots = new List<LedgerTaxLotRecord>();
        if (labelScenario is not null and not "missing-provider")
        {
            var occupiedAccount = labelScenario switch
            {
                "account-name" => sourceRecord.Account with { Name = "Other investments" },
                "account-type" => sourceRecord.Account with { AccountType = LedgerAccountType.Liability },
                "symbol" => sourceRecord.Account with { Symbol = "other-symbol" },
                "financial-account" => sourceRecord.Account with { FinancialAccountId = "other-custody" },
                "null-empty" => sourceRecord.Account with { Symbol = "" },
                _ => sourceRecord.Account
            };
            labelLots.Add(sourceRecord with
            {
                TaxLotRecordId = Guid.NewGuid(),
                LotId = target.Lot.LotId,
                Account = occupiedAccount,
                LedgerBookId = labelScenario == "book" ? Guid.NewGuid() : source.LedgerBookId,
                OpenQuantity = labelScenario == "closed" ? 0m : source.OpenQuantity
            });
        }
        var labelProviderMissing = labelScenario == "missing-provider";
        ledger.GetTaxLotsByLotIdsAsync(Arg.Any<Guid>(), Arg.Any<LedgerAccount>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<CancellationToken>()).Returns(call =>
            {
                if (labelProviderMissing)
                    throw new NotSupportedException("Authoritative retained lot-label reads are unavailable.");
                var account = call.ArgAt<LedgerAccount>(1);
                account.Should().Be(sourceRecord.Account);
                return labelLots.Where(lot => lot.LedgerBookId == call.ArgAt<Guid>(0)
                    && lot.Account.Name == account.Name && lot.Account.AccountType == account.AccountType
                    && (lot.Account.Symbol ?? "") == (account.Symbol ?? "")
                    && (lot.Account.FinancialAccountId ?? "") == (account.FinancialAccountId ?? "")
                    && call.ArgAt<IReadOnlyList<string>>(2).Contains(lot.LotId)).ToArray();
            });
        if (legacyBirth)
        {
            var birth = BuildLegacySuccessorBirthReceipt(sourceRecord, ancestorRecord, instruction);
            ledger.GetAtomicTaxLotPostingAsync(birth.MutationBatchId, Arg.Any<CancellationToken>()).Returns(birth);
        }
        if (ledger is IWashSaleDeferralStore deferralStore)
        {
            IReadOnlyList<WashSaleDeferralRecord> deferrals = carryScenario is null or "ancestor-clear" or "missing-ancestor"
                or "cyclic-ancestor" or "legacy-birth-ancestor-clear" or "missing-birth-receipt"
                ? []
                : [new WashSaleDeferralRecord(Guid.NewGuid(), source.LedgerBookId, Guid.NewGuid(), source.SecurityId,
                    carryScenario == "future-sale" ? effectiveDate.AddDays(1) : effectiveDate.AddDays(-1), sourceRecord.Account,
                    carryScenario == "other-lot" ? Guid.NewGuid()
                        : carryScenario is "ancestor-earlier" or "ancestor-unchanged" or "ancestor-later"
                            or "legacy-ancestor-earlier" or "legacy-birth-ancestor-earlier"
                            ? ancestorId : source.TaxLotRecordId,
                    source.LotId, 1m, 1m, source.Acquisition.HoldingPeriodStartDate.AddDays(carryScenario switch
                    { "unchanged" or "ancestor-unchanged" => 0, "later" or "ancestor-later" => 1, _ => -1 }),
                    "reviewed-wash-sale-policy", 30, WashSaleReplacementScope.LedgerBook, fixture.Request.ProjectedAtUtc)];
            deferralStore.ListWashSaleDeferralsAsync(source.LedgerBookId, DateOnly.MinValue, DateOnly.MaxValue,
                Arg.Any<CancellationToken>()).Returns(deferrals);
        }
        ledger.GetLedgerBookAsync(source.LedgerBookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(
            fixture.Book.LedgerBookId, fixture.Book.FundProfileId, fixture.Book.FundStructureNodeId, fixture.Book.FundStructureNodeKind,
            fixture.Book.DisplayName, fixture.Book.BaseCurrency, fixture.Book.CreatedAt, fixture.Book.UpdatedAt,
            AccountingBasis: fixture.Book.AccountingBasis, AccountingPolicyId: fixture.Book.AccountingPolicyId,
            AccountingPolicyVersion: fixture.Book.AccountingPolicyVersion));
        var authority = Substitute.For<IAccountingPostingCandidateAuthorityBuilder>();
        AccountingPostingCandidateWriteResult? stableWrite = null;
        authority.BuildAuthoritativeCandidateWriteAsync(Arg.Any<PostingRuleJournalCandidateRequestDto>(),
                Arg.Any<AssetAccountingCandidateAuthorityContext>(), Arg.Any<CancellationToken>())
            .Returns(call => stableWrite ??= BuildSuccessorCandidateWrite(call.ArgAt<PostingRuleJournalCandidateRequestDto>(0), fixture));
        var atomic = Substitute.For<IAtomicTaxLotJournalStore>();
        AtomicTaxLotJournalCommand? committedCommand = null;
        AtomicTaxLotJournalResult? committed = null;
        atomic.AppendAssetPostingAsync(Arg.Any<AtomicTaxLotJournalCommand>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var command = call.ArgAt<AtomicTaxLotJournalCommand>(0);
            if (committed is not null)
            {
                command.CanonicalFingerprint.Should().Be(committedCommand!.CanonicalFingerprint);
                return committed with { IsExactReplay = true };
            }
            committedCommand = command;
            var write = AccountingPostingCommandValidator.NormalizeAndValidate(command.Journal,
                requirePostingCommand: true, requireExpectedVersion: true);
            var journal = new LedgerJournalEntryRecord(write.Entry, write.AggregateId, write.PeriodId, write.CommandId,
                write.CorrelationId, 1, fixture.Request.ProjectedAtUtc.AddHours(1), write.AccountingBasis,
                write.AccountingPolicyId, write.AccountingPolicyVersion, write.RuleId, write.RuleVersion, write.SourceEventId);
            committed = new AtomicTaxLotJournalResult(command.MutationBatchId, command.MutationKind,
                command.CanonicalFingerprint, false, journal, [], [], command.RetainedEvidence, CorporateAction: command.CorporateAction);
            return committed;
        });
        ledger.GetByAggregateAsync(source.LedgerBookId, Arg.Any<CancellationToken>())
            .Returns(_ => committed is null ? [] : new[] { committed.Journal });
        var spineService = new AssetAccountingEventSpineService(eventStore, positions, securities, books, policies,
            configuration, authority, ledger, securityProjections);

        void ChangeSecurityAuthority()
        {
            if (securityScenario == "source")
                securityProjections.GetProjectionAsync(source.SecurityId, Arg.Any<CancellationToken>())
                    .Returns(sourceProjection with { DisplayName = "Changed without the reviewed hash" });
            else if (securityScenario == "target")
                securityProjections.GetProjectionAsync(target.Lot.SecurityId, Arg.Any<CancellationToken>())
                    .Returns(targetProjection with { Provenance = JsonSerializer.SerializeToElement(new { changed = true }) });
            else if (securityScenario == "missing-provider")
                spineService = new AssetAccountingEventSpineService(eventStore, positions, securities, books, policies,
                    configuration, authority, ledger);
        }
        if (securityScenario is not null && !changeAfterProjection)
        {
            ChangeSecurityAuthority();
            var project = () => spineService.ProjectAsync(fixture.Request);
            await project.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Security Master*");
            retained.Should().BeEmpty();
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        var sourceIsEffective = sourceEffectiveFromDayOffset is null or <= 0
            && sourceEffectiveToDayOffset is null or >= 0;
        if (sourceEffectiveFromDayOffset.HasValue)
            sourceSecurity.EffectiveFrom.Should().BeOnOrBefore(fixture.Request.ProjectionLineage.GeneratedAtUtc,
                "the source-date regression must pass the accounting-timestamp check");
        if (!sourceIsEffective && !retainProjectionBeforeSourceCheck)
        {
            var project = () => spineService.ProjectAsync(fixture.Request);
            await project.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Source Security Master record is not effective on the corporate-action date.");
            retained.Should().BeEmpty("invalid source authority must fail before any lifecycle stage is retained");
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        var projected = await spineService.ProjectAsync(fixture.Request);
        if (retainProjectionBeforeSourceCheck)
            securities.GetRecordedByIdAsOfAsync(source.SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
                .Returns(sourceSecurity);
        if (!sourceIsEffective)
        {
            var draft = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            {
                LotMutation = mapped.Projection.LotMutation
            });
            await draft.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Source Security Master record is not effective on the corporate-action date.");
            retained.Should().HaveCount(2, "a retained projection must not bypass current source authority before Drafted");
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        if (securityScenario is not null)
        {
            ChangeSecurityAuthority();
            var draft = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            {
                LotMutation = mapped.Projection.LotMutation
            });
            await draft.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Security Master*");
            retained.Should().HaveCount(2);
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        if (!labelAllowsDraft)
        {
            var draft = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            {
                LotMutation = mapped.Projection.LotMutation
            });
            if (labelProviderMissing)
                await draft.Should().ThrowAsync<NotSupportedException>();
            else
                await draft.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lot label is already retained*");
            retained.Should().HaveCount(2, "a retained label must be rejected before Drafted or journal posting");
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            labelLots.Clear();
            labelProviderMissing = false;
        }
        var omitSuccessors = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture));
        await omitSuccessors.Should().ThrowAsync<InvalidOperationException>();
        retained.Should().HaveCount(2, "omitting the retained successor plan must fail before Drafted is appended");
        if (!carryAllowsDraft)
        {
            var draft = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            {
                LotMutation = mapped.Projection.LotMutation
            });
            await draft.Should().ThrowAsync<InvalidOperationException>().WithMessage("*holding-period carry*");
            retained.Should().HaveCount(2, "unproved holding-period carry cannot append a Drafted or Approved stage");
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        if (!successorIsEffective)
        {
            var draft = () => spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            {
                LotMutation = mapped.Projection.LotMutation
            });
            await draft.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Successor Security Master record is not effective on the corporate-action date.");
            retained.Should().HaveCount(2, "out-of-period successor authority cannot append a Drafted or Approved stage");
            await authority.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
            await atomic.DidNotReceiveWithAnyArgs().AppendAssetPostingAsync(default!, default);
            return;
        }
        var drafted = await spineService.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
        {
            LotMutation = mapped.Projection.LotMutation
        });
        var candidate = drafted.Spine.DraftedCandidate!;
        var reviewed = candidate.AccountingTimestamp.AddMinutes(10);
        var approval = fixture.Request.RetainedEvidence.Single(item => item.SubjectType == AssetAccountingEvidenceSubjects.Event) with
        {
            EvidenceId = "successor-posting-approval",
            EvidenceUri = "evidence://successors/approval",
            ReviewedBy = "approver",
            ReviewedAtUtc = reviewed,
            RetainedAtUtc = reviewed,
            SourceReference = "successor-approval",
            SubjectType = AssetAccountingEvidenceSubjects.PostingApproval,
            SubjectId = AssetAccountingEvidenceSubjects.PostingApprovalSubjectId(candidate.SourceEventId!.Value,
                candidate.EconomicEvent!.EventVersion, candidate.FundProfileId, source.LedgerBookId, candidate.PeriodId,
                candidate.AccountingBasis, "successor-approval", drafted.Spine.DraftedCandidateFingerprint!, candidate.TenantId, candidate.CompanyId)
        };
        var request = new PostPostingRuleJournalCandidateRequestDto(candidate, "approver", "successor-approval")
        { ApprovalEvidence = [approval] };
        var postService = new AccountingPostingCandidatePostService(Substitute.For<IAccountingPostingCandidateWriteBuilder>(),
            ledger, atomic, eventStore, authority);

        var posted = await postService.PostCandidateAsync(request);
        var replay = await postService.PostCandidateAsync(request);

        projected.Spine.SpineVersion.Should().Be(2);
        drafted.Spine.DraftedLotMutation!.CorporateAction.Should().BeEquivalentTo(instruction);
        posted.WasReplay.Should().BeFalse();
        replay.WasReplay.Should().BeTrue();
        replay.PostedJournal.Should().BeEquivalentTo(posted.PostedJournal);
        committedCommand!.MutationKind.Should().Be(AtomicTaxLotMutationKind.CorporateAction);
        committedCommand.CorporateAction.Should().BeEquivalentTo(instruction);
        committedCommand.Journal.PostingCommand!.ApprovalState.Should().Be(AccountingPostingApprovalStateDto.Approved);
        committedCommand.Journal.PostingCommand.Actor.Should().Be("approver");
        committedCommand.Journal.Entry.Lines.Should().OnlyContain(line => line.Account.FinancialAccountId == "custody-main");
        committedCommand.Journal.Entry.Metadata.Tags![OpenLotSuccessors.JournalFingerprintTag]
            .Should().Be(OpenLotSuccessors.Fingerprint(instruction));
        retained.Should().HaveCount(5);
        retained[5].Projection.Stages.Select(item => item.Stage).Should().Equal(AssetAccountingLifecycleStageDto.Expected,
            AssetAccountingLifecycleStageDto.Projected, AssetAccountingLifecycleStageDto.Drafted,
            AssetAccountingLifecycleStageDto.Approved, AssetAccountingLifecycleStageDto.Posted);
        retained[5].Projection.TaxLotMutationBatchId.Should().Be(posted.TaxLotMutationBatchId);
        await atomic.Received(2).AppendAssetPostingAsync(Arg.Any<AtomicTaxLotJournalCommand>(), Arg.Any<CancellationToken>());
    }

    private static SecurityProjectionRecord SuccessorSecurityProjection(SecurityDetailDto security)
        => new(security.SecurityId, security.AssetClass, security.Status, security.DisplayName, security.Currency,
            "ISIN", security.SecurityId.ToString("N"), security.CommonTerms, security.AssetSpecificTerms,
            JsonSerializer.SerializeToElement(new { }), security.Version, security.EffectiveFrom, security.EffectiveTo,
            security.Identifiers, security.Aliases);

    private static AtomicTaxLotJournalResult BuildLegacySuccessorBirthReceipt(
        LedgerTaxLotRecord target, LedgerTaxLotRecord predecessor, OpenLotSuccessorInstructionDto instruction)
    {
        var batchId = target.OriginatingMutationBatchId!.Value;
        var journalId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        const string description = "Retained legacy successor birth";
        var amount = predecessor.ToOpenLot().OpenFunctionalCostBasis;
        var journal = new JournalEntry(journalId, target.CreatedAt, description,
            [new LedgerEntry(Guid.NewGuid(), journalId, target.CreatedAt, target.Account, amount, 0m, description),
             new LedgerEntry(Guid.NewGuid(), journalId, target.CreatedAt, predecessor.Account, 0m, amount, description)]);
        var closed = predecessor with { OpenQuantity = 0m, Version = predecessor.Version + 1 };
        var mutations = new[]
        {
            new LedgerTaxLotMutationRecord(Guid.NewGuid(), batchId, AtomicTaxLotMutationKind.CorporateAction,
                predecessor.TaxLotRecordId, predecessor.LotId, 0, predecessor.OpenQuantity, -predecessor.OpenQuantity,
                0m, predecessor.UnitCost, amount, predecessor.Version, closed.Version, "predecessor-evidence", journalId,
                eventId, predecessor.Acquisition!.Evidence, target.CreatedAt, predecessor, closed),
            new LedgerTaxLotMutationRecord(Guid.NewGuid(), batchId, AtomicTaxLotMutationKind.CorporateAction,
                target.TaxLotRecordId, target.LotId, 1, 0m, target.OriginalQuantity, target.OriginalQuantity,
                target.UnitCost, amount, 0, 1, "successor-evidence", journalId, eventId, target.Acquisition!.Evidence,
                target.CreatedAt, null, target)
        };
        return new AtomicTaxLotJournalResult(batchId, AtomicTaxLotMutationKind.CorporateAction, new string('a', 64), false,
            new LedgerJournalEntryRecord(journal, target.LedgerBookId, Guid.NewGuid(), null, null, 1, target.CreatedAt),
            [closed, target], mutations, target.Acquisition.Evidence,
            CorporateAction: instruction with { ExpectedLot = predecessor.ToOpenLot() });
    }

    private static AccountingPostingCandidateWriteResult BuildSuccessorCandidateWrite(
        PostingRuleJournalCandidateRequestDto request, Fixture fixture)
    {
        var result = BuildPreApprovedCandidateWrite(request);
        var write = result.Write!;
        var command = write.PostingCommand! with
        {
            ApprovalState = AccountingPostingApprovalStateDto.Pending,
            ApprovalId = null,
            Actor = request.Actor,
            ExpectedVersion = request.ExpectedPeriodVersion,
            BookContext = request.BookContext,
            BookPositionId = request.BookPositionId,
            EconomicEvent = request.EconomicEvent,
            ProjectionLineage = request.ProjectionLineage,
            RulePackReference = request.RulePackReference,
            LotCorporateAction = request.AssetLotMutation!.CorporateAction,
            LotCapitalReturn = request.AssetLotMutation.CapitalReturn,
            Evidence = request.RetainedEvidence.Select(item => new AccountingPostingEvidenceReferenceDto(
                item.EvidenceId, item.EvidenceUri, AccountingPostingEvidenceKindDto.Source, item.SourceSystem,
                item.RetainedAtUtc, item.RetainedBy, item.SubjectId, item.ContentHashSha256,
                SourceReference: item.SourceReference, Reviewer: item.ReviewedBy, ReviewedAtUtc: item.ReviewedAtUtc,
                EffectiveDate: item.EffectiveDate, EvidenceVersion: item.EvidenceVersion, ReviewStatus: item.ReviewStatus,
                SubjectType: item.SubjectType)).ToArray()
        };
        var generated = BuildMatchingDryRun(fixture).GeneratedPostingLines;
        var lines = write.Entry.Lines.Select((line, index) =>
        {
            var dimensions = generated[index].Dimensions!;
            return new LedgerEntry(line.EntryId, line.JournalEntryId,
                line.Timestamp, new LedgerAccount(generated[index].AccountPath, LedgerAccountType.Asset, FinancialAccountId: "custody-main"),
                line.Debit, line.Credit, line.Description,
                new LedgerLineDimensionSet(dimensions.FundId, dimensions.EntityId, dimensions.SleeveId,
                    dimensions.StrategyId, dimensions.InvestorId, dimensions.CapitalAccountId, dimensions.InstrumentId,
                    dimensions.TaxLotId, dimensions.CostCenterId, dimensions.CounterpartyId, dimensions.ExternalGlDimensions,
                    dimensions.OrganizationId, dimensions.PortfolioId, dimensions.BookId, dimensions.AccountId,
                    dimensions.CustomerId, dimensions.VendorId, dimensions.ProjectId)
                { PositionId = dimensions.PositionId });
        }).ToArray();
        var metadata = write.Entry.Metadata with
        {
            SecurityId = request.EconomicEvent!.SecurityId,
            IdempotencyKey = command.IdempotencyKey,
            FinancialAccountId = "custody-main"
        };
        var entry = new JournalEntry(write.Entry.JournalEntryId, write.Entry.Timestamp, write.Entry.Description, lines, metadata);
        return new AccountingPostingCandidateWriteResult(result.Candidate with
        {
            PostingCommand = command,
            GeneratedPostingLines = generated,
            ResolvedAccounts = FixtureBindings(generated, lines),
            BookContext = request.BookContext,
            BookPositionId = request.BookPositionId,
            EconomicEvent = request.EconomicEvent,
            ProjectionLineage = request.ProjectionLineage,
            RulePackReference = request.RulePackReference
        }, write with { PostingCommand = command, CommandId = command.CommandId, Entry = entry });
    }

    [Fact]
    public async Task PostCandidateAsync_DuplicateTypedEvidenceIds_FailsBeforeLedgerRead()
    {
        var eventId = Guid.NewGuid();
        var bookId = Guid.NewGuid();
        var effectiveDate = new DateOnly(2026, 6, 30);
        var reviewedAt = DateTimeOffset.Parse("2026-07-01T12:00:00Z");
        var source = new RetainedEvidenceIdentityDto(
            "duplicate-source", "evidence://asset/duplicate-source", new string('a', 64),
            "Custodian", "source-entity", RetainedEvidenceIdentityValidator.AcceptedReviewStatus,
            "controller", reviewedAt, effectiveDate, 1, reviewedAt.AddMinutes(1), "retention-service",
            AssetAccountingEvidenceSubjects.Event, eventId.ToString("D"));
        var approvalSubject = AssetAccountingEvidenceSubjects.PostingApprovalSubjectId(
            eventId, "fund-alpha", bookId, null, null);
        var approval = source with
        {
            EvidenceId = "approval-1",
            EvidenceUri = "evidence://asset/approval-1",
            SourceSystem = "FinancialOperations",
            SourceReference = "approval-1",
            ReviewedBy = "approver",
            SubjectType = AssetAccountingEvidenceSubjects.PostingApproval,
            SubjectId = approvalSubject
        };
        var candidate = new PostingRuleJournalCandidateRequestDto(
            "fund-alpha", AssetAccountingEventTypeNames.For(AssetAccountingEventKindDto.Valuation),
            100m, "USD", effectiveDate, "preparer", bookId, Guid.NewGuid(), reviewedAt,
            "valuation", LedgerBookId: bookId, SourceEventId: eventId)
        {
            RetainedEvidence = [source, source]
        };
        var ledger = Substitute.For<ILedgerJournalStore>();
        var service = new AccountingPostingCandidatePostService(
            Substitute.For<IAccountingPostingCandidateWriteBuilder>(), ledger);

        var act = () => service.PostCandidateAsync(new PostPostingRuleJournalCandidateRequestDto(
            candidate, "approver", "approval-1")
        {
            ApprovalEvidence = [approval]
        });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*duplicate evidence ids*");
        await ledger.DidNotReceiveWithAnyArgs().GetLedgerBookAsync(default, default);
    }

    [Theory]
    [InlineData(AssetAccountingEventKindDto.Acquisition)]
    [InlineData(AssetAccountingEventKindDto.Capitalization)]
    [InlineData(AssetAccountingEventKindDto.Valuation)]
    [InlineData(AssetAccountingEventKindDto.Income)]
    [InlineData(AssetAccountingEventKindDto.CorporateAction)]
    [InlineData(AssetAccountingEventKindDto.Impairment)]
    [InlineData(AssetAccountingEventKindDto.DepreciationAmortization)]
    [InlineData(AssetAccountingEventKindDto.Disposal)]
    public async Task ProjectAsync_AllEventKinds_ResolveRecordedAuthorityAndAppendSeparateExpectedThenProjected(
        AssetAccountingEventKindDto eventKind)
    {
        var fixture = BuildFixture(eventKind);
        if (eventKind == AssetAccountingEventKindDto.Disposal)
        {
            var lot = BuildAdjustedDisposalLot(fixture, face: true, adjustedBasis: fixture.Request.EventAmount);
            fixture = fixture with
            {
                Request = fixture.Request with
                { Disposal = BuildDisposalInstruction(fixture, lot, lot.OpenQuantity, fixture.Request.EventAmount, "Fifo") }
            };
        }
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.AppendAsync(
                Arg.Any<AssetAccountingEventSpineDto>(), Arg.Any<long>(), fixture.Position.Version, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var projection = call.ArgAt<AssetAccountingEventSpineDto>(0);
                var fingerprint = Convert.ToHexString(SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(projection, CanonicalJsonOptions)))
                    .ToLowerInvariant();
                return new AssetAccountingEventAppendResult(projection, fingerprint, WasReplay: false);
            });
        var positionStore = Substitute.For<IInstrumentPositionProjectionStore>();
        positionStore.GetBookPositionAsync(fixture.Position.PositionId, Arg.Any<CancellationToken>())
            .Returns(fixture.Position);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(
                fixture.Security.SecurityId,
                fixture.Request.ProjectionLineage.GeneratedAtUtc,
                Arg.Any<CancellationToken>())
            .Returns(fixture.Security);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.GetBookAsOfAsync(fixture.Book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns([fixture.Period]);
        var service = new AssetAccountingEventSpineService(
            eventStore,
            positionStore,
            securityMaster,
            books,
            Substitute.For<IAccountingPolicyService>(),
            Substitute.For<IAccountingConfigurationService>(),
            Substitute.For<IAccountingPostingCandidateAuthorityBuilder>(),
            Substitute.For<ILedgerJournalStore>());

        var result = await service.ProjectAsync(fixture.Request);

        result.WasReplay.Should().BeFalse();
        result.Spine.Disposal.Should().Be(fixture.Request.Disposal);
        result.Spine.Stages.Select(static stage => stage.Stage).Should().Equal(
            AssetAccountingLifecycleStageDto.Expected,
            AssetAccountingLifecycleStageDto.Projected);
        await eventStore.Received(1).AppendAsync(
            Arg.Is<AssetAccountingEventSpineDto>(spine =>
                spine.SpineVersion == 1 &&
                spine.Stages.Count == 1 &&
                spine.Stages[0].Stage == AssetAccountingLifecycleStageDto.Expected &&
                spine.ProjectedEffect == null),
            0,
            fixture.Position.Version,
            Arg.Any<CancellationToken>());
        await eventStore.Received(1).AppendAsync(
            Arg.Is<AssetAccountingEventSpineDto>(spine =>
                spine.SpineVersion == 2 &&
                spine.Stages.Count == 2 &&
                spine.Stages[1].Stage == AssetAccountingLifecycleStageDto.Projected &&
                spine.ProjectedEffect != null),
            1,
            fixture.Position.Version,
            Arg.Any<CancellationToken>());
        await securityMaster.Received(1).GetRecordedByIdAsOfAsync(
            fixture.Security.SecurityId,
            fixture.Request.ProjectionLineage.GeneratedAtUtc,
            Arg.Any<CancellationToken>());
        await securityMaster.DidNotReceive().GetRecordedByIdAsOfAsync(
            fixture.Security.SecurityId,
            fixture.Request.ProjectedAtUtc,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProjectAsync_DuplicateEvidenceIds_FailsBeforeAnyAuthorityRead()
    {
        var fixture = BuildFixture();
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        var service = new AssetAccountingEventSpineService(
            Substitute.For<IAssetAccountingEventProjectionStore>(),
            Substitute.For<IInstrumentPositionProjectionStore>(),
            securityMaster,
            Substitute.For<ILedgerBookService>(),
            Substitute.For<IAccountingPolicyService>(),
            Substitute.For<IAccountingConfigurationService>(),
            Substitute.For<IAccountingPostingCandidateAuthorityBuilder>(),
            Substitute.For<ILedgerJournalStore>());
        var request = fixture.Request with
        {
            RetainedEvidence = [fixture.Request.RetainedEvidence[0], fixture.Request.RetainedEvidence[0]]
        };

        var act = () => service.ProjectAsync(request);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*duplicate evidence ids*");
        await securityMaster.DidNotReceiveWithAnyArgs()
            .GetRecordedByIdAsOfAsync(default, default, default);
    }

    [Fact]
    public async Task ProjectAsync_RewrittenEvidenceMetadata_FailsAgainstAuthoritativePositionSnapshot()
    {
        var fixture = BuildFixture();
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        var positionStore = Substitute.For<IInstrumentPositionProjectionStore>();
        positionStore.GetBookPositionAsync(fixture.Position.PositionId, Arg.Any<CancellationToken>())
            .Returns(fixture.Position);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(
                fixture.Security.SecurityId,
                fixture.Request.ProjectionLineage.GeneratedAtUtc,
                Arg.Any<CancellationToken>())
            .Returns(fixture.Security);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.GetBookAsOfAsync(fixture.Book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns([fixture.Period]);
        var service = new AssetAccountingEventSpineService(
            eventStore,
            positionStore,
            securityMaster,
            books,
            Substitute.For<IAccountingPolicyService>(),
            Substitute.For<IAccountingConfigurationService>(),
            Substitute.For<IAccountingPostingCandidateAuthorityBuilder>(),
            Substitute.For<ILedgerJournalStore>());
        var rewritten = fixture.Request.RetainedEvidence[0] with
        {
            EvidenceUri = "evidence://asset/caller-rewritten-location",
            ReviewedBy = "caller-rewritten-reviewer"
        };

        var act = () => service.ProjectAsync(fixture.Request with { RetainedEvidence = [rewritten] });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not retain every exact evidence identity*");
        await eventStore.DidNotReceiveWithAnyArgs().AppendAsync(default!, default, default, default);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-25)]
    public async Task ProjectAsync_NonPositiveEventAmount_FailsBeforeAnyAuthorityRead(decimal eventAmount)
    {
        var fixture = BuildFixture();
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        var service = BuildService(securityMaster: securityMaster);

        var act = () => service.ProjectAsync(fixture.Request with { EventAmount = eventAmount });

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("*positive asset accounting event amount*");
        await securityMaster.DidNotReceiveWithAnyArgs()
            .GetRecordedByIdAsOfAsync(default, default, default);
    }

    [Fact]
    public async Task BuildPostingCandidateAsync_NonPositiveEventAmount_FailsBeforeStoreRead()
    {
        var fixture = BuildFixture();
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        var service = BuildService(eventStore: eventStore);

        var act = () => service.BuildPostingCandidateAsync(
            BuildCandidateRequest(fixture) with { EventAmount = 0m });

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("*positive asset accounting event amount*");
        await eventStore.DidNotReceiveWithAnyArgs().GetAsync(default, default, default, default);
    }

    [Fact]
    public async Task BuildPostingCandidateAsync_FaceAcquisitionWithoutMethod_FailsBeforeStoreRead()
    {
        var fixture = BuildFixture(AssetAccountingEventKindDto.Acquisition);
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        var service = BuildService(eventStore: eventStore);
        var request = BuildCandidateRequest(fixture) with
        {
            LotMutation = new AssetLotMutationInstructionDto(AssetLotMutationIntentDto.Acquire,
                new AssetAcquisitionLotDto(Guid.NewGuid(), "incomplete-face-acquisition",
                    fixture.Request.EconomicEvent.EffectiveDate, 1m, fixture.Request.EventAmount,
                    "assets/investments", OriginalFace: 100m, BookedFactor: 1m, ParBasis: 100m))
        };

        var act = () => service.BuildPostingCandidateAsync(request);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*explicit amortization method*");
        await eventStore.DidNotReceiveWithAnyArgs().GetAsync(default, default, default, default);
        await eventStore.DidNotReceiveWithAnyArgs().AppendAsync(default!, default, default, default);
    }

    [Fact]
    public async Task BuildPostingCandidateAsync_MismatchedAmountAgainstRetainedSnapshot_FailsClosed()
    {
        var fixture = BuildFixture();
        var projectedSpine = BuildProjectedSpine(fixture);
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.GetAsync(projectedSpine.EventId, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new AssetAccountingEventProjectionRecord(projectedSpine, ComputeFingerprint(projectedSpine)));
        var service = BuildService(eventStore: eventStore);

        var act = () => service.BuildPostingCandidateAsync(
            BuildCandidateRequest(fixture) with { EventAmount = 250m });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*amount does not match the retained Projected snapshot*");
        await eventStore.DidNotReceiveWithAnyArgs().AppendAsync(default!, default, default, default);
    }

    [Fact]
    public void Canonicalize_ReviewedCorrectionRebuildMatchesRetainedPendingDraft()
    {
        var fixture = BuildFixture();
        var approval = new LedgerAdjustmentApprovalMetadataDto("review-original-entry",
            LedgerAdjustmentApprovalStatusDto.Approved, "independent-reviewer",
            fixture.Request.ProjectedAtUtc, "retained-entry-correction");
        var request = BuildCandidateRequest(fixture);
        var raw = BuildPreApprovedCandidateWrite(new PostingRuleJournalCandidateRequestDto(
            fixture.Book.FundProfileId, AssetAccountingEventTypeNames.For(fixture.Request.EventKind),
            fixture.Request.EventAmount, fixture.Request.Currency, fixture.Request.EconomicEvent.EffectiveDate,
            request.Actor, fixture.Book.LedgerBookId, fixture.Period.PeriodId, request.AccountingTimestamp,
            "Reviewed correction", LedgerBookId: fixture.Book.LedgerBookId,
            SourceEventId: fixture.Request.EconomicEvent.EventId, SourceJournalEntryId: Guid.NewGuid(),
            PostingKind: LedgerPostingKindDto.Adjustment, AdjustmentApproval: approval));
        var pending = raw.Write!.PostingCommand! with { ApprovalState = AccountingPostingApprovalStateDto.Pending, ApprovalId = null };
        var retainedInput = new AccountingPostingCandidateWriteResult(raw.Candidate with { PostingCommand = pending },
            raw.Write with { PostingCommand = pending });
        var retained = AssetAccountingCandidateCanonicalizer.Canonicalize(retainedInput,
            fixture.Book.LedgerBookId, fixture.Request.EconomicEvent.EventId, 1, 3);
        var rebuilt = AssetAccountingCandidateCanonicalizer.Canonicalize(raw,
            fixture.Book.LedgerBookId, fixture.Request.EconomicEvent.EventId, 1, 3);

        AssetAccountingEventSpineValidator.CanonicalPayloadFingerprint(rebuilt.Candidate).Should()
            .Be(AssetAccountingEventSpineValidator.CanonicalPayloadFingerprint(retained.Candidate));
        rebuilt.Candidate.PostingCommand!.ApprovalState.Should().Be(AccountingPostingApprovalStateDto.Pending);
        rebuilt.Candidate.PostingCommand.ApprovalId.Should().BeNull();
        rebuilt.Write!.PostingCommand.Should().Be(rebuilt.Candidate.PostingCommand);
        rebuilt.Write.AdjustmentApproval.Should().Be(approval);
        raw.Write.PostingCommand!.ApprovalState.Should().Be(AccountingPostingApprovalStateDto.Approved);
    }

    [Fact]
    public async Task BuildPostingCandidateAsync_ResolvesAllAuthoritiesAndDraftsPendingCandidate()
    {
        var fixture = BuildFixture();
        var projectedSpine = BuildProjectedSpine(fixture);
        var sourceFingerprint = ComputeFingerprint(projectedSpine);
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.GetAsync(projectedSpine.EventId, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new AssetAccountingEventProjectionRecord(projectedSpine, sourceFingerprint));
        eventStore.AppendAsync(
                Arg.Any<AssetAccountingEventSpineDto>(), 2, fixture.Position.Version, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var projection = call.ArgAt<AssetAccountingEventSpineDto>(0);
                return new AssetAccountingEventAppendResult(
                    projection, ComputeFingerprint(projection), WasReplay: false);
            });
        var positionStore = Substitute.For<IInstrumentPositionProjectionStore>();
        positionStore.GetBookPositionAsync(fixture.Position.PositionId, Arg.Any<CancellationToken>())
            .Returns(fixture.Position);
        var request = BuildCandidateRequest(fixture);
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetRecordedByIdAsOfAsync(
                fixture.Security.SecurityId, request.AccountingTimestamp, Arg.Any<CancellationToken>())
            .Returns(fixture.Security);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.GetBookAsOfAsync(fixture.Book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns([fixture.Period]);
        var policyService = Substitute.For<IAccountingPolicyService>();
        policyService.ResolvePolicyAsync(Arg.Any<AccountingPolicyQuery>(), Arg.Any<CancellationToken>())
            .Returns(BuildPolicy());
        var configurationService = Substitute.For<IAccountingConfigurationService>();
        configurationService.DryRunPostingRuleAsync(Arg.Any<RuleDryRunRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(BuildMatchingDryRun(fixture));
        AssetAccountingCandidateAuthorityContext? capturedAuthority = null;
        var authorityBuilder = Substitute.For<IAccountingPostingCandidateAuthorityBuilder>();
        authorityBuilder.BuildAuthoritativeCandidateWriteAsync(
                Arg.Any<PostingRuleJournalCandidateRequestDto>(),
                Arg.Any<AssetAccountingCandidateAuthorityContext>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedAuthority = call.ArgAt<AssetAccountingCandidateAuthorityContext>(1);
                return BuildPreApprovedCandidateWrite(call.ArgAt<PostingRuleJournalCandidateRequestDto>(0));
            });
        var service = new AssetAccountingEventSpineService(
            eventStore,
            positionStore,
            securityMaster,
            books,
            policyService,
            configurationService,
            authorityBuilder,
            Substitute.For<ILedgerJournalStore>());

        var result = await service.BuildPostingCandidateAsync(request);

        result.Candidate.PostingCommand!.ApprovalState.Should().Be(AccountingPostingApprovalStateDto.Pending);
        result.Candidate.PostingCommand.ApprovalId.Should().BeNull();
        result.Spine.SpineVersion.Should().Be(3);
        result.Spine.Stages.Select(static stage => stage.Stage).Should().Equal(
            AssetAccountingLifecycleStageDto.Expected,
            AssetAccountingLifecycleStageDto.Projected,
            AssetAccountingLifecycleStageDto.Drafted);
        result.Spine.PostedJournalImpact.Should().BeNull();
        result.Spine.TaxLotMutationBatchId.Should().BeNull();
        result.Spine.DraftedCandidate.Should().NotBeNull();
        result.Spine.DraftedCandidateFingerprint.Should().Be(
            AssetAccountingEventSpineValidator.CanonicalPayloadFingerprint(result.Spine.DraftedCandidate!));
        result.Spine.DraftedCandidateResultFingerprint.Should().Be(
            AssetAccountingEventSpineValidator.CanonicalPayloadFingerprint(result.Spine.DraftedCandidateResult!));
        capturedAuthority.Should().NotBeNull();
        capturedAuthority!.SourceProjectionFingerprint.Should().Be(sourceFingerprint);
        capturedAuthority.SourceSpineVersion.Should().Be(2);
        capturedAuthority.DraftSpineVersion.Should().Be(3);
        capturedAuthority.ExpectedBookPositionVersion.Should().Be(fixture.Position.Version);
        capturedAuthority.ExpectedPeriodVersion.Should().Be(fixture.Period.Version);
        capturedAuthority.RulePackId.Should().Be("pack-asset");
        capturedAuthority.RulePackVersion.Should().Be("v7");
        capturedAuthority.SecurityVersion.Should().Be(fixture.Security.Version,
            "the candidate builder stamps Security Master lineage at the version the spine resolved and asserted Active");
        await eventStore.Received(1).AppendAsync(
            Arg.Is<AssetAccountingEventSpineDto>(spine =>
                spine.SpineVersion == 3 &&
                spine.PostedJournalImpact == null &&
                spine.DraftedCandidate != null &&
                spine.DraftedCandidateResult != null),
            2,
            fixture.Position.Version,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(AssetAccountingLifecycleStageDto.Expected)]
    [InlineData(AssetAccountingLifecycleStageDto.Projected)]
    [InlineData(AssetAccountingLifecycleStageDto.Drafted)]
    [InlineData(AssetAccountingLifecycleStageDto.Approved)]
    [InlineData(AssetAccountingLifecycleStageDto.Posted)]
    public async Task AppendLifecycleStageAsync_NonEvidenceOnlyStage_IsRejected(
        AssetAccountingLifecycleStageDto stage)
    {
        var fixture = BuildFixture();
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        var service = BuildService(eventStore: eventStore);

        var act = () => service.AppendLifecycleStageAsync(
            BuildLifecycleRequest(fixture, stage));

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("*Only Reconciled and Reported*");
        await eventStore.DidNotReceiveWithAnyArgs().GetAsync(default, default, default, default);
    }

    [Fact]
    public async Task AppendLifecycleStageAsync_ReconciledWithoutRetainedPostedAttestation_FailsClosed()
    {
        var fixture = BuildFixture();
        var projectedSpine = BuildProjectedSpine(fixture);
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.GetAsync(projectedSpine.EventId, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new AssetAccountingEventProjectionRecord(projectedSpine, ComputeFingerprint(projectedSpine)));
        var service = BuildService(eventStore: eventStore);

        var act = () => service.AppendLifecycleStageAsync(
            BuildLifecycleRequest(fixture, AssetAccountingLifecycleStageDto.Reconciled));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*requires a retained Posted attestation*");
        await eventStore.DidNotReceiveWithAnyArgs().AppendAsync(default!, default, default, default);
    }

    [Theory]
    [InlineData("Fifo", false, false)]
    [InlineData("Lifo", false, false)]
    [InlineData("Hifo", false, false)]
    [InlineData("SpecificId", false, false)]
    [InlineData("AverageCost", false, false)]
    [InlineData("Fifo", true, false)]
    [InlineData("Lifo", true, false)]
    [InlineData("Hifo", true, false)]
    [InlineData("SpecificId", true, false)]
    [InlineData("AverageCost", true, false)]
    [InlineData("Fifo", false, true)]
    [InlineData("Fifo", true, true)]
    public async Task BuildPostingCandidateAsync_AdjustedBasis_RetainsCurrentReliefAndAcquisitionFacts(
        string method, bool full, bool face)
    {
        const decimal adjustedBasis = 360.024691357802m;
        var quantity = full ? 8m : 4m;
        var expectedBasis = full ? adjustedBasis : 180.012345678901m;
        var fixture = BuildDisposalFixture(expectedBasis);
        var lot = BuildAdjustedDisposalLot(fixture, face, adjustedBasis);
        var instruction = BuildDisposalInstruction(fixture, lot, quantity, expectedBasis, method);
        var (service, _) = BuildDisposalService(fixture, [lot], [lot]);

        var result = await service.BuildPostingCandidateAsync(
            BuildCandidateRequest(fixture) with { LotMutation = instruction });

        var retained = result.Spine.DraftedLotMutation!.DisposalSelections.Should().ContainSingle().Subject;
        retained.ExpectedCostBasis.Should().Be(expectedBasis);
        retained.ExpectedUnitCost.Should().Be(25m);
        retained.ExpectedOpenQuantity.Should().Be(8m);
        retained.Quantity.Should().Be(quantity);
        lot.UnitCost.Should().Be(25m);
        lot.Acquisition!.FunctionalCostBasis.Should().Be(250m);
        lot.Acquisition.TransactionCostBasis.Should().Be(250m);
        lot.Acquisition.AcquisitionFxRateToFunctional.Should().Be(1m);
        if (face)
        {
            lot.OriginalFace.Should().Be(1_000m);
            lot.BookedFactor.Should().Be(1m);
            lot.ParBasis.Should().Be(100m);
        }
    }

    [Fact]
    public async Task BuildPostingCandidateAsync_AverageCost_CertifiesCurrentWholePoolInExactAssetScope()
    {
        var fixture = BuildDisposalFixture(120m);
        var selected = BuildAdjustedDisposalLot(fixture, face: false, adjustedBasis: 360m);
        var survivor = BuildAdjustedDisposalLot(fixture, face: false, adjustedBasis: 120m) with
        {
            TaxLotRecordId = Guid.NewGuid(),
            LotId = "later-lot",
            AcquiredDate = new DateOnly(2026, 2, 1),
            UnitCost = 15m
        };
        survivor = survivor with
        {
            Acquisition = survivor.Acquisition! with
            {
                TransactionCostBasis = 150m,
                FunctionalCostBasis = 150m,
                HoldingPeriodStartDate = survivor.AcquiredDate,
                Evidence = [survivor.Acquisition.Evidence[0] with
                {
                    SubjectId = survivor.TaxLotRecordId.ToString("D"),
                    EffectiveDate = survivor.AcquiredDate
                }]
            }
        };
        var unrelated = selected with { TaxLotRecordId = Guid.NewGuid(), BookPositionId = Guid.NewGuid() };
        var future = selected with { TaxLotRecordId = Guid.NewGuid(), AcquiredDate = new DateOnly(2026, 7, 1) };
        var instruction = BuildDisposalInstruction(fixture, selected, 4m, 120m, "AverageCost");
        var (service, _) = BuildDisposalService(fixture, [selected], [selected, survivor, unrelated, future]);

        var result = await service.BuildPostingCandidateAsync(
            BuildCandidateRequest(fixture) with { LotMutation = instruction });

        var retained = result.Spine.DraftedLotMutation!.DisposalSelections.Should().ContainSingle().Subject;
        retained.ExpectedCostBasis.Should().Be(120m,
            "the pool has 480 current basis over 16 units, so four units relieve 120");
        retained.ExpectedUnitCost.Should().Be(25m);
        survivor.UnitCost.Should().Be(15m);
    }

    [Theory]
    [InlineData("basis")]
    [InlineData("unit cost")]
    [InlineData("version")]
    [InlineData("open quantity")]
    public async Task BuildPostingCandidateAsync_StaleDisposalAssertions_FailBeforeCandidateBuild(string stale)
    {
        var fixture = BuildDisposalFixture(180m);
        var lot = BuildAdjustedDisposalLot(fixture, face: false, adjustedBasis: 360m);
        var instruction = BuildDisposalInstruction(fixture, lot, 4m, 180m, "Fifo");
        var selection = instruction.DisposalSelections[0];
        selection = stale switch
        {
            "basis" => selection with { ExpectedCostBasis = 100m },
            "unit cost" => selection with { ExpectedUnitCost = 45m },
            "version" => selection with { ExpectedVersion = selection.ExpectedVersion - 1 },
            _ => selection with { ExpectedOpenQuantity = 10m }
        };
        var (service, builder) = BuildDisposalService(fixture, [lot], [lot]);

        var act = () => service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
        {
            LotMutation = instruction with { DisposalSelections = [selection] }
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        await builder.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
    }

    private static Fixture BuildDisposalFixture(decimal basis)
    {
        var fixture = BuildFixture(AssetAccountingEventKindDto.Disposal);
        var projected = fixture.Request.ProjectedEffect with
        {
            TotalDebits = basis,
            TotalCredits = basis,
            Lines =
            [
                fixture.Request.ProjectedEffect.Lines[0] with { AccountId = "Assets:Cash", Debit = basis },
                fixture.Request.ProjectedEffect.Lines[1] with { AccountId = "Assets:Investment", Credit = basis }
            ]
        };
        return fixture with { Request = fixture.Request with { EventAmount = basis, ProjectedEffect = projected } };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedemptionDisposal_RetainsExactPlanAcrossRestartAndRefusesReplacement(bool replace)
    {
        const decimal basis = 360m;
        var fixture = BuildDisposalFixture(basis);
        var lot = BuildAdjustedDisposalLot(fixture, face: true, adjustedBasis: basis);
        var instruction = BuildDisposalInstruction(fixture, lot, lot.OpenQuantity, basis, "Fifo")
            with
        { DisposalSalePrice = 45m };
        fixture = fixture with { Request = fixture.Request with { Disposal = instruction } };
        var (service, builder) = BuildDisposalService(fixture, [lot], [lot]);
        if (replace)
        {
            var act = () => service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with
            { LotMutation = instruction with { PolicyRevision = "unreviewed-replacement" } });
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*exact reviewed lot instruction*");
            var dropped = () => service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with { LotMutation = null });
            var missingInstruction = await dropped.Should().ThrowAsync<ArgumentException>()
                .WithMessage("*complete Dispose lot instruction*");
            missingInstruction.Which.ParamName.Should().Be("LotMutation");
            await builder.DidNotReceiveWithAnyArgs().BuildAuthoritativeCandidateWriteAsync(default!, default!, default);
        }
        else
        {
            var result = await service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with { LotMutation = instruction });
            JsonSerializer.Serialize(result.Spine.Disposal).Should().Be(JsonSerializer.Serialize(instruction));
            JsonSerializer.Serialize(result.Spine.DraftedLotMutation).Should().Be(JsonSerializer.Serialize(instruction));
            var retained = JsonSerializer.Deserialize<AssetAccountingEventSpineDto>(JsonSerializer.Serialize(result.Spine))!;
            AssetAccountingEventSpineValidator.Validate(retained).Should().BeEmpty();
            var tampered = retained with { Disposal = instruction with { PolicyRevision = "changed-after-restart" } };
            AssetAccountingEventSpineValidator.Validate(tampered).Should().Contain(issue => issue.Contains("cannot be dropped or replaced"));
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Redemption_ActualMapperOutputPassesProjectedAndDraftedDisposalAuthority(int lotCount, bool retainUnsortedPlan)
    {
        var mapRequest = new CorporateActionAssetAccountingEventMapperTests().CreateRedemptionMap(
            CorporateActionAccountingTypeDto.CallRedemption, lotCount);
        var originalPlan = mapRequest.Redemption!;
        var submittedInstruction = originalPlan.Disposal with
        { DisposalSelections = originalPlan.Disposal.DisposalSelections.Reverse().ToArray() };
        mapRequest = mapRequest with { Redemption = originalPlan with { Disposal = submittedInstruction } };
        var mapper = new CorporateActionAssetAccountingEventMapper();
        var mapped = mapper.Map(mapRequest).Projection!;
        var canonicalInstruction = mapped.LotMutation!;
        canonicalInstruction.DisposalSelections.Select(selection => selection.SelectionOrdinal)
            .Should().Equal(Enumerable.Range(0, lotCount));
        var canonicalMap = mapper.Map(mapRequest with { Redemption = originalPlan }).Projection!;
        mapped.PostingIdempotencyKey.Should().Be(canonicalMap.PostingIdempotencyKey);
        JsonSerializer.Serialize(mapped.Event).Should().Be(JsonSerializer.Serialize(canonicalMap.Event));
        var retainedEvent = retainUnsortedPlan ? mapped.Event with { Disposal = submittedInstruction } : mapped.Event;
        var baseline = BuildFixture(AssetAccountingEventKindDto.Disposal);
        var scope = mapped.Event.Scope;
        var fixture = baseline with
        {
            Request = retainedEvent,
            Security = baseline.Security with { AssetClass = "Bond" },
            Position = baseline.Position with
            {
                Version = scope.ExpectedBookPositionVersion,
                BookContext = baseline.Position.BookContext with
                {
                    LedgerBookId = scope.LedgerBookId,
                    PeriodId = scope.PeriodId,
                    Dimensions = scope.Dimensions
                },
                OriginEvent = mapped.Event.EconomicEvent,
                ProjectionLineage = mapped.Event.ProjectionLineage,
                RetainedEvidence = mapped.Event.RetainedEvidence
            },
            Book = baseline.Book with { LedgerBookId = scope.LedgerBookId },
            Period = baseline.Period with
            {
                PeriodId = scope.PeriodId,
                LedgerBookId = scope.LedgerBookId,
                Version = mapped.Event.ExpectedPeriodVersion,
                PeriodNo = 8,
                Label = "August 2026",
                StartDate = new DateOnly(2026, 8, 1),
                EndDate = new DateOnly(2026, 8, 31)
            }
        };
        var lots = mapRequest.Redemption!.Lots.Select(canonical =>
        {
            var selection = canonicalInstruction.DisposalSelections.Single(item => item.TaxLotRecordId == canonical.TaxLotRecordId);
            return new LedgerTaxLotRecord(canonical.TaxLotRecordId, scope.LedgerBookId,
                new LedgerAccount(canonicalInstruction.AssetAccountId!, LedgerAccountType.Asset), canonical.LotId,
                canonical.AcquiredDate, 1m, 1m, selection.ExpectedUnitCost, "USD",
                mapped.Event.ProjectedAtUtc, mapped.Event.ProjectedAtUtc, Version: canonical.Version,
                SecurityId: canonical.SecurityId, BookPositionId: canonical.BookPositionId,
                OriginalFace: canonical.OriginalQuantity, BookedFactor: 1m, ParBasis: 100m, Acquisition: canonical.Acquisition);
        }).ToArray();
        var (service, _) = BuildDisposalService(fixture, lots, lots);
        var projected = await service.ProjectAsync(fixture.Request);
        var replay = await service.ProjectAsync(JsonSerializer.Deserialize<ProjectAssetAccountingEventRequestDto>(
            JsonSerializer.Serialize(fixture.Request))!);
        var drafted = await service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with { LotMutation = submittedInstruction });
        var retriedDraft = await service.BuildPostingCandidateAsync(BuildCandidateRequest(fixture) with { LotMutation = canonicalInstruction });

        projected.Spine.EventKind.Should().Be(AssetAccountingEventKindDto.Disposal);
        replay.WasReplay.Should().BeTrue();
        // Retained unsorted Projected receipts stay immutable. Only instruction comparisons and
        // new mapper output use ordinal order; every row field remains exact through drafting.
        JsonSerializer.Serialize(drafted.Spine.Disposal).Should().Be(JsonSerializer.Serialize(retainedEvent.Disposal));
        drafted.Spine.DraftedLotMutation!.DisposalSelections.Should().OnlyContain(item => item.Quantity == item.ExpectedOpenQuantity);
        JsonSerializer.Serialize(drafted.Spine.DraftedCandidate!.AssetLotMutation)
            .Should().Be(JsonSerializer.Serialize(canonicalInstruction));
        JsonSerializer.Serialize(retriedDraft.Spine.DraftedLotMutation)
            .Should().Be(JsonSerializer.Serialize(canonicalInstruction));
        AssetAccountingEventSpineValidator.Validate(drafted.Spine).Should().BeEmpty();
        var tampered = drafted.Spine with
        {
            Disposal = retainedEvent.Disposal! with
            {
                DisposalSelections = retainedEvent.Disposal!.DisposalSelections.Select((selection, index) =>
                index == 0 ? selection with { ExpectedCostBasis = selection.ExpectedCostBasis + 0.01m } : selection).ToArray()
            }
        };
        AssetAccountingEventSpineValidator.Validate(tampered).Should().Contain(issue => issue.Contains("cannot be dropped or replaced"));
    }

    private static LedgerTaxLotRecord BuildAdjustedDisposalLot(Fixture fixture, bool face, decimal adjustedBasis)
    {
        var lotId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var acquiredDate = new DateOnly(2026, 1, 1);
        var acquisitionEvidence = fixture.Request.RetainedEvidence[0] with
        {
            SubjectType = "OpenLotAcquisition",
            SubjectId = lotId.ToString("D"),
            EffectiveDate = acquiredDate
        };
        var acquisition = new OpenLotAcquisitionDto(
            face ? LotQuantityBasis.Face : LotQuantityBasis.Units,
            "USD", "USD", 1m, 250m, 250m, acquiredDate,
            face ? new FaceValueAcquisitionTermsDto(100m, 1m, BondAmortizationMethod.NoAmortization, null) : null,
            [acquisitionEvidence]);
        return new LedgerTaxLotRecord(lotId, fixture.Book.LedgerBookId,
            new LedgerAccount("Assets:Investment", LedgerAccountType.Asset), "adjusted-lot",
            acquiredDate, 10m, 8m, 25m, "USD", fixture.Request.ProjectedAtUtc,
            fixture.Request.ProjectedAtUtc, Version: 4, SecurityId: fixture.Security.SecurityId,
            BookPositionId: fixture.Position.PositionId,
            OriginalFace: face ? 1_000m : null, BookedFactor: face ? 1m : null, ParBasis: face ? 100m : null,
            Acquisition: acquisition,
            BasisAdjustment: new OpenLotBasisAdjustmentDto(Guid.NewGuid(),
                OpenLotBasisAdjustmentReasons.AverageCostRedistribution, 8m, adjustedBasis, adjustedBasis));
    }

    private static AssetLotMutationInstructionDto BuildDisposalInstruction(Fixture fixture,
        LedgerTaxLotRecord lot, decimal quantity, decimal basis, string method)
        => new(AssetLotMutationIntentDto.Dispose,
            DisposalSelections: [new AssetDisposalLotSelectionDto(lot.TaxLotRecordId, lot.LotId,
                lot.Version, lot.OpenQuantity, quantity, 0, fixture.Request.RetainedEvidence[0].EvidenceId,
                lot.UnitCost, basis)],
            ReliefMethod: method, PolicyRevision: "approved-policy-v2", AssetAccountId: lot.Account.ToString());

    private static (AssetAccountingEventSpineService Service, IAccountingPostingCandidateAuthorityBuilder Builder)
        BuildDisposalService(Fixture fixture, IReadOnlyList<LedgerTaxLotRecord> selectedLots,
            IReadOnlyList<LedgerTaxLotRecord> pool)
    {
        var spine = BuildProjectedSpine(fixture);
        var eventStore = Substitute.For<IAssetAccountingEventProjectionStore>();
        eventStore.GetAsync(spine.EventId, 1, 2, Arg.Any<CancellationToken>())
            .Returns(new AssetAccountingEventProjectionRecord(spine, ComputeFingerprint(spine)));
        eventStore.AppendAsync(Arg.Any<AssetAccountingEventSpineDto>(), 2, fixture.Position.Version,
                Arg.Any<CancellationToken>()).Returns(call =>
        {
            var next = call.ArgAt<AssetAccountingEventSpineDto>(0);
            return new AssetAccountingEventAppendResult(next, ComputeFingerprint(next), WasReplay: false);
        });
        var positionStore = Substitute.For<IInstrumentPositionProjectionStore>();
        positionStore.GetBookPositionAsync(fixture.Position.PositionId, Arg.Any<CancellationToken>())
            .Returns(fixture.Position);
        var security = Substitute.For<ISecurityMasterQueryService>();
        security.GetRecordedByIdAsOfAsync(fixture.Security.SecurityId,
                BuildCandidateRequest(fixture).AccountingTimestamp, Arg.Any<CancellationToken>()).Returns(fixture.Security);
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.GetBookAsOfAsync(fixture.Book.LedgerBookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(fixture.Book);
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>()).Returns([fixture.Period]);
        var policies = Substitute.For<IAccountingPolicyService>();
        policies.ResolvePolicyAsync(Arg.Any<AccountingPolicyQuery>(), Arg.Any<CancellationToken>()).Returns(BuildPolicy());
        var configuration = Substitute.For<IAccountingConfigurationService>();
        configuration.DryRunPostingRuleAsync(Arg.Any<RuleDryRunRequestDto>(), Arg.Any<CancellationToken>())
            .Returns(BuildMatchingDryRun(fixture));
        var builder = Substitute.For<IAccountingPostingCandidateAuthorityBuilder>();
        builder.BuildAuthoritativeCandidateWriteAsync(Arg.Any<PostingRuleJournalCandidateRequestDto>(),
                Arg.Any<AssetAccountingCandidateAuthorityContext>(), Arg.Any<CancellationToken>())
            .Returns(call => fixture.Request.Disposal is null
                ? BuildPreApprovedCandidateWrite(call.ArgAt<PostingRuleJournalCandidateRequestDto>(0))
                : BuildRedemptionCandidateWrite(call.ArgAt<PostingRuleJournalCandidateRequestDto>(0), fixture));
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetTaxLotsByIdsAsync(fixture.Book.LedgerBookId, Arg.Any<IReadOnlyList<Guid>>(),
            Arg.Any<CancellationToken>()).Returns(selectedLots);
        ledger.ListOpenTaxLotsAsync(fixture.Book.LedgerBookId, selectedLots[0].Account,
            Arg.Any<CancellationToken>()).Returns(pool);
        return (new AssetAccountingEventSpineService(eventStore, positionStore, security, books,
            policies, configuration, builder, ledger), builder);
    }

    private static AssetAccountingEventSpineService BuildService(
        IAssetAccountingEventProjectionStore? eventStore = null,
        ISecurityMasterQueryService? securityMaster = null)
        => new(
            eventStore ?? Substitute.For<IAssetAccountingEventProjectionStore>(),
            Substitute.For<IInstrumentPositionProjectionStore>(),
            securityMaster ?? Substitute.For<ISecurityMasterQueryService>(),
            Substitute.For<ILedgerBookService>(),
            Substitute.For<IAccountingPolicyService>(),
            Substitute.For<IAccountingConfigurationService>(),
            Substitute.For<IAccountingPostingCandidateAuthorityBuilder>(),
            Substitute.For<ILedgerJournalStore>());

    private static AssetAccountingEventSpineDto BuildProjectedSpine(Fixture fixture)
    {
        var request = fixture.Request;
        var expectedStage = new AssetAccountingStageEvidenceDto(
            AssetAccountingLifecycleStageDto.Expected,
            request.ProjectedAtUtc,
            request.Actor,
            request.RetainedEvidence,
            $"economic-event://{request.EconomicEvent.EventId:D}/{request.EconomicEvent.EventVersion}");
        var projectedStage = new AssetAccountingStageEvidenceDto(
            AssetAccountingLifecycleStageDto.Projected,
            request.ProjectedAtUtc,
            request.Actor,
            request.RetainedEvidence,
            $"projection-run://{request.ProjectionLineage.ProjectionRunId:D}");
        return new AssetAccountingEventSpineDto(
            request.EconomicEvent.EventId,
            request.EventKind,
            request.EconomicEvent.EventVersion,
            SpineVersion: 2,
            request.EconomicEvent.EffectiveDate,
            request.EventAmount,
            request.Currency,
            request.Scope,
            request.EconomicEvent,
            request.ProjectionLineage,
            request.RetainedEvidence,
            [expectedStage, projectedStage],
            request.ProjectedEffect)
        { Disposal = request.Disposal };
    }

    private static string ComputeFingerprint(AssetAccountingEventSpineDto spine)
        => Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(spine, CanonicalJsonOptions)))
            .ToLowerInvariant();

    private static AssetAccountingPostingCandidateRequestDto BuildCandidateRequest(Fixture fixture)
        => new(
            fixture.Request.EventKind,
            fixture.Request.Scope,
            fixture.Request.EconomicEvent,
            fixture.Request.ProjectionLineage,
            fixture.Request.EventAmount,
            fixture.Request.Currency,
            "drafter",
            fixture.Request.ProjectedAtUtc.AddMinutes(10),
            "valuation draft",
            ExpectedSpineVersion: 2,
            ExpectedPeriodVersion: fixture.Period.Version,
            RetainedEvidence: fixture.Request.RetainedEvidence);

    private static AppendAssetAccountingLifecycleStageRequestDto BuildLifecycleRequest(
        Fixture fixture,
        AssetAccountingLifecycleStageDto stage)
    {
        var request = fixture.Request;
        var attestedAt = request.ProjectedAtUtc.AddHours(1);
        var subjectId = AssetAccountingEvidenceSubjects.LifecycleSubjectId(
            request.EconomicEvent.EventId,
            request.Scope.FundProfileId,
            request.Scope.LedgerBookId,
            request.Scope.TenantId,
            request.Scope.CompanyId,
            "reconciliation-case-1");
        var evidence = request.RetainedEvidence[0] with
        {
            EvidenceId = "reconciliation-evidence-1",
            EvidenceUri = "evidence://asset/reconciliation-evidence-1",
            SubjectType = stage == AssetAccountingLifecycleStageDto.Reported
                ? AssetAccountingEvidenceSubjects.Report
                : AssetAccountingEvidenceSubjects.Reconciliation,
            SubjectId = subjectId
        };
        return new AppendAssetAccountingLifecycleStageRequestDto(
            request.EconomicEvent.EventId,
            request.EconomicEvent.EventVersion,
            stage,
            ExpectedSpineVersion: 2,
            ExpectedBookPositionVersion: request.Scope.ExpectedBookPositionVersion,
            request.Scope.FundProfileId,
            "reconciler",
            attestedAt,
            "reconciliation-case-1",
            [evidence]);
    }

    private static AccountingPolicyDto BuildPolicy()
        => new(
            "gaap-v1",
            AccountingBasisKindDto.Gaap,
            "v1",
            "Fund Alpha GAAP",
            new DateOnly(2026, 1, 1),
            EffectiveTo: null,
            IsDefault: true,
            RulesJson: "{}",
            CreatedAt: DateTimeOffset.Parse("2026-01-01T00:00:00Z"),
            RulePack: new AccountingPolicyRulePackDto(
                "pack-asset",
                "v7",
                [new AccountingPolicyRuleDto("rule-valuation", AccountingTreatmentKindDto.General, "v2")]));

    private static RuleDryRunResultDto BuildMatchingDryRun(Fixture fixture)
    {
        var projected = fixture.Request.ProjectedEffect;
        return new RuleDryRunResultDto(
            fixture.Book.FundProfileId,
            fixture.Book.LedgerBookId,
            AssetAccountingEventTypeNames.For(fixture.Request.EventKind),
            fixture.Request.EconomicEvent.EffectiveDate,
            fixture.Request.EventAmount,
            fixture.Request.Currency,
            IsPostingBalanced: true,
            SelectedRuleId: "rule-valuation",
            RuleMatches:
            [
                new AccountingRuleDryRunMatchDto(
                    "rule-valuation", "Valuation revaluation", "v2", 100,
                    IsMatched: true, Explanations: ["matched"], ValidationIssues: [])
            ],
            GeneratedLines: [],
            ValidationIssues: [],
            GeneratedPostingLines: projected.Lines.Select((line, index) => new GeneratedPostingLineDto(
                $"L{index + 1}", line.AccountId,
                line.Debit > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit,
                "amount", line.Debit + line.Credit, line.Currency, line.Dimensions)).ToArray());
    }

    private static AccountingPostingCandidateWriteResult BuildRedemptionCandidateWrite(
        PostingRuleJournalCandidateRequestDto request, Fixture fixture)
    {
        var baseline = BuildPreApprovedCandidateWrite(request);
        var entry = baseline.Write!.Entry;
        var generated = BuildMatchingDryRun(fixture).GeneratedPostingLines;
        var lines = fixture.Request.ProjectedEffect.Lines.Select(line => new LedgerEntry(Guid.NewGuid(),
            entry.JournalEntryId, entry.Timestamp, new LedgerAccount(line.AccountId,
                line.AccountId == "RealizedGain" ? LedgerAccountType.Revenue : LedgerAccountType.Asset),
            line.Debit, line.Credit, entry.Description,
            currency: new LedgerEntryCurrency("USD", "USD", line.Debit, line.Credit, 1m))).ToArray();
        return new AccountingPostingCandidateWriteResult(baseline.Candidate with
        {
            GeneratedPostingLines = generated,
            ResolvedAccounts = FixtureBindings(generated, lines)
        },
            baseline.Write! with
            {
                Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp,
                entry.Description, lines, entry.Metadata)
            });
    }

    private static PostingLineAccountBindingDto[] FixtureBindings(
        IReadOnlyList<GeneratedPostingLineDto> generated, IReadOnlyList<LedgerEntry> lines)
        => lines.Select((line, index) => new PostingLineAccountBindingDto(
            generated[index].LineId, generated[index].AccountPath, $"fixture:{generated[index].AccountPath}",
            line.Account.Name, line.Account.AccountType.ToString(), line.Account.Symbol, line.Account.FinancialAccountId,
            line.Account.SecurityId, line.Account.Symbol, line.Account.FinancialAccountId, line.Debit, line.Credit,
            generated[index].Currency, LedgerDimensionMapper.ToDto(line.Dimensions))).ToArray();

    private static AccountingPostingCandidateWriteResult BuildPreApprovedCandidateWrite(
        PostingRuleJournalCandidateRequestDto request)
    {
        var journalEntryId = Guid.NewGuid();
        var lineDimensions = new LedgerLineDimensionSet(
            FundId: request.FundProfileId,
            BookId: request.LedgerBookId?.ToString("D"));
        var entry = new JournalEntry(
            journalEntryId,
            request.AccountingTimestamp,
            request.Description,
            [
                new LedgerEntry(
                    Guid.NewGuid(), journalEntryId, request.AccountingTimestamp,
                    new LedgerAccount("Assets:Investment", LedgerAccountType.Asset),
                    request.EventAmount, 0m, request.Description, lineDimensions),
                new LedgerEntry(
                    Guid.NewGuid(), journalEntryId, request.AccountingTimestamp,
                    new LedgerAccount("Income:Unrealized", LedgerAccountType.Revenue),
                    0m, request.EventAmount, request.Description, lineDimensions)
            ],
            new JournalEntryMetadata(
                ActivityType: request.SourceEventType,
                LedgerBook: request.LedgerBookId?.ToString("D"),
                EffectiveDate: request.EffectiveDate));
        var command = new AccountingPostingCommandDto(
            Guid.NewGuid(),
            request.AggregateId,
            request.PeriodId,
            request.EffectiveDate,
            request.AccountingTimestamp,
            $"candidate:{request.SourceEventId:N}",
            SourceEventId: request.SourceEventId,
            CorrelationId: request.CorrelationId,
            SourceEventType: request.SourceEventType,
            ApprovalState: AccountingPostingApprovalStateDto.Approved,
            ApprovalId: "pre-approved-1",
            LedgerBookId: request.LedgerBookId);
        var write = new LedgerJournalEntryWrite(
            entry,
            request.AggregateId,
            request.PeriodId,
            Guid.NewGuid(),
            request.CorrelationId,
            request.AccountingBasis,
            request.PolicyId ?? "gaap-v1",
            "v1",
            "rule-valuation",
            "v2",
            request.SourceEventId,
            request.SourceJournalEntryId,
            request.PostingKind,
            request.AdjustmentApproval,
            command,
            request.LedgerBookId);
        var dryRun = new RuleDryRunResultDto(
            request.FundProfileId,
            request.LedgerBookId,
            request.SourceEventType,
            request.EffectiveDate,
            request.EventAmount,
            request.Currency,
            IsPostingBalanced: true,
            SelectedRuleId: "rule-valuation",
            RuleMatches:
            [
                new AccountingRuleDryRunMatchDto(
                    "rule-valuation", "Valuation revaluation", "v2", 100,
                    IsMatched: true, Explanations: ["matched"], ValidationIssues: [])
            ],
            GeneratedLines: [],
            ValidationIssues: []);
        var generated = entry.Lines.Select((line, index) => new GeneratedPostingLineDto($"L{index + 1}", line.Account.Name,
            line.Debit > 0m ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit,
            "amount", line.Debit + line.Credit, request.Currency, LedgerDimensionMapper.ToDto(line.Dimensions))).ToArray();
        var candidate = new PostingRuleJournalCandidateResultDto(
            dryRun,
            "rule-valuation",
            "v2",
            GeneratedPostingLines: generated,
            command,
            JournalEntryId: journalEntryId,
            TotalDebits: request.EventAmount,
            TotalCredits: request.EventAmount,
            Imbalance: 0m,
            IsBalanced: true,
            HasBlockingIssues: false,
            CanSubmitForApproval: true,
            CanPostWithoutAdditionalApproval: false,
            request.EvidenceLinks,
            Issues: [])
        { ResolvedAccounts = FixtureBindings(generated, entry.Lines) };
        return new AccountingPostingCandidateWriteResult(candidate, write);
    }

    private static Fixture BuildFixture(
        AssetAccountingEventKindDto eventKind = AssetAccountingEventKindDto.Valuation)
    {
        var eventId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var securityId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var positionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var roleId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var bookId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var periodId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var ownerId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var effectiveDate = new DateOnly(2026, 6, 30);
        var occurredAt = DateTimeOffset.Parse("2026-06-30T18:00:00Z");
        var generatedAt = occurredAt.AddMinutes(2);
        var projectedAt = generatedAt.AddMinutes(3);
        var hash = Convert.ToHexString(SHA256.HashData("valuation-source"u8.ToArray())).ToLowerInvariant();
        var evidence = new RetainedEvidenceIdentityDto(
            "valuation-source", "evidence://asset/valuation-source", hash,
            "Custodian", "valuation-source-entity", RetainedEvidenceIdentityValidator.AcceptedReviewStatus,
            "controller", occurredAt.AddSeconds(10), effectiveDate, 1, occurredAt.AddSeconds(20),
            "retention-service", AssetAccountingEvidenceSubjects.Event, eventId.ToString("D"));
        var dimensions = new LedgerDimensionSetDto(
            FundId: "fund-alpha",
            EntityId: "entity-master",
            InstrumentId: securityId,
            BookId: bookId.ToString("D"))
        {
            PositionId = positionId
        };
        var bookContext = new AccountingBookContextDto(
            bookId, "fund-alpha", ownerId, FundStructureNodeKindDto.Fund, "Fund Alpha GAAP",
            "USD", AccountingBasisKindDto.Gaap, "gaap-v1", "v1", periodId, dimensions);
        var position = new BookPositionDto(
            positionId, securityId, roleId, bookContext, BookPositionSides.Long, "Active",
            new DateOnly(2026, 1, 1), Version: 3)
        {
            RetainedEvidence = [evidence]
        };
        var security = new SecurityDetailDto(
            securityId, "Equity", SecurityStatusDto.Active, "Asset", "USD",
            JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }),
            [], [], 2, occurredAt.AddDays(-1), null);
        var book = new LedgerBookDto(
            bookId, "fund-alpha", ownerId, FundStructureNodeKindDto.Fund, "Fund Alpha GAAP", "USD",
            occurredAt.AddDays(-30), occurredAt.AddDays(-30),
            AccountingBasis: AccountingBasisKindDto.Gaap,
            AccountingPolicyId: "gaap-v1", AccountingPolicyVersion: "v1");
        var period = new LedgerPeriodDto(
            periodId, bookId, 2026, 6, "June 2026", new DateOnly(2026, 6, 1), effectiveDate,
            LedgerPeriodStatusDto.Open, occurredAt.AddDays(-30), null, 4,
            AccountingBasisKindDto.Gaap, "gaap-v1", "v1");
        var economicEvent = new EconomicEventReferenceDto(
            eventId, AssetAccountingEventTypeNames.For(eventKind), 1,
            effectiveDate, occurredAt, "AssetOperations", "valuation-source-entity", SourceContentHash: hash)
        {
            SecurityId = securityId,
            BookPositionId = positionId,
            RetainedEvidence = [evidence]
        };
        var lineage = new ProjectionLineageDto(
            Guid.NewGuid(), null, eventKind.ToString(), "v1", "engine-v1", "base", effectiveDate,
            generatedAt, "AssetOperations", "valuation-source-entity", economicEvent)
        {
            BookPositionId = positionId,
            RetainedEvidence = [evidence]
        };
        position = position with
        {
            OriginEvent = economicEvent,
            ProjectionLineage = lineage
        };
        var projected = new ProjectedAccountingEffectDto(
            lineage.ProjectionRunId, lineage.ModelKey, lineage.ModelVersion, effectiveDate,
            100m, 100m, "USD",
            [
                new ProjectedAccountingEffectLineDto("Assets:Investment", 100m, 0m, "USD", Dimensions: dimensions),
                new ProjectedAccountingEffectLineDto("Income:Unrealized", 0m, 100m, "USD", Dimensions: dimensions)
            ]);
        var request = new ProjectAssetAccountingEventRequestDto(
            eventKind,
            new AssetAccountingEventScopeDto(
                securityId, 2, positionId, 3, bookId, periodId, AccountingBasisKindDto.Gaap,
                "fund-alpha", Dimensions: dimensions),
            economicEvent, lineage, projected, 100m, "USD", 4, "projector", projectedAt, [evidence]);
        return new Fixture(request, security, position, book, period);
    }

    private sealed record Fixture(
        ProjectAssetAccountingEventRequestDto Request,
        SecurityDetailDto Security,
        BookPositionDto Position,
        LedgerBookDto Book,
        LedgerPeriodDto Period);
}

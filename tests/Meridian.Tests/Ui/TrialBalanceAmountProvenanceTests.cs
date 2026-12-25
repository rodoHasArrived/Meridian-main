using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class TrialBalanceAmountProvenanceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Aggregate_RetainsPreparerClassificationEvenWhenSourceProofIsBlocked(bool retainSources)
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources);
        fixture.Records[0] = AccountingPreparerAttestationTestData.Attach(fixture.Records[0], fixture.Scope);
        var receipt = fixture.Records[0].Entry.Metadata.PreparerAttestation!.Receipt;
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");

        var packet = await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope);

        var amount = packet!.LedgerAmount!;
        amount.Status.Should().Be(retainSources ? EvidenceStatusDto.Ready : EvidenceStatusDto.Blocked);
        var disclosure = amount.AccountingPreparerAttestations.Should().ContainSingle().Which;
        disclosure.Classification.Should().Be(LedgerAmountApprovalClassification.PreparerAttestation);
        disclosure.AttestationId.Should().Be(receipt.AttestationId);
        disclosure.SourceScope.Should().Be(fixture.Scope);
        amount.OrdinaryRecordedApprovalSatisfied.Should().BeFalse();
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, true).Should().BeFalse();
        System.Text.Json.JsonSerializer.Serialize(packet).Should().NotContain("private-retained-operands");
    }

    [Fact]
    public async Task Checkpoint_ProvesExactContributorsAndSurvivesLaterAppends()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var binding = (await fixture.BindAsync()).Single(row => row.AccountName == "Cash");
        binding.BalanceProofSubjectId.Should().StartWith("trial-balance:");
        binding.LedgerEntryIds.Should().ContainSingle();
        var original = await fixture.Service.GetPacketAsync(binding.BalanceProofSubjectId!, fixture.Scope);
        original!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        original.LedgerAmount.Amount.Should().Be(125m);
        original.LedgerAmount.Evidence.Where(item => item.Kind != "ledger-record")
            .Should().OnlyContain(item => item.SourceSubjectId != null && item.SourceScope == fixture.Scope);

        await fixture.AddJournalAsync(50m, retainSources: false);
        var historical = await fixture.Service.GetPacketAsync(binding.BalanceProofSubjectId!, fixture.Scope);
        historical!.LedgerAmount!.Amount.Should().Be(125m);
        historical.LedgerAmount.Status.Should().Be(EvidenceStatusDto.Ready);
        var latest = (await fixture.BindAsync()).Single(row => row.AccountName == "Cash");
        latest.Balance.Should().Be(175m);
        latest.BalanceProofSubjectId.Should().NotBe(binding.BalanceProofSubjectId);
        (await fixture.Service.GetPacketAsync(latest.BalanceProofSubjectId!, fixture.Scope))!.LedgerAmount!.Status
            .Should().Be(EvidenceStatusDto.Blocked, "every contributor needs verified retained support");
    }

    [Fact]
    public async Task BoundRow_CarriesThePassportHandleTheEndpointAccepts()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");

        row.BalanceAmountPassport.Should().NotBeNull();
        row.BalanceAmountPassport!.Identity.Should().Be(fixture.PassportIdentity(row));
        row.BalanceAmountPassport.ExactValue.Should().Be("125");
        row.BalanceAmountPassport.Origin.Should().Be("calculated");

        var passport = await fixture.Service.GetPassportAsync(row.BalanceAmountPassport.Identity, fixture.Scope);
        passport!.Reference.Identity.Should().Be(row.BalanceAmountPassport.Identity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Passport_IsVersionedServerDerivedAndNeverReadyWithoutVerifiedContributors(bool retainSources)
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources);
        fixture.Records[0] = AccountingPreparerAttestationTestData.Attach(fixture.Records[0], fixture.Scope);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var identity = fixture.PassportIdentity(row);
        fixture.ResetCalls();

        var passport = await fixture.Service.GetPassportAsync(identity, fixture.Scope);

        fixture.VerifyPopulationReads(1);
        passport.Should().NotBeNull();
        passport!.SchemaVersion.Should().Be(NumberPassportContract.CurrentVersion);
        passport.Reference.Identity.Should().Be(identity);
        passport.ExactValue.Should().Be("125");
        passport.EvidenceStatus.Should().Be(retainSources ? EvidenceStatusDto.Ready : EvidenceStatusDto.Blocked);
        passport.Status.Should().Be(retainSources ? "complete" : "blocked");
        passport.Approvals.Should().ContainSingle().Which.Kind
            .Should().Be($"accounting-decision:{LedgerAmountApprovalClassification.PreparerAttestation}");
        if (!retainSources)
        {
            passport.Gaps.Should().NotBeEmpty();
            passport.Sources.Should().BeEmpty();
            passport.Evidence.Should().BeEmpty();
        }

        await fixture.Invoking(value => value.Service.GetPassportAsync(identity with { Revision = "999" }, fixture.Scope))
            .Should().ThrowAsync<Exception>().Where(error => error.GetType().Name == "AmountPassportScopeMismatchException");
        (await fixture.Service.GetPassportAsync(identity, fixture.Scope with { CompanyId = "other" })).Should().BeNull();
    }

    [Fact]
    public async Task Passport_UsesOnlyTheVerifiedPopulationAndChecksAgainOnTheNextRequest()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var identity = fixture.PassportIdentity(row);
        fixture.ReturnDifferentBasisAfterFirstRead();
        fixture.ResetCalls();

        var passport = await fixture.Service.GetPassportAsync(identity, fixture.Scope);

        passport!.Reference.Identity.Should().Be(identity);
        passport.Status.Should().Be("complete");
        fixture.VerifyPopulationReads(1);
        (await fixture.Service.GetPassportAsync(identity, fixture.Scope)).Should().BeNull();
        fixture.VerifyPopulationReads(2);
    }

    [Fact]
    public async Task Passport_UsesTheLastBoundSequenceAndListsOnlyContributorsInReadOrder()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(50m, retainSources: true);
        await fixture.AddJournalAsync(75m, retainSources: true);
        await fixture.AddJournalAsync(15m, retainSources: false, debitAccount: "Other");
        var contributors = fixture.Records.Take(2).Reverse().Select(record => record.Entry.JournalEntryId.ToString("D")).ToArray();
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var identity = fixture.PassportIdentity(row);
        await fixture.AddJournalAsync(500m, retainSources: false);
        fixture.Records[^1] = fixture.Records[^1] with { AccountingBasis = AccountingBasisKindDto.Tax };
        fixture.Records.Reverse();
        fixture.ResetCalls();

        var passport = await fixture.Service.GetPassportAsync(identity, fixture.Scope);

        passport!.Reference.Identity.Should().Be(identity);
        passport.ExactValue.Should().Be("125");
        passport.Status.Should().Be("complete");
        passport.Sources.Select(item => item.Id).Should().Equal(contributors);
        passport.Evidence.Should().HaveCount(2);
        fixture.VerifyPopulationReads(1);
    }

    [Fact]
    public async Task Passport_ListsOneJournalAndBothVerifiedLinesForAnOffsettingPosting()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var record = fixture.Records.Single();
        var entry = record.Entry;
        var debit = entry.Lines[0];
        var credit = new LedgerEntry(entry.Lines[1].EntryId, entry.JournalEntryId, entry.Timestamp,
            debit.Account, 0m, debit.Debit, entry.Description);
        // A shared document ID is unique within each line's evidence.
        var metadata = entry.Metadata with
        {
            EvidenceReferences = entry.Metadata.EvidenceReferences.Select(reference =>
                reference with { EvidenceId = "shared" }).ToArray()
        };
        fixture.Records[0] = record with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, [debit, credit], metadata)
        };
        var row = (await fixture.BindAsync()).Single();

        var passport = await fixture.Service.GetPassportAsync(fixture.PassportIdentity(row), fixture.Scope);

        passport!.Status.Should().Be("complete");
        passport.ExactValue.Should().Be("0");
        passport.Sources.Should().ContainSingle().Which.Id.Should().Be(entry.JournalEntryId.ToString("D"));
        passport.Evidence.Select(item => item.Id).Should().Equal(
            $"shared@{entry.JournalEntryId:D}:{debit.EntryId:D}:debit",
            $"shared@{entry.JournalEntryId:D}:{credit.EntryId:D}:credit");
    }

    [Fact]
    public async Task Passport_AcceptsTheOriginalCheckpointDigestWithEscapedAndUnicodeData()
    {
        using var fixture = new Fixture();
        const string name = "Dépôts \"東京\" & <USD>";
        await fixture.AddJournalAsync(50m, retainSources: true, debitAccount: name);
        await fixture.AddJournalAsync(75m, retainSources: true, debitAccount: name);
        fixture.Records.Reverse();
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == name);
        var originalHash = Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            fixture.Scope,
            Currency = "USD",
            Journals = fixture.Records.OrderBy(record => record.GlobalSequence).ToArray()
        }));
        var originalSubject = $"trial-balance:2:{TrialBalanceAmountProvenanceService.RowIdentity(row)}:{originalHash}";
        row.BalanceProofSubjectId.Should().Be(originalSubject);

        var passport = await fixture.Service.GetPassportAsync(fixture.PassportIdentity(row), fixture.Scope);

        passport!.Status.Should().Be("complete");
        passport.Reference.Identity.SubjectId.Should().Be(originalSubject);
    }

    [Theory]
    [InlineData("duplicate-sequence")]
    [InlineData("foreign-period")]
    public async Task Passport_RejectsInvalidAppendsBeyondTheBoundSequence(string fault)
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var identity = fixture.PassportIdentity(row);
        await fixture.AddJournalAsync(50m, retainSources: false);
        if (fault == "duplicate-sequence")
            fixture.Records.Add(fixture.Records[^1]);
        else
            fixture.Records[^1] = fixture.Records[^1] with { PeriodId = Guid.NewGuid() };

        (await fixture.Service.GetPassportAsync(identity, fixture.Scope)).Should().BeNull();
    }

    [Fact]
    public async Task Passport_RejectsMixedBasesEvenWhenOnlyOneBasisContributesToTheRow()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        await fixture.AddJournalAsync(50m, retainSources: false, debitAccount: "Other");
        fixture.Records[1] = fixture.Records[1] with { AccountingBasis = AccountingBasisKindDto.Tax };
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");

        var packet = await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        (await fixture.Service.GetPassportAsync(fixture.PassportIdentity(row), fixture.Scope)).Should().BeNull();
    }

    [Fact]
    public async Task Passport_RechecksAuthorityAfterSourceVerificationWithoutReloadingTheJournals()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        fixture.ReturnForeignBookOnSecondRead();
        fixture.ResetCalls();

        (await fixture.Service.GetPassportAsync(fixture.PassportIdentity(row), fixture.Scope)).Should().BeNull();

        fixture.VerifyPopulationReads(1);
    }

    [Fact]
    public async Task ScopeAndPopulationTampering_CannotBorrowAnotherAmountProof()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(9007199254740993.125m, retainSources: false);
        var row = (await fixture.BindAsync()).Single(candidate => candidate.AccountName == "Cash");
        row.BalanceExact.Should().Be("9007199254740993.125");
        (await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope with { TenantId = "other" })).Should().BeNull();
        (await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope with { CompanyId = "other" })).Should().BeNull();
        var first = fixture.Records[0];
        fixture.Records[0] = first with { CreatedAt = first.CreatedAt.AddSeconds(1) };
        (await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope)).Should().BeNull();
    }

    [Fact]
    public async Task SummaryMismatchAndAmbiguousPopulation_DoNotPublishBindings()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: false);
        var summary = fixture.Summary();
        var changed = summary with { TrialBalance = summary.TrialBalance.Select(row => row with { Balance = row.Balance + 1m }).ToArray() };
        (await fixture.Service.BindAsync(changed, fixture.Scope.TenantId, fixture.Scope.CompanyId))
            .Should().OnlyContain(row => row.BalanceProofSubjectId == null);
        fixture.Records.Add(fixture.Records[0]);
        (await fixture.Service.BindAsync(summary, fixture.Scope.TenantId, fixture.Scope.CompanyId))
            .Should().OnlyContain(row => row.BalanceProofSubjectId == null);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("wrong-kind")]
    [InlineData("missing-part")]
    [InlineData("extra-part")]
    [InlineData("invalid-sequence")]
    [InlineData("zero-sequence")]
    [InlineData("negative-sequence")]
    [InlineData("overflow-sequence")]
    [InlineData("invalid-row-hash")]
    [InlineData("invalid-population-hash")]
    [InlineData("uppercase-row-hash")]
    [InlineData("uppercase-population-hash")]
    public async Task MalformedSubject_StillChecksScopeWithoutReadingJournalPopulation(string condition)
    {
        using var fixture = new Fixture();
        var parts = Fixture.SyntacticallyValidSubject.Split(':');
        var subject = condition switch
        {
            "empty" => string.Empty,
            "wrong-kind" => $"other:{parts[1]}:{parts[2]}:{parts[3]}",
            "missing-part" => $"trial-balance:{parts[1]}:{parts[2]}",
            "extra-part" => Fixture.SyntacticallyValidSubject + ":extra",
            "invalid-sequence" => $"trial-balance:invalid:{parts[2]}:{parts[3]}",
            "zero-sequence" => $"trial-balance:0:{parts[2]}:{parts[3]}",
            "negative-sequence" => $"trial-balance:-1:{parts[2]}:{parts[3]}",
            "overflow-sequence" => $"trial-balance:9223372036854775808:{parts[2]}:{parts[3]}",
            "invalid-row-hash" => $"trial-balance:1:invalid:{parts[3]}",
            "invalid-population-hash" => $"trial-balance:1:{parts[2]}:invalid",
            "uppercase-row-hash" => $"trial-balance:1:{parts[2].ToUpperInvariant()}:{parts[3]}",
            "uppercase-population-hash" => $"trial-balance:1:{parts[2]}:{parts[3].ToUpperInvariant()}",
            _ => throw new ArgumentOutOfRangeException(nameof(condition))
        };

        (await fixture.Service.GetPacketAsync(subject, fixture.Scope)).Should().BeNull();

        fixture.VerifyScopeWasResolved();
        fixture.VerifyNoPopulationRead();
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("fund")]
    [InlineData("book")]
    [InlineData("period")]
    [InlineData("missing-tenant")]
    [InlineData("missing-company")]
    [InlineData("missing-fund")]
    [InlineData("missing-book")]
    [InlineData("missing-period")]
    public async Task ExactScope_IsRequiredBeforeReadingJournalPopulation(string dimension)
    {
        using var fixture = new Fixture();
        var scope = dimension switch
        {
            "tenant" => fixture.Scope with { TenantId = "other-tenant" },
            "company" => fixture.Scope with { CompanyId = "other-company" },
            "fund" => fixture.Scope with { FundProfileId = "other-fund" },
            "book" => fixture.Scope with { LedgerBookId = Guid.NewGuid() },
            "period" => fixture.Scope with { PeriodId = Guid.NewGuid() },
            "missing-tenant" => fixture.Scope with { TenantId = " " },
            "missing-company" => fixture.Scope with { CompanyId = " " },
            "missing-fund" => fixture.Scope with { FundProfileId = " " },
            "missing-book" => fixture.Scope with { LedgerBookId = Guid.Empty },
            "missing-period" => fixture.Scope with { PeriodId = Guid.Empty },
            _ => throw new ArgumentOutOfRangeException(nameof(dimension))
        };

        (await fixture.Service.GetPacketAsync(Fixture.SyntacticallyValidSubject, scope)).Should().BeNull();

        fixture.VerifyNoPopulationRead();
    }

    [Theory]
    [InlineData("missing-owner")]
    [InlineData("owner-tenant")]
    [InlineData("owner-company")]
    [InlineData("owner-fund")]
    [InlineData("missing-book")]
    [InlineData("book-fund")]
    [InlineData("book-identity")]
    [InlineData("missing-period")]
    [InlineData("period-book")]
    [InlineData("period-identity")]
    public async Task RetainedScopeMismatch_DeniesBeforeReadingJournalPopulation(string condition)
    {
        using var fixture = new Fixture();
        fixture.ChangeAuthority(condition);

        (await fixture.Service.GetPacketAsync(Fixture.SyntacticallyValidSubject, fixture.Scope)).Should().BeNull();

        fixture.VerifyNoPopulationRead();
    }

    [Fact]
    public async Task Binding_UsesAuthorizedCurrencyWhenTheDiscoveryBookIsStale()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        fixture.ReturnCanonicalBookAfterStaleDiscovery();

        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");

        row.BalanceProofCurrency.Should().Be("USD");
        row.BalanceProofScope.Should().Be(fixture.Scope);
        fixture.VerifyScopeWasResolved(bookReads: 2);
        fixture.ResetCalls();

        var packet = await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.LedgerAmount.Amount.Should().Be(125m);
        packet.LedgerAmount.Currency.Should().Be("USD");
        fixture.VerifyScopeWasResolved();
    }

    [Fact]
    public async Task Packet_UsesTheAuthorizedBookSnapshotWithoutASecondUnvalidatedRead()
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        fixture.ResetCalls();
        fixture.ReturnForeignBookOnSecondRead();

        var packet = await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.LedgerAmount.Amount.Should().Be(125m);
        packet.LedgerAmount.Currency.Should().Be("USD");
        packet.LedgerAmount.Scope.Should().Be(fixture.Scope);
        fixture.VerifyScopeWasResolved();
    }

    [Theory]
    [InlineData("row")]
    [InlineData("population")]
    [InlineData("sequence")]
    public async Task ChangedCheckpointIdentity_CannotBorrowAnAuthorizedPopulation(string component)
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var parts = row.BalanceProofSubjectId!.Split(':');
        var index = component switch { "row" => 2, "population" => 3, _ => 1 };
        parts[index] = index == 1 ? "2" : (parts[index][0] == 'a' ? "b" : "a") + parts[index][1..];

        (await fixture.Service.GetPacketAsync(string.Join(':', parts), fixture.Scope)).Should().BeNull();
    }

    [Theory]
    [InlineData("duplicate-sequence")]
    [InlineData("zero-sequence")]
    [InlineData("foreign-period")]
    public async Task InvalidRetainedPopulation_DoesNotReturnAPacket(string condition)
    {
        using var fixture = new Fixture();
        await fixture.AddJournalAsync(125m, retainSources: true);
        var row = (await fixture.BindAsync()).Single(value => value.AccountName == "Cash");
        var original = fixture.Records[0];
        if (condition == "duplicate-sequence")
            fixture.Records.Add(original);
        else
            fixture.Records[0] = condition == "zero-sequence"
                ? original with { GlobalSequence = 0 }
                : original with { PeriodId = Guid.NewGuid() };

        (await fixture.Service.GetPacketAsync(row.BalanceProofSubjectId!, fixture.Scope)).Should().BeNull();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "trial-balance-proof-" + Guid.NewGuid().ToString("N"));
        private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore>();
        private readonly ILedgerBookService _books = Substitute.For<ILedgerBookService>();
        private readonly IFundProfileTenancyRegistry _tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        private readonly FileEvidenceArtifactStore _artifacts;
        private readonly FundProfileOwnership _owner;
        private readonly LedgerBookDto _book;
        private readonly LedgerAccountingPeriod _period;
        public static string SyntacticallyValidSubject => $"trial-balance:1:{new string('a', 64)}:{new string('b', 64)}";
        public LedgerAmountScopeDto Scope { get; } = new("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid());
        public List<LedgerJournalEntryRecord> Records { get; } = [];
        public TrialBalanceAmountProvenanceService Service { get; }

        public Fixture()
        {
            _artifacts = new FileEvidenceArtifactStore(_root, NullLogger<FileEvidenceArtifactStore>.Instance);
            var now = DateTimeOffset.UtcNow;
            _owner = new FundProfileOwnership(Scope.FundProfileId, Scope.TenantId, Scope.CompanyId);
            _book = new LedgerBookDto(Scope.LedgerBookId, Scope.FundProfileId, Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Fund", "USD", now, now);
            _period = new LedgerAccountingPeriod(Scope.PeriodId, Scope.LedgerBookId, 2026, 10, "October", new(2026, 10, 1), new(2026, 10, 31), "HardClosed", now, now, 1);
            _tenancy.ResolveAsync(Scope.FundProfileId, Arg.Any<CancellationToken>())
                .Returns(_owner);
            _books.GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>())
                .Returns(_book);
            _journals.GetPeriodAsync(Scope.PeriodId, Arg.Any<CancellationToken>())
                .Returns(_period);
            _journals.QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId == Scope.LedgerBookId && query.PeriodId == Scope.PeriodId), Arg.Any<CancellationToken>())
                .Returns(_ => Records);
            var posted = new PostedLedgerAmountProvenanceService(_journals, _books, _tenancy, _artifacts);
            Service = new TrialBalanceAmountProvenanceService(_journals, _books, _tenancy, posted);
        }

        public void ChangeAuthority(string condition)
        {
            if (condition.StartsWith("owner-", StringComparison.Ordinal) || condition == "missing-owner")
                _tenancy.ResolveAsync(Scope.FundProfileId, Arg.Any<CancellationToken>())
                    .Returns(condition switch
                    {
                        "owner-tenant" => _owner with { TenantId = "other-tenant" },
                        "owner-company" => _owner with { CompanyId = "other-company" },
                        "owner-fund" => _owner with { FundProfileId = "other-fund" },
                        _ => null
                    });
            else if (condition.StartsWith("book-", StringComparison.Ordinal) || condition == "missing-book")
                _books.GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>())
                    .Returns(condition switch
                    {
                        "book-fund" => _book with { FundProfileId = "other-fund" },
                        "book-identity" => _book with { LedgerBookId = Guid.NewGuid() },
                        _ => null
                    });
            else
                _journals.GetPeriodAsync(Scope.PeriodId, Arg.Any<CancellationToken>())
                    .Returns(condition switch
                    {
                        "period-book" => _period with { LedgerBookId = Guid.NewGuid() },
                        "period-identity" => _period with { PeriodId = Guid.NewGuid() },
                        _ => null
                    });
        }

        public void ResetCalls()
        {
            _tenancy.ClearReceivedCalls();
            _books.ClearReceivedCalls();
            _journals.ClearReceivedCalls();
        }

        public void ReturnForeignBookOnSecondRead()
            => _books.GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>()).Returns(_ => _book, _ => _book with { LedgerBookId = Guid.NewGuid(), FundProfileId = "other-fund", BaseCurrency = "EUR" });

        public void ReturnCanonicalBookAfterStaleDiscovery()
            => _books.GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>()).Returns(_ => _book with { BaseCurrency = "EUR" }, _ => _book, _ => _book);

        public void VerifyScopeWasResolved(int bookReads = 1)
        {
            _ = _tenancy.Received(1).ResolveAsync(Scope.FundProfileId, Arg.Any<CancellationToken>());
            _ = _books.Received(bookReads).GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>());
            _ = _journals.Received(1).GetPeriodAsync(Scope.PeriodId, Arg.Any<CancellationToken>());
        }

        public void VerifyNoPopulationRead()
            => _ = _journals.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());

        public void VerifyPopulationReads(int count)
            => _ = _journals.Received(count).QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());

        public void ReturnDifferentBasisAfterFirstRead()
            => _journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(_ => Records, _ => [Records[0] with { AccountingBasis = AccountingBasisKindDto.Tax }]);

        public AmountPassportIdentityDto PassportIdentity(LedgerPeriodTrialBalanceLineDto row)
        {
            var last = Records.MaxBy(record => record.GlobalSequence)!;
            return new("ledger-amount", row.BalanceProofSubjectId!,
                new(Scope.TenantId, Scope.CompanyId, last.AccountingBasis.ToString(), Scope.FundProfileId,
                    Scope.LedgerBookId, Scope.PeriodId),
                last.Entry.Timestamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                last.GlobalSequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        public LedgerPeriodSummaryDto Summary() => new(Scope.PeriodId, Scope.LedgerBookId, 2026, 10, "October",
            PostgresLedgerBookService.ProjectTrialBalanceCheckpoint(Records), 0m, 0m, 0m, null, 0, LedgerPeriodSignoffStatusDto.Pending, DateTimeOffset.UtcNow);

        public Task<IReadOnlyList<LedgerPeriodTrialBalanceLineDto>> BindAsync()
            => Service.BindAsync(Summary(), Scope.TenantId, Scope.CompanyId);

        public async Task AddJournalAsync(decimal amount, bool retainSources, string debitAccount = "Cash")
        {
            var journalId = Guid.NewGuid();
            var debitId = Guid.NewGuid();
            var creditId = Guid.NewGuid();
            var references = new List<JournalEvidenceReference>();
            if (retainSources)
            {
                foreach (var (id, side) in new[] { (debitId, "debit"), (creditId, "credit") })
                {
                    var source = $"{journalId:D}:{id:D}:{side}";
                    var retainedId = PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(source, Scope);
                    var intake = await _artifacts.WriteIntakeArtifactAsync(new EvidenceVaultIntakeRequestDto("ledger-amount", retainedId,
                        "upload", id + ".txt", Convert.ToBase64String(Encoding.UTF8.GetBytes(id.ToString())), "text/plain", "bank")
                    { TenantId = Scope.TenantId, Scope = Scope.CompanyId, Actor = "preparer" });
                    var review = await _artifacts.ReviewDocumentAsync(intake.VaultIdentity.VaultId, intake.Document!.DocumentId,
                        Scope.TenantId, Scope.CompanyId, new EvidenceVaultDocumentReviewRequestDto(EvidenceDocumentReviewStatusDto.Accepted, "reviewer",
                            ExtractionStatus: EvidenceExtractionStatusDto.Accepted)
                        { ConfirmedFields = [new("amount", amount.ToString(System.Globalization.CultureInfo.InvariantCulture), "reviewer", DateTimeOffset.UtcNow)] });
                    var identity = await _artifacts.TryGetVaultIdentityAsync(intake.VaultIdentity.VaultId, Scope.TenantId, Scope.CompanyId);
                    references.Add(new JournalEvidenceReference(id.ToString(), "vault:" + identity!.VaultId, "source-document", "bank", identity.RetainedAt,
                        "preparer", retainedId, identity.ContentHashSha256, "Reviewed source", ReviewStatus: "Accepted", ReviewedBy: "reviewer",
                        ReviewedAtUtc: review!.AuditEvent.RecordedAt, SubjectType: "ledger-amount"));
                }
            }
            var now = DateTimeOffset.UtcNow;
            var entry = new JournalEntry(journalId, now, "Funding",
                [new(debitId, journalId, now, new(debitAccount, LedgerAccountType.Asset), amount, 0m, "Funding"),
                 new(creditId, journalId, now, new("Equity", LedgerAccountType.Equity), 0m, amount, "Funding")],
                new JournalEntryMetadata(EvidenceReferences: references));
            Records.Add(new(entry, Guid.NewGuid(), Scope.PeriodId, null, null, Records.Count + 1, now));
        }

        public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    }
}

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Evidence;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEnumerable<object[]> ArtifactFormatCases() => new[]
    {
        ReportingOutputFormatDto.Pdf, ReportingOutputFormatDto.Xlsx, ReportingOutputFormatDto.Csv,
        ReportingOutputFormatDto.EvidenceVault, ReportingOutputFormatDto.ClientPackage
    }.Select(format => new object[] { format });

    public static IEnumerable<object[]> ArtifactPopulationTamperCases()
    {
        string[] conditions = ["missing-population", "missing-marker", "changed-payload",
            "rehashed-payload-old-checkpoint", "changed-certified-rows", "changed-declared-counts",
            "missing-population-and-marker", "downgraded-checkpoint-without-resigning"];
        foreach (var format in ArtifactFormatCases())
            foreach (var condition in conditions)
                yield return [format[0], condition];
    }

    [Theory]
    [MemberData(nameof(ArtifactFormatCases))]
    public async Task CertifiedArtifacts_AllFormatsProduceFromAValidatedRetainedPopulation(ReportingOutputFormatDto format)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.BuildManifest(fixture.Snapshot, format);
        Action validate = () => ReportingCertifiedManifestValidation.Validate(manifest);
        validate.Should().NotThrow();

        var production = await new DeterministicReportingCertifiedArtifactProducer().ProduceAsync(manifest);

        production.Certification.IsAuthoritative.Should().BeTrue();
        production.Certification.SourceCheckpointHash.Should().Be(manifest.AuthoritativeSource!.CheckpointHash);
        production.Artifacts.Select(artifact => artifact.ArtifactId).Should().Equal(manifest.Artifacts);
        production.Artifacts.Should().OnlyContain(artifact => !artifact.Content.IsEmpty);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ArtifactFormatCases))]
    public async Task CertifiedArtifacts_CarryThePopulationDigestButNotItsReplayPayload(ReportingOutputFormatDto format)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.BuildManifest(fixture.Snapshot, format);
        var population = manifest.AuthoritativeSource!.LedgerPopulation!;
        var privatePayload = population.PayloadJson;

        var production = await new DeterministicReportingCertifiedArtifactProducer().ProduceAsync(manifest);

        manifest.AuthoritativeSource.LedgerPopulation.Should().BeSameAs(population);
        manifest.AuthoritativeSource.LedgerPopulation.PayloadJson.Should().Be(privatePayload);
        privatePayload.Should().NotBeEmpty("private retained replay and amount proof still need their complete inputs");

        // The payload is the whole book's journals; a download scoped to one audience must not carry it.
        production.Artifacts.Should().NotContain(artifact => CarriesString(artifact.Content, population.PayloadJson));
        var retained = DeterministicReportingCertifiedArtifactProducer.ParseRetainedManifest(
            production.Artifacts.Single(artifact => artifact.ArtifactId == production.ManifestArtifactId).Content.Span);
        retained.AuthoritativeSource.CheckpointHash.Should().Be(manifest.AuthoritativeSource.CheckpointHash);
        retained.AuthoritativeSource.LedgerPopulation!.ContentHashSha256.Should().Be(population.ContentHashSha256,
            "the digest still identifies the retained population the checkpoint covers");
        retained.AuthoritativeSource.LedgerPopulation.PayloadJson.Should().BeEmpty();
    }

    // JSON artifacts escape strings, so search their decoded values as well as the raw bytes.
    private static bool CarriesString(ReadOnlyMemory<byte> content, string value)
    {
        if (System.Text.Encoding.UTF8.GetString(content.Span).Contains(value, StringComparison.Ordinal))
            return true;
        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(content.Span);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
        return Contains(root);

        bool Contains(System.Text.Json.Nodes.JsonNode? node) => node switch
        {
            System.Text.Json.Nodes.JsonObject obj => obj.Any(pair => Contains(pair.Value)),
            System.Text.Json.Nodes.JsonArray array => array.Any(Contains),
            System.Text.Json.Nodes.JsonValue leaf when leaf.TryGetValue<string>(out var text) => text == value,
            _ => false
        };
    }

    [Theory]
    [MemberData(nameof(ArtifactFormatCases))]
    public async Task CertifiedArtifacts_LegacyManifestWithoutPopulationOrMarkerPreservesCompatibility(ReportingOutputFormatDto format)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.BuildManifest(fixture.Snapshot, format);
        var legacySource = LegacyCheckpoint(manifest.AuthoritativeSource!);
        manifest = manifest with
        {
            AuthoritativeSource = legacySource,
            CertifiedSnapshot = manifest.CertifiedSnapshot! with { SourceCheckpointId = legacySource.CheckpointId }
        };
        manifest = manifest with
        {
            CertifiedSnapshot = manifest.CertifiedSnapshot! with
            {
                SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest)
            }
        };
        Action validate = () => ReportingCertifiedManifestValidation.Validate(manifest);
        validate.Should().NotThrow();

        var production = await new DeterministicReportingCertifiedArtifactProducer().ProduceAsync(manifest);

        production.Artifacts.Select(artifact => artifact.ArtifactId).Should().Equal(manifest.Artifacts);
        production.Artifacts.Should().OnlyContain(artifact => !artifact.Content.IsEmpty);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "")]
    [InlineData(false, " \t\r\n ")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, " \t\r\n ")]
    public async Task MissingCheckpointIdentity_RejectsModernAndLegacyManifestsAndBlocksAmountProof(
        bool legacy, string? checkpointId)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.Manifest;
        var source = legacy ? LegacyCheckpoint(manifest.AuthoritativeSource!) : manifest.AuthoritativeSource!;
        source = source with { CheckpointId = checkpointId! };
        manifest = manifest with
        {
            AuthoritativeSource = source,
            CertifiedSnapshot = manifest.CertifiedSnapshot! with { SourceCheckpointId = checkpointId! }
        };
        fixture.Manifest = manifest with
        {
            CertifiedSnapshot = manifest.CertifiedSnapshot! with
            {
                SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest)
            }
        };
        Action validatePopulation = () => ReportingRetainedLedgerPopulationValidation.Validate(
            source, fixture.Manifest.CertifiedDatasetRows);
        Action validateManifest = () => ReportingCertifiedManifestValidation.Validate(fixture.Manifest);
        var produce = () => new DeterministicReportingCertifiedArtifactProducer().ProduceAsync(fixture.Manifest).AsTask();

        validatePopulation.Should().Throw<InvalidDataException>();
        validateManifest.Should().Throw<InvalidDataException>();
        await produce.Should().ThrowAsync<ReportingGovernanceException>();
        AssertBlocked(await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access));
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(ArtifactPopulationTamperCases))]
    public async Task CertifiedArtifacts_AllFormatsRejectAlteredRetainedPopulationBeforeRendering(
        ReportingOutputFormatDto format, string condition)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var manifest = fixture.BuildManifest(fixture.Snapshot, format);
        var source = manifest.AuthoritativeSource!;
        var retained = source.LedgerPopulation!;
        var changed = (fixture.Snapshot with { PeriodVersion = fixture.Snapshot.PeriodVersion + 1 }).Retain();
        switch (condition)
        {
            case "missing-population":
                source = source with { LedgerPopulation = null };
                break;
            case "missing-marker":
                source = source with
                {
                    EvidenceIds = source.EvidenceIds
                        .Where(id => !id.StartsWith("ledger-population:", StringComparison.Ordinal)).ToImmutableArray()
                };
                break;
            case "changed-payload":
                source = source with { LedgerPopulation = retained with { PayloadJson = changed.PayloadJson } };
                break;
            case "rehashed-payload-old-checkpoint":
                source = source with
                {
                    LedgerPopulation = changed,
                    EvidenceIds = source.EvidenceIds
                        .Where(id => !id.StartsWith("ledger-population:", StringComparison.Ordinal))
                        .Append($"ledger-population:{changed.SnapshotId}:{changed.ContentHashSha256}").ToImmutableArray()
                };
                break;
            case "changed-certified-rows":
                var row = new Dictionary<string, string>(manifest.CertifiedDatasetRows[0]) { ["netAmount"] = "999" };
                manifest = manifest with { CertifiedDatasetRows = manifest.CertifiedDatasetRows.SetItem(0, row) };
                manifest = manifest with
                {
                    CertifiedSnapshot = manifest.CertifiedSnapshot! with
                    {
                        SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest)
                    }
                };
                break;
            case "changed-declared-counts":
                source = source with { LedgerPopulation = retained with { LedgerLineCount = retained.LedgerLineCount + 1 } };
                break;
            case "missing-population-and-marker":
                source = source with
                {
                    LedgerPopulation = null,
                    EvidenceIds = source.EvidenceIds
                        .Where(id => !id.StartsWith("ledger-population:", StringComparison.Ordinal)).ToImmutableArray()
                };
                break;
            case "downgraded-checkpoint-without-resigning":
                source = LegacyCheckpoint(source);
                manifest = manifest with
                {
                    CertifiedSnapshot = manifest.CertifiedSnapshot! with { SourceCheckpointId = source.CheckpointId }
                };
                break;
        }
        manifest = manifest with { AuthoritativeSource = source };
        Action validate = () => ReportingCertifiedManifestValidation.Validate(manifest);
        var produce = () => new DeterministicReportingCertifiedArtifactProducer().ProduceAsync(manifest).AsTask();

        validate.Should().Throw<InvalidDataException>();
        await produce.Should().ThrowAsync<ReportingGovernanceException>();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task RetainedBalance_BindsOpeningAndCurrentActivityToExactJournalsAndSourceScopes()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();

        var amount = fixture.Service.List(Fixture.RunId, fixture.Access)
            .Single(binding => binding.Label == "Cash");
        var packet = await fixture.Service.GetPacketAsync(amount.SubjectId!, fixture.Scope, fixture.Access);

        amount.Amount.Should().Be(100m, "the prior-period debit of 125 and current credit of 25 support the balance");
        amount.JournalEntryIds.Should().Equal(fixture.Opening.Entry.JournalEntryId, fixture.Current.Entry.JournalEntryId);
        amount.LedgerEntryIds.Should().Equal(fixture.OpeningCash.EntryId, fixture.CurrentCash.EntryId);
        amount.SourceSnapshotHash.Should().Be(fixture.Manifest.AuthoritativeSource!.CheckpointHash);
        packet!.LedgerAmount!.Amount.Should().Be(amount.Amount);
        packet.LedgerAmount.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.Completeness.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.ProofChain!.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.LedgerAmount.Evidence.Select(item => item.EvidenceId).Should().BeEquivalentTo(new[]
        {
            $"opening-source@{fixture.OpeningSubject}", $"current-source@{fixture.CurrentSubject}",
            $"journal-line:{fixture.OpeningSubject}", $"journal-line:{fixture.CurrentSubject}"
        });
        var opening = packet.LedgerAmount.Evidence.Single(item => item.EvidenceId == $"opening-source@{fixture.OpeningSubject}");
        opening.SourceSubjectId.Should().Be(fixture.OpeningSubject);
        opening.SourceScope.Should().Be(fixture.Scope with { PeriodId = fixture.Opening.PeriodId });
        var current = packet.LedgerAmount.Evidence.Single(item => item.EvidenceId == $"current-source@{fixture.CurrentSubject}");
        current.SourceSubjectId.Should().Be(fixture.CurrentSubject);
        current.SourceScope.Should().Be(fixture.Scope);
        opening.Route.Should().Contain(Uri.EscapeDataString(amount.SubjectId!))
            .And.Contain($"periodId={fixture.Scope.PeriodId:D}");
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task SharedDocumentAcrossContributingLines_KeepsEveryVerifiedArtifactDistinct()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync("shared-source");

        var amount = fixture.Service.List(Fixture.RunId, fixture.Access).Single(binding => binding.Label == "Cash");
        var packet = await fixture.Service.GetPacketAsync(amount.SubjectId!, fixture.Scope, fixture.Access);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready,
            "one document supporting two postings is two verified artifacts, not an ambiguous identity");
        packet.Warnings.Should().BeEmpty();
        var sources = packet.LedgerAmount.Evidence.Where(item => item.Kind != "ledger-record").ToArray();
        sources.Select(item => item.EvidenceId).Should().BeEquivalentTo(new[]
        {
            $"shared-source@{fixture.OpeningSubject}", $"shared-source@{fixture.CurrentSubject}"
        });
        sources.Select(item => item.SourceSubjectId).Should().BeEquivalentTo(new[] { fixture.OpeningSubject, fixture.CurrentSubject });
        sources.Select(item => item.ContentHash).Should().OnlyHaveUniqueItems("each posting retains its own vault artifact");
        foreach (var source in sources)
        {
            var node = packet.Nodes.Should().ContainSingle(candidate => candidate.EvidenceId == source.EvidenceId).Subject;
            node.Subject.SubjectId.Should().Be(source.SourceSubjectId);
            node.ArtifactRefs.Should().ContainSingle(artifact => artifact.ArtifactId == source.EvidenceId)
                .Which.Hash.Should().Be(source.ContentHash);
            packet.Edges.Should().ContainSingle(edge => edge.FromId == source.EvidenceId)
                .Which.ToId.Should().Be($"journal-line:{source.SourceSubjectId}");
        }
        packet.LedgerAmount.Evidence.Select(item => item.EvidenceId).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("missing-source")]
    [InlineData("changed-source")]
    [InlineData("missing-manifest")]
    [InlineData("changed-digest")]
    [InlineData("missing-vault")]
    [InlineData("foreign-source-scope")]
    [InlineData("unreviewed")]
    public async Task UnverifiableContributor_BlocksTheWholeBalanceAndWithholdsEveryEvidenceRoute(string condition)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync(condition);
        if (condition == "missing-source")
            File.Delete(fixture.CurrentSourcePath!);
        if (condition == "changed-source")
            await File.WriteAllTextAsync(fixture.CurrentSourcePath!, "altered source bytes");
        if (condition == "missing-manifest")
            File.Delete(fixture.CurrentManifestPath!);

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        AssertBlocked(packet);
        packet!.LedgerAmount!.Amount.Should().Be(100m);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BindingBuilder_PreservesNegativeBalancesAndExactOpeningAndCurrentLineIdentities()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var current = fixture.NewRecord(fixture.Scope.PeriodId, fixture.Current.Entry.Timestamp, 2, -200m,
            fixture.Current.Entry.Metadata.EvidenceReferences, fixture.Current.Entry.JournalEntryId, fixture.CurrentCash.EntryId);
        var snapshot = fixture.Snapshot with { Journals = [fixture.Opening, current] };

        var amount = ReportAmountBindingBuilder.Build(snapshot).Single(binding => binding.Label == "Cash");

        amount.Amount.Should().Be(-75m, "asset credit activity must retain its sign when it exceeds the opening debit balance");
        amount.JournalEntryIds.Should().Equal(fixture.Opening.Entry.JournalEntryId, current.Entry.JournalEntryId);
        amount.LedgerEntryIds.Should().Equal(fixture.OpeningCash.EntryId, fixture.CurrentCash.EntryId);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task BindingBuilder_ReadsProvenanceOnceAndRequiresUniqueTrialBalanceSupport()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var snapshot = fixture.Snapshot;
        var pack = snapshot.Replay();
        var provenance = Substitute.For<IReadOnlyList<LedgerReportLineProvenance>>();
        provenance.GetEnumerator().Returns(_ => pack.LineProvenance.GetEnumerator());

        var bindings = ReportAmountBindingBuilder.Build(snapshot, pack with { LineProvenance = provenance });

        bindings.Should().BeEquivalentTo(snapshot.ReportAmounts, options => options.WithStrictOrdering());
        provenance.Received(1).GetEnumerator();
        var cash = pack.LineProvenance.Single(item => item.ArtifactName == "trial-balance.csv" && item.RowKey == "Cash");
        var missing = pack with { LineProvenance = [.. pack.LineProvenance.Where(item => item != cash)] };
        var ambiguous = pack with { LineProvenance = [.. pack.LineProvenance, cash] };
        Action missingSupport = () => ReportAmountBindingBuilder.Build(snapshot, missing);
        Action duplicateSupport = () => ReportAmountBindingBuilder.Build(snapshot, ambiguous);
        missingSupport.Should().Throw<InvalidOperationException>();
        duplicateSupport.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task PostingAfterCapture_CannotChangeRetainedReportAmountsOrQueryTheLiveLedger()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var before = fixture.Service.List(Fixture.RunId, fixture.Access).Single(item => item.Label == "Cash");
        // A post-capture source now contains another same-account journal and a new global sequence.
        // The strict live store would fail the test if proof attempted to substitute its population.
        fixture.LiveRecords.Add(fixture.NewRecord(fixture.Scope.PeriodId,
            new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero), 3, 900m, []));

        var after = fixture.Service.List(Fixture.RunId, fixture.Access).Single(item => item.Label == "Cash");
        var packet = await fixture.Service.GetPacketAsync(after.SubjectId!, fixture.Scope, fixture.Access);

        after.Amount.Should().Be(before.Amount).And.Be(100m);
        after.LedgerEntryIds.Should().Equal(before.LedgerEntryIds);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.LedgerAmount.Amount.Should().Be(100m);
        var subsequentPostedSubject = Fixture.Subject(fixture.LiveRecords[^1].Entry.Lines[0]);
        packet.LedgerAmount.Evidence.Should().NotContain(item => item.SourceSubjectId == subsequentPostedSubject);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("amount")]
    [InlineData("line-id")]
    [InlineData("foreign-amount-scope")]
    [InlineData("currency")]
    public async Task RehashedBindingThatDoesNotReproduceTheLedger_IsVisiblyBlocked(string alteration)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var index = fixture.Snapshot.ReportAmounts.IndexOf(fixture.CashAmount);
        var changed = alteration switch
        {
            "amount" => fixture.CashAmount with { Amount = 999m },
            "line-id" => fixture.CashAmount with { LedgerEntryIds = [Guid.NewGuid()] },
            "foreign-amount-scope" => fixture.CashAmount with
            {
                Scope = fixture.Scope with { FundProfileId = "fund-beta" }
            },
            _ => fixture.CashAmount with { Currency = "EUR" }
        };
        var modified = fixture.Snapshot with
        {
            ReportAmounts = fixture.Snapshot.ReportAmounts.SetItem(index, changed)
        };
        ReportAmountBindingBuilder.TryReplayRetained(modified, out var rejected).Should().BeFalse();
        rejected.Should().BeNull("an unverified pack must never supply statement rows");
        fixture.Manifest = fixture.BuildManifest(modified);

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        AssertBlocked(packet);
        Action list = () => fixture.Service.List(Fixture.RunId, fixture.Access);
        list.Should().Throw<ReportingGovernanceException>();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlteredPayload_CannotReuseTheOriginalCertifiedCheckpoint(bool recomputePopulationDigest)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var changed = fixture.Snapshot with { PeriodVersion = fixture.Snapshot.PeriodVersion + 1 };
        var retained = changed.Retain();
        var original = fixture.Manifest.AuthoritativeSource!;
        if (!recomputePopulationDigest)
            retained = original.LedgerPopulation! with { PayloadJson = retained.PayloadJson };
        var source = original with
        {
            LedgerPopulation = retained,
            EvidenceIds = original.EvidenceIds.Where(id => !id.StartsWith("ledger-population:", StringComparison.Ordinal))
                .Append($"ledger-population:{retained.SnapshotId}:{retained.ContentHashSha256}").ToImmutableArray()
        };
        fixture.Manifest = fixture.Manifest with { AuthoritativeSource = source };

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        AssertBlocked(packet);
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task RehashedCertifiedRowsOutsideRetainedPopulation_BlockAmountProof()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var changedRow = new Dictionary<string, string>(fixture.Manifest.CertifiedDatasetRows[0])
        {
            ["netAmount"] = "999"
        };
        var changed = fixture.Manifest with
        {
            CertifiedDatasetRows = fixture.Manifest.CertifiedDatasetRows.SetItem(0, changedRow)
        };
        fixture.Manifest = changed with
        {
            CertifiedSnapshot = changed.CertifiedSnapshot! with
            {
                SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(changed)
            }
        };

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        AssertBlocked(packet);
        Action list = () => fixture.Service.List(Fixture.RunId, fixture.Access);
        list.Should().Throw<InvalidDataException>();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("unbound")]
    [InlineData("private-policy")]
    public async Task UnauthorizedReportScope_DeniesBeforeExposingAnAmount(string condition)
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var access = condition switch
        {
            "tenant" => fixture.Access with { TenantId = "tenant-beta", HasGlobalOverride = true },
            "company" => fixture.Access with { CompanyId = "company-beta", HasGlobalOverride = true },
            "unbound" => fixture.Access with { RequireBoundScope = false },
            _ => fixture.Access
        };
        if (condition == "private-policy")
            fixture.Manifest = fixture.Manifest with
            {
                ImmutableAccessScope = fixture.Manifest.ImmutableAccessScope! with
                {
                    Mode = ReportingGovernanceAccessMode.Private,
                    OwnerPrincipalId = "other-operator",
                    AllowOwnerAccess = true
                }
            };

        (await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, access)).Should().BeNull();
        Action list = () => fixture.Service.List(Fixture.RunId, access);
        list.Should().Throw<KeyNotFoundException>();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AmountEndpoints_UseReportingPermissionAndAuthenticatedScope()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        await using var allowed = await fixture.CreateAppAsync(UserPermission.ViewReporting | UserPermission.ViewLedgerReports);
        var amounts = await allowed.GetTestClient().GetFromJsonAsync<ReportLedgerAmountBindingDto[]>(
            fixture.AmountsRoute + "?tenantId=foreign&companyId=foreign", Json);
        amounts!.Single(item => item.Label == "Cash").Amount.Should().Be(100m);
        amounts.Should().OnlyContain(item => item.ProofAvailable == true);
        var packet = await allowed.GetTestClient().GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute, Json);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        var openingRoute = packet.LedgerAmount.Evidence.Single(item => item.EvidenceId == $"opening-source@{fixture.OpeningSubject}").Route!;
        (await allowed.GetTestClient().GetAsync(openingRoute)).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var denied = await fixture.CreateAppAsync(UserPermission.ViewLedgerReports);
        (await denied.GetTestClient().GetAsync(fixture.AmountsRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.GetTestClient().GetAsync(fixture.PacketRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.GetTestClient().GetAsync(openingRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var reportingOnly = await fixture.CreateAppAsync(UserPermission.ViewReporting);
        var reportingAmounts = await reportingOnly.GetTestClient().GetFromJsonAsync<ReportLedgerAmountBindingDto[]>(
            fixture.AmountsRoute, Json);
        reportingAmounts.Should().NotBeEmpty()
            .And.OnlyContain(item => item.ProofAvailable == false, "the proof route requires ledger-report access");
        (await reportingOnly.GetTestClient().GetAsync(fixture.PacketRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reportingOnly.GetTestClient().GetAsync(openingRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var foreign = await fixture.CreateAppAsync(UserPermission.ViewReporting, "company-beta");
        var response = await foreign.GetTestClient().GetAsync(fixture.AmountsRoute);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("100").And.NotContain("Cash");
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task AmountPassport_UsesTheCertifiedBalanceAndLinksOriginalPeriodPostingSubjects()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var permissions = UserPermission.ViewReporting | UserPermission.ViewLedgerReports;
        await using var app = await fixture.CreateAppAsync(permissions, includeRestatement: true);
        var client = app.GetTestClient();
        var rows = await client.GetFromJsonAsync<ReportLedgerAmountBindingDto[]>(fixture.AmountsRoute, Json);
        var reference = rows!.Single(row => row.SubjectId == fixture.ReportSubject).AmountPassport!;
        var route = Meridian.Tests.TestHelpers.AmountPassportTestRoutes.PassportRoute(reference.Identity);
        var passport = (await client.GetFromJsonAsync<AmountPassportDto>(route, Json))!;

        passport.Reference.Identity.Should().Be(reference.Identity);
        passport.ExactValue.Should().Be("100", "the certified balance includes the 125 opening debit and 25 current credit");
        passport.Reference.Origin.Should().Be("calculated");
        var source = passport.Sources.Single(record => record.Id == fixture.OpeningSubject).Passport!;
        source.Scope.PeriodId.Should().Be(fixture.Opening.PeriodId);
        source.Revision.Should().Be("1");
        passport.History.Should().ContainSingle(record => record.Kind == "successor" && record.Id == "retained-restatement");
        passport.Status.Should().Be("superseded");
        passport.Gaps.Should().BeEmpty();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();

        await using var mismatched = await fixture.CreateAppAsync(permissions, certifiedCheckpoint: new string('d', 64));
        (await mismatched.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await using var denied = await fixture.CreateAppAsync(UserPermission.ViewReporting);
        (await denied.GetTestClient().GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OpeningSourceRoute_RevalidatesTheCompleteRetainedBalanceBeforeOpeningManifest()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        await using var app = await fixture.CreateAppAsync(UserPermission.ViewReporting | UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();
        var packet = await client.GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute, Json);
        var route = packet!.LedgerAmount!.Evidence.Single(item => item.EvidenceId == $"opening-source@{fixture.OpeningSubject}").Route!;
        // Changing the other contributor invalidates this formerly verified complete amount.
        await File.WriteAllTextAsync(fixture.CurrentSourcePath!, "changed after drawer opened");

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ledger-amount-proof-stale");
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    private static void AssertBlocked(EvidencePacketDto? packet)
    {
        packet.Should().NotBeNull();
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Blocked);
        packet.Completeness.Status.Should().Be(EvidenceStatusDto.Blocked);
        packet.ProofChain!.Status.Should().Be(EvidenceStatusDto.Blocked);
        packet.LedgerAmount.Evidence.Should().BeEmpty();
        packet.Nodes.SelectMany(node => node.ArtifactRefs).Should().BeEmpty();
        packet.Warnings.Should().NotBeEmpty();
    }

    private static ReportingAuthoritativeSourceCheckpoint LegacyCheckpoint(ReportingAuthoritativeSourceCheckpoint source)
    {
        var checkpointId = "ledger-checkpoint-" + source.CheckpointHash[..32];
        return source with
        {
            CheckpointId = checkpointId,
            LedgerPopulation = null,
            EvidenceIds = source.EvidenceIds
                .Where(id => !id.StartsWith("ledger-population:", StringComparison.Ordinal))
                .Select(id => id == $"reporting-source-checkpoint:{source.CheckpointId}:{source.CheckpointHash}"
                    ? $"reporting-source-checkpoint:{checkpointId}:{source.CheckpointHash}" : id).ToImmutableArray()
        };
    }

    [Fact]
    public async Task FrozenNativeAccountingDecision_DisclosesUpstreamPreparerWithoutOrdinaryApprovalCredit()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync(preparerAttested: true);
        var retained = fixture.Opening.Entry.Metadata.PreparerAttestation!;
        // Current records are irrelevant to an already retained report's classification.
        fixture.LiveRecords.Clear();

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        var amount = packet!.LedgerAmount!;
        amount.Status.Should().Be(EvidenceStatusDto.Ready);
        amount.Amount.Should().Be(100m);
        var disclosure = amount.AccountingPreparerAttestations.Should().ContainSingle().Which;
        disclosure.Classification.Should().Be(LedgerAmountApprovalClassification.PreparerAttestation);
        disclosure.AttestationId.Should().Be(retained.Receipt.AttestationId);
        disclosure.SourceScope.PeriodId.Should().Be(fixture.Opening.PeriodId).And.NotBe(fixture.Scope.PeriodId);
        amount.OrdinaryRecordedApprovalSatisfied.Should().BeFalse();
        // Even an independent report-level approval does not reclassify the upstream posting.
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, true).Should().BeFalse();
        JsonSerializer.Serialize(packet, Json).Should().NotContain("private-retained-operands")
            .And.NotContain("entitlementSnapshotJson");
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task MissingNativeContributorsSource_BlocksProofButDoesNotEraseAccountingDecision()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync(preparerAttested: true);
        var attestationId = fixture.Opening.Entry.Metadata.PreparerAttestation!.Receipt.AttestationId;
        File.Delete(fixture.OpeningSourcePath!);

        var packet = await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access);

        AssertBlocked(packet);
        packet!.LedgerAmount!.AccountingPreparerAttestations.Should().ContainSingle()
            .Which.AttestationId.Should().Be(attestationId);
        packet.LedgerAmount.OrdinaryRecordedApprovalSatisfied.Should().BeFalse();
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidFrozenNativeScope_IsUnknownWithoutBorrowingCurrentOrReportApproval()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync("invalid-native-scope", preparerAttested: true);

        var amount = (await fixture.Service.GetPacketAsync(fixture.ReportSubject, fixture.Scope, fixture.Access))!.LedgerAmount!;

        amount.Status.Should().Be(EvidenceStatusDto.Ready);
        var disclosure = amount.AccountingPreparerAttestations.Should().ContainSingle().Which;
        disclosure.Classification.Should().Be(LedgerAmountApprovalClassification.Unknown);
        disclosure.AttestationId.Should().BeNull();
        disclosure.ValidationIssues.Should().NotBeEmpty();
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, true).Should().BeFalse();
        JsonSerializer.Serialize(amount, Json).Should().NotContain("foreign-private-tenant");
        fixture.LiveJournals.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void NativeDecisionUnion_DeduplicatesExactReceiptsAndRejectsConflictingBindings()
    {
        var scope = new LedgerAmountScopeDto("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid());
        var item = new AccountingPreparerAttestationDisclosureDto(1,
            LedgerAmountApprovalClassification.PreparerAttestation, "Attested by preparer", scope, [Guid.NewGuid()], [])
        { AttestationId = Guid.NewGuid(), EventId = Guid.NewGuid() };

        AccountingPreparerAttestationDisclosure.Union([item, item])!.Should().ContainSingle().Which.Should().Be(item);
        var conflicting = item with { EventId = Guid.NewGuid(), JournalEntryIds = [Guid.NewGuid()] };
        var result = AccountingPreparerAttestationDisclosure.Union([item, conflicting])!.Should().ContainSingle().Which;
        result.Classification.Should().Be(LedgerAmountApprovalClassification.Unknown);
        result.AttestationId.Should().BeNull();
        result.JournalEntryIds.Should().HaveCount(2);
    }

    private sealed class Fixture : IDisposable
    {
        public const string RunId = "retained-trial-balance";
        public string OrganizationId { get; init; } = "organization-alpha";
        private const string TemplateId = "trial-balance";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "report-amount-proof-" + Guid.NewGuid().ToString("N"));
        private readonly Guid _aggregateId = Guid.NewGuid();
        private readonly Guid _openingPeriodId = Guid.NewGuid();
        private readonly Guid _openingJournalId = Guid.NewGuid();
        private readonly Guid _openingCashId = Guid.NewGuid();
        private readonly Guid _currentJournalId = Guid.NewGuid();
        private readonly Guid _currentCashId = Guid.NewGuid();
        private readonly IReportingRunStore _runs = Substitute.For<IReportingRunStore>();
        private readonly FileEvidenceArtifactStore _artifacts;
        public ILedgerJournalStore LiveJournals { get; } = Substitute.For<ILedgerJournalStore>();
        public List<LedgerJournalEntryRecord> LiveRecords { get; } = [];
        public AccountingBasisKindDto Basis { get; init; } = AccountingBasisKindDto.Gaap;
        public LedgerAmountScopeDto Scope { get; init; } = new("tenant-alpha", "company-alpha", "fund-alpha", Guid.NewGuid(), Guid.NewGuid());
        public ReportAccessQueryContext Access => new("controller", CompanyId: Scope.CompanyId,
            TenantId: Scope.TenantId, RequireBoundScope: true);
        public ReportLedgerAmountProvenanceService Service { get; }
        public ReportingLedgerPopulationSnapshot Snapshot { get; private set; } = null!;
        public ReportingOutputManifest Manifest { get; set; } = null!;
        public LedgerJournalEntryRecord Opening { get; private set; } = null!;
        public LedgerJournalEntryRecord Current { get; private set; } = null!;
        public LedgerEntry OpeningCash => Opening.Entry.Lines[0];
        public LedgerEntry CurrentCash => Current.Entry.Lines[0];
        public string OpeningSubject => $"{_openingJournalId:D}:{_openingCashId:D}:debit";
        public string CurrentSubject => $"{_currentJournalId:D}:{_currentCashId:D}:credit";
        public ReportLedgerAmountBindingDto CashAmount => Snapshot.ReportAmounts.Single(item => item.Label == "Cash");
        public string ReportSubject => $"report:{RunId}:{CashAmount.AmountId}";
        public string AmountsRoute => $"/api/fund-structure/reporting/runs/{RunId}/amounts";
        public string PacketRoute => $"/api/workstation/evidence/subjects/ledger-amount/{ReportSubject}/packet"
            + $"?fundProfileId={Scope.FundProfileId}&ledgerBookId={Scope.LedgerBookId:D}&periodId={Scope.PeriodId:D}";
        public string? CurrentSourcePath { get; private set; }
        public string? OpeningSourcePath { get; private set; }
        public string? CurrentManifestPath { get; private set; }

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            _artifacts = new FileEvidenceArtifactStore(_root, NullLogger<FileEvidenceArtifactStore>.Instance);
            LiveJournals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
                .Returns(_ => LiveRecords);
            _runs.GetManifest(Arg.Any<string>(), RunId).Returns(_ => Manifest);
            Service = new ReportLedgerAmountProvenanceService(_runs,
                new PostedLedgerAmountProvenanceService(LiveJournals, null, null, _artifacts));
        }

        public async Task CaptureAsync(string? condition = null, bool preparerAttested = false)
        {
            // "shared-source" retains one document identity against both contributing lines.
            var sharedSource = condition == "shared-source";
            var opening = await RetainAsync(OpeningSubject, sharedSource ? "shared-source" : "opening-source", Scope with { PeriodId = _openingPeriodId });
            var sourceScope = condition == "foreign-source-scope" ? Scope with { FundProfileId = "fund-beta" } : Scope;
            var current = await RetainAsync(CurrentSubject, sharedSource ? "shared-source" : "current-source", sourceScope);
            if (condition == "changed-digest")
                current = current with { ContentHash = new string('a', 64) };
            if (condition == "missing-vault")
                current = current with { Uri = "vault:" + Guid.NewGuid().ToString("N") };
            if (condition == "unreviewed")
                current = current with { ReviewStatus = "NeedsReview" };
            Opening = NewRecord(_openingPeriodId, new DateTimeOffset(2026, 9, 15, 12, 0, 0, TimeSpan.Zero),
                1, 125m, [opening], _openingJournalId, _openingCashId);
            Current = NewRecord(Scope.PeriodId, new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero),
                2, -25m, [current], _currentJournalId, _currentCashId);
            if (preparerAttested)
            {
                Opening = AccountingPreparerAttestationTestData.Attach(Opening, Scope with { PeriodId = _openingPeriodId });
                if (condition == "invalid-native-scope")
                    Opening = AccountingPreparerAttestationTestData.WithMetadata(Opening, Opening.Entry.Metadata with
                    {
                        PreparerAttestation = Opening.Entry.Metadata.PreparerAttestation! with { TenantId = "foreign-private-tenant" }
                    });
            }
            LiveRecords.AddRange([Opening, Current]);
            var periodStart = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
            var cutoff = new DateTimeOffset(2026, 10, 31, 23, 59, 59, TimeSpan.Zero);
            var rows = Current.Entry.Lines.Select(line => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
            {
                ["journalEntryId"] = line.JournalEntryId.ToString("D"),
                ["entryId"] = line.EntryId.ToString("D"),
                ["account"] = line.Account.Name,
                ["netAmount"] = (line.Debit - line.Credit).ToString(CultureInfo.InvariantCulture)
            }).ToImmutableArray();
            Snapshot = new ReportingLedgerPopulationSnapshot(Scope,
                new LedgerReportPackRequest(RunId, Scope.FundProfileId, Scope.PeriodId.ToString("D"),
                    periodStart, cutoff, cutoff, "USD", "controller", DateTimeOffset.UtcNow,
                    lineDimensions: Dimensions), [Opening, Current], [])
            {
                PeriodVersion = 1,
                DatasetRows = rows
            };
            Snapshot = Snapshot with { ReportAmounts = ReportAmountBindingBuilder.Build(Snapshot) };
            Manifest = BuildManifest(Snapshot);
        }

        private LedgerLineDimensionSet Dimensions => new(Scope.FundProfileId,
            OrganizationId: OrganizationId, BookId: Scope.LedgerBookId.ToString("D"));

        public LedgerJournalEntryRecord NewRecord(Guid periodId, DateTimeOffset timestamp, long sequence,
            decimal signedCash, IReadOnlyList<JournalEvidenceReference> evidence, Guid? journalId = null, Guid? cashId = null)
        {
            var id = journalId ?? Guid.NewGuid();
            var amount = Math.Abs(signedCash);
            const string description = "Retained activity";
            var cash = new LedgerEntry(cashId ?? Guid.NewGuid(), id, timestamp,
                new LedgerAccount("Cash", LedgerAccountType.Asset),
                signedCash > 0m ? amount : 0m, signedCash < 0m ? amount : 0m, description, Dimensions);
            var equity = new LedgerEntry(Guid.NewGuid(), id, timestamp,
                new LedgerAccount("Capital", LedgerAccountType.Equity), cash.Credit, cash.Debit, description, Dimensions);
            return new LedgerJournalEntryRecord(new JournalEntry(id, timestamp, description, [cash, equity],
                new JournalEntryMetadata(EvidenceReferences: evidence)), _aggregateId, periodId, null, null,
                sequence, DateTimeOffset.UtcNow, Basis);
        }

        private async Task<JournalEvidenceReference> RetainAsync(string subjectId, string evidenceId, LedgerAmountScopeDto scope)
        {
            var retainedSubject = PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(subjectId, scope);
            var intake = await _artifacts.WriteIntakeArtifactAsync(new EvidenceVaultIntakeRequestDto(
                "ledger-amount", retainedSubject, "upload", evidenceId + ".txt",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(evidenceId)), "text/plain", "bank")
            {
                TenantId = scope.TenantId,
                Scope = scope.CompanyId,
                Actor = "preparer"
            });
            var review = await _artifacts.ReviewDocumentAsync(intake.VaultIdentity.VaultId, intake.Document!.DocumentId,
                scope.TenantId, scope.CompanyId, new EvidenceVaultDocumentReviewRequestDto(
                    EvidenceDocumentReviewStatusDto.Accepted, "reviewer", ExtractionStatus: EvidenceExtractionStatusDto.Accepted)
                {
                    ConfirmedFields = [new EvidenceDocumentConfirmedFieldDto("amount", "retained", "reviewer", DateTimeOffset.UtcNow)]
                });
            var identity = await _artifacts.TryGetVaultIdentityAsync(intake.VaultIdentity.VaultId, scope.TenantId, scope.CompanyId);
            if (evidenceId == "current-source")
            {
                CurrentManifestPath = Path.Combine(_root, identity!.ManifestPath);
                CurrentSourcePath = Path.Combine(_root, identity.Artifacts[0].RelativePath);
            }
            if (evidenceId == "opening-source")
                OpeningSourcePath = Path.Combine(_root, identity!.Artifacts[0].RelativePath);
            return new JournalEvidenceReference(evidenceId, "vault:" + identity!.VaultId,
                "source-document", "bank", identity.RetainedAt, "preparer", retainedSubject,
                identity.ContentHashSha256, evidenceId, ReviewStatus: "Accepted", ReviewedBy: "reviewer",
                ReviewedAtUtc: review!.AuditEvent.RecordedAt, SubjectType: "ledger-amount");
        }

        public ReportingOutputManifest BuildManifest(ReportingLedgerPopulationSnapshot snapshot,
            ReportingOutputFormatDto outputFormat = ReportingOutputFormatDto.Pdf)
        {
            var now = DateTimeOffset.UtcNow;
            var asOfDate = DateOnly.FromDateTime(snapshot.Request.AsOf.UtcDateTime);
            var retained = snapshot.Retain();
            var source = new ReportingAuthoritativeSourceCheckpoint("durable-ledger-journal", "source-alpha",
                Scope.TenantId, OrganizationId, Scope.CompanyId, Scope.FundProfileId,
                Scope.LedgerBookId.ToString("D"), Scope.PeriodId.ToString("D"), Basis.ToString(), asOfDate,
                snapshot.Request.AsOf, retained.HighestGlobalSequence, 1, snapshot.DatasetRows.Length,
                "pending", new string('0', 64), now, [])
            { LedgerPopulation = retained };
            var checkpointHash = snapshot.ComputeCheckpointHash(source);
            var checkpointId = ReportingRetainedLedgerPopulationValidation.BuildCheckpointId(checkpointHash);
            source = source with
            {
                CheckpointId = checkpointId,
                CheckpointHash = checkpointHash,
                EvidenceIds = [$"reporting-source-checkpoint:{checkpointId}:{checkpointHash}",
                    $"ledger-population:{retained.SnapshotId}:{retained.ContentHashSha256}"]
            };
            var parameters = new ReportingRunParametersDto(new ReportingRunScopeDto(Scope.FundProfileId),
                Scope.PeriodId.ToString("D"), asOfDate, new ReportingLedgerBookSelectionDto(LedgerBookId: Scope.LedgerBookId),
                Basis switch
                {
                    AccountingBasisKindDto.Gaap => ReportingAccountingBasisDto.Gaap,
                    AccountingBasisKindDto.Primary => ReportingAccountingBasisDto.Management,
                    _ => throw new InvalidOperationException("Unsupported test accounting basis.")
                }, "USD", ReportingConsolidationLevelDto.Fund,
                outputFormat, ReportingFinalityDto.Draft, true, false);
            var certified = new ReportingCertifiedSnapshotScope(Scope.TenantId, OrganizationId, Scope.CompanyId,
                Scope.FundProfileId, Scope.LedgerBookId.ToString("D"), Scope.PeriodId.ToString("D"),
                "snapshot-alpha", new string('0', 64), "reconciliation-alpha", now, checkpointId,
                checkpointHash, new string('c', 64), ReportingCanonicalParameterSerializer.Serialize(parameters),
                ReportingCanonicalParameterSerializer.ComputeHash(parameters));
            var template = new VersionedReportTemplateIdDto(TemplateId, 1);
            var manifest = new ReportingOutputManifest(RunId, TemplateId, asOfDate, ReportingRunStatus.Draft,
                [], [], 1, ReportingRunTrigger.AdHoc, ResolvedTemplate: template, ResolvedParameters: parameters,
                Readiness: new ReportingRunReadinessDto("readiness-alpha", now, template, parameters,
                    ReportingRunReadinessStatusDto.Ready, true, false,
                    [new ReportingRunReadinessCheckDto("source", "Source", ReportingRunReadinessStatusDto.Ready,
                        "Retained ledger source is ready.", 0, true, true, EvidenceReferences: ["source:ready"])], [], new string('d', 64)),
                OperationalScope: new ReportingOperationalScope(Scope.TenantId, OrganizationId, Scope.CompanyId,
                    Scope.FundProfileId, Scope.LedgerBookId.ToString("D"), Scope.PeriodId.ToString("D")),
                ImmutableAccessScope: new ReportingAccessScope("company-reporting", "1",
                    ReportingGovernanceAccessMode.CompanyWide, null, false, [], new string('a', 64)),
                CertifiedSnapshot: certified, AuthoritativeSource: source, CertifiedDatasetRows: snapshot.DatasetRows);
            manifest = manifest with
            {
                Artifacts = ReportingArtifactDeclaration.Build(manifest).Select(artifact => artifact.ArtifactId).ToImmutableArray()
            };
            return manifest with
            {
                CertifiedSnapshot = certified with { SnapshotHash = ReportingCertifiedManifestValidation.ComputeSnapshotHash(manifest) }
            };
        }

        public async Task<WebApplication> CreateAppAsync(UserPermission permission, string? companyId = null,
            bool includeRestatement = false, string? certifiedCheckpoint = null)
        {
            var coordinator = Substitute.For<IReportingGovernanceEndpointCoordinator>();
            var snapshot = Manifest.CertifiedSnapshot!;
            var run = new GovernedReportingRun(RunId, "series-alpha", 1, TemplateId, "1",
                Manifest.OperationalScope!, Manifest.ImmutableAccessScope!,
                certifiedCheckpoint is null ? snapshot : snapshot with { SourceCheckpointHash = certifiedCheckpoint },
                new ReportingAuthorityScope("controller", Scope.TenantId, OrganizationId, Scope.CompanyId,
                    [ReportingGovernancePermission.CreateRun], ReportingCommandOrigin.HumanOperator, "request-alpha"),
                DateTimeOffset.UtcNow, null, GovernedReportingExecutionState.Succeeded, GovernedReportingState.Draft,
                1, null, null, null, []);
            coordinator.GetAsync(RunId, Arg.Any<ReportingGovernanceCallerContext>(),
                Arg.Any<CancellationToken>()).Returns(run);
            coordinator.ListAsync(run.SeriesId, Arg.Any<ReportingGovernanceCallerContext>(),
                Arg.Any<CancellationToken>()).Returns(includeRestatement
                ? [run, run with { RunId = "retained-restatement", RestatementOfRunId = run.RunId,
                    Revision = 2, GovernanceState = GovernedReportingState.Released }]
                : [run]);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(coordinator);
            builder.Services.AddSingleton(_runs);
            builder.Services.AddSingleton(Service);
            builder.Services.AddSingleton<IEvidenceArtifactStore>(_artifacts);
            builder.Services.AddEvidenceWorkflowFabric();
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
                context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.ReportingAnalyst;
                context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Scope.TenantId;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = companyId ?? Scope.CompanyId;
                await next();
            });
            app.MapReportingGovernanceEndpoints(Json);
            app.MapEvidenceEndpoints(Json);
            await app.StartAsync();
            return app;
        }

        public static string Subject(LedgerEntry line) => $"{line.JournalEntryId:D}:{line.EntryId:D}:{(line.Debit > 0m ? "debit" : "credit")}";
        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}

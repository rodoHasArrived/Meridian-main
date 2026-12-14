using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.TestHelpers;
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

public sealed class PostedLedgerAmountProvenanceTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("verified", "complete")]
    [InlineData("expired", "stale")]
    [InlineData("missing", "review-required")]
    public async Task AmountPassport_RetainsExactValueAndDistinguishesEvidenceStates(string condition, string status)
    {
        using var fixture = new Fixture();
        if (condition != "missing")
        {
            fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source",
                expiresAt: condition == "expired" ? DateTimeOffset.UtcNow.AddDays(-1) : null));
        }
        var identity = fixture.PassportIdentity;
        var route = AmountPassportTestRoutes.PassportRoute(identity);
        await using var app = await fixture.CreateAppAsync();
        var client = app.GetTestClient();

        using var response = await client.GetAsync(route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var passport = (await response.Content.ReadFromJsonAsync<AmountPassportDto>(Json))!;
        passport.Reference.Identity.Should().Be(identity);
        passport.ExactValue.Should().Be("125");
        passport.Reference.Currency.Should().Be("USD");
        passport.Status.Should().Be(status);
        passport.SchemaVersion.Should().Be(NumberPassportContract.CurrentVersion);
        passport.EvidenceStatus.Should().Be(status switch
        {
            "complete" => EvidenceStatusDto.Ready,
            "stale" => EvidenceStatusDto.Stale,
            _ => EvidenceStatusDto.ReviewRequired
        });
        passport.Approvals.Should().BeEmpty("no accounting decision is retained with this posting");
        passport.Permissions.Should().Match<AmountPassportPermissionsDto>(value =>
            value.View == "allowed" && value.Amend == "read-only" && value.PeriodStatus == "Open");
        passport.Components.Select(value => value.Component).Should().BeEquivalentTo(
            ["scope", "source", "calculation", "freshness", "evidence", "history", "permissions"]);
        if (status == "complete")
        {
            passport.Gaps.Should().BeEmpty();
            var evidence = passport.Evidence.Should().ContainSingle().Subject;
            (await client.GetAsync(evidence.Href)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        else
        {
            passport.Gaps.Should().NotBeEmpty();
            passport.Evidence.Should().BeEmpty();
            passport.Freshness.Status.Should().Be(status);
        }
    }

    [Fact]
    public async Task AmountPassport_RejectsForeignCompanyAndChangedDateBasisAndRevision()
    {
        using var fixture = new Fixture();
        await using var app = await fixture.CreateAppAsync();
        var client = app.GetTestClient();
        var identity = fixture.PassportIdentity;
        var mismatches = new[]
        {
            identity with { AsOf = "2026-10-02T00:00:00Z" },
            identity with { Revision = "2" },
            identity with { Scope = identity.Scope with { Basis = "Tax" } },
            identity with { Scope = identity.Scope with { EntityId = "foreign-entity" } }
        };
        foreach (var mismatch in mismatches)
        {
            using var result = await client.GetAsync(AmountPassportTestRoutes.PassportRoute(mismatch));
            result.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await result.Content.ReadAsStringAsync()).Should().NotContain("125");
        }
        (await client.GetAsync(AmountPassportTestRoutes.PassportRoute(identity with
        {
            Scope = identity.Scope with { CompanyId = "other-company" }
        }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var denied = await fixture.CreateAppAsync(UserPermission.ViewTrades);
        (await denied.GetTestClient().GetAsync(AmountPassportTestRoutes.PassportRoute(identity)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RetainedIntakeAndReview_AmountPacketContainsOnlyItsSupportingEvidence()
    {
        using var fixture = new Fixture();
        var selected = await fixture.RetainAsync(fixture.SubjectId, "selected-source");
        var sibling = await fixture.RetainAsync(fixture.CreditSubjectId, "unrelated-credit-source");
        fixture.SetReferences(selected, sibling);
        await using var app = await fixture.CreateAppAsync();

        var response = await app.GetTestClient().GetAsync(fixture.PacketRoute);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var packet = await response.Content.ReadFromJsonAsync<EvidencePacketDto>(Json);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        packet.LedgerAmount.Amount.Should().Be(125m);
        packet.LedgerAmount.Scope.Should().Be(fixture.Scope);
        packet.LedgerAmount.Evidence.Select(item => item.EvidenceId).Should().Contain("selected-source")
            .And.NotContain("unrelated-credit-source").And.NotContain("unrelated-case");
        packet.Nodes.Select(node => node.EvidenceId).Should().NotContain("unrelated-case");
        var proofRoute = packet.LedgerAmount.Evidence.Single(item => item.EvidenceId == "selected-source").Route;
        var manifest = await app.GetTestClient().GetStringAsync(proofRoute);
        manifest.Should().Contain("selected-source").And.NotContain("unrelated-credit-source");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameNameAndSameSymbolAcrossFunds_CannotBecomeAmountProof(bool foreignTenant)
    {
        using var fixture = new Fixture();
        var selected = await fixture.RetainAsync(fixture.SubjectId, "selected-source");
        var foreignScope = fixture.Scope with { FundProfileId = "fund-beta", LedgerBookId = Guid.NewGuid(), PeriodId = Guid.NewGuid() };
        if (foreignTenant)
            foreignScope = foreignScope with { TenantId = "tenant-beta", CompanyId = "company-beta" };
        var foreign = await fixture.RetainAsync(fixture.SubjectId, "foreign-source", foreignScope);
        fixture.SetReferences(selected, foreign);

        var packet = await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Blocked);
        packet.LedgerAmount.Evidence.Select(item => item.EvidenceId).Should().NotContain("foreign-source");
        // Both posted lines deliberately share the same Cash/XYZ display identity.
        packet.LedgerAmount.Evidence.Should().Contain(item => item.EvidenceId == "selected-source");
        packet.Nodes.Should().OnlyContain(node => !node.Summary.Contains("foreign-source", StringComparison.Ordinal));
        (await fixture.Service.GetPacketAsync(fixture.SubjectId, foreignScope)).Should().BeNull();
    }

    [Fact]
    public async Task PostedProof_RequiresTheRequestedSideOfTheSelectedLine()
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));

        var wrongDebit = fixture.SubjectId.Replace(":debit", ":credit", StringComparison.Ordinal);
        var wrongCredit = fixture.CreditSubjectId.Replace(":credit", ":debit", StringComparison.Ordinal);
        (await fixture.Service.GetPacketAsync(wrongDebit, fixture.Scope)).Should().BeNull();
        (await fixture.Service.GetPacketAsync(wrongCredit, fixture.Scope)).Should().BeNull();
        (await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope))!.LedgerAmount!.Status
            .Should().Be(EvidenceStatusDto.Ready);
    }

    [Fact]
    public async Task MissingSourceEvidence_NeverMakesRootLedgerRecordReadyProof()
    {
        using var fixture = new Fixture();
        fixture.SetReferences();

        var packet = await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.ReviewRequired);
        packet.LedgerAmount.Evidence.Should().ContainSingle(item => item.Kind == "ledger-record");
        packet.Completeness.Status.Should().Be(EvidenceStatusDto.ReviewRequired);
        packet.ProofChain.Status.Should().Be(EvidenceStatusDto.ReviewRequired);
    }

    [Theory]
    [InlineData("missing-manifest")]
    [InlineData("missing-source")]
    [InlineData("changed-source")]
    [InlineData("expired")]
    [InlineData("stale-retention")]
    [InlineData("unreviewed")]
    [InlineData("unscoped")]
    public async Task UnverifiableSource_IsWithheldAndRequiresReview(string condition)
    {
        using var fixture = new Fixture();
        var reference = await fixture.RetainAsync(fixture.SubjectId, "selected-source", expiresAt:
            condition == "expired" ? DateTimeOffset.UtcNow.AddDays(-1) : null);
        if (condition == "stale-retention")
            reference = reference with { RetainedAtUtc = reference.RetainedAtUtc.AddMinutes(-1) };
        if (condition == "unreviewed")
            reference = reference with { ReviewStatus = "NeedsReview" };
        if (condition == "unscoped")
            reference = reference with { SubjectId = null, SubjectType = null };
        fixture.SetReferences(reference);
        if (condition == "missing-manifest")
            File.Delete(fixture.LastManifestPath!);
        if (condition == "missing-source")
            File.Delete(fixture.LastSourcePath!);
        if (condition == "changed-source")
            await File.WriteAllTextAsync(fixture.LastSourcePath!, "tampered");

        var packet = await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.ReviewRequired);
        packet.LedgerAmount.Evidence.Should().ContainSingle(item => item.Kind == "ledger-record");
        packet.Nodes.SelectMany(node => node.ArtifactRefs).Should().BeEmpty();
    }

    [Theory]
    [InlineData("duplicate-reference")]
    [InlineData("changed-digest")]
    [InlineData("foreign-vault-subject")]
    [InlineData("duplicate-journal")]
    public async Task AmbiguousOrForeignEvidence_IsBlockedWithoutAProofRoute(string condition)
    {
        using var fixture = new Fixture();
        var reference = await fixture.RetainAsync(fixture.SubjectId, "selected-source",
            condition == "foreign-vault-subject" ? fixture.Scope with { PeriodId = Guid.NewGuid() } : null);
        if (condition == "foreign-vault-subject")
            reference = reference with { SubjectId = PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(fixture.SubjectId, fixture.Scope) };
        if (condition == "changed-digest")
            reference = reference with { ContentHash = new string('a', 64) };
        fixture.SetReferences(condition == "duplicate-reference" ? [reference, reference] : [reference]);
        if (condition == "duplicate-journal")
            fixture.Records.Add(fixture.Records[0]);

        var packet = await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope);

        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Blocked);
        packet.Nodes.SelectMany(node => node.ArtifactRefs).Should().BeEmpty();
    }

    [Theory]
    [InlineData("fund")]
    [InlineData("book")]
    [InlineData("period")]
    [InlineData("tenant")]
    [InlineData("company")]
    public async Task ExactAccountingScope_IsRequired(string dimension)
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        var scope = dimension switch
        {
            "fund" => fixture.Scope with { FundProfileId = "fund-beta" },
            "book" => fixture.Scope with { LedgerBookId = Guid.NewGuid() },
            "period" => fixture.Scope with { PeriodId = Guid.NewGuid() },
            "tenant" => fixture.Scope with { TenantId = "tenant-beta" },
            _ => fixture.Scope with { CompanyId = "company-beta" }
        };

        (await fixture.Service.GetPacketAsync(fixture.SubjectId, scope)).Should().BeNull();
    }

    [Fact]
    public async Task EndpointRejectsMissingDuplicateAndForeignScope_AndIgnoresSpoofedTenant()
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        await using var app = await fixture.CreateAppAsync();
        var client = app.GetTestClient();

        (await client.GetAsync(fixture.PacketRoute.Split('?')[0])).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(fixture.PacketRoute + "&periodId=" + fixture.Scope.PeriodId)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(fixture.PacketRoute.Replace("fund-alpha", "fund-beta", StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var spoof = await client.GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute + "&tenantId=foreign&companyId=foreign", Json);
        spoof!.LedgerAmount!.Scope.TenantId.Should().Be("tenant-alpha");
        spoof.LedgerAmount.Scope.CompanyId.Should().Be("company-alpha");
        (await client.GetAsync(fixture.PacketRoute.Replace(":debit", ":credit", StringComparison.Ordinal))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LedgerReadPermissionOpensAmountAndRetainedManifest_ReportingOnlyCannotReadAmount()
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        await using var app = await fixture.CreateAppAsync(UserPermission.ViewLedgerReports);
        var packet = await app.GetTestClient().GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute, Json);
        var source = packet!.LedgerAmount!.Evidence.Single(item => item.EvidenceId == "selected-source");
        (await app.GetTestClient().GetAsync(source.Route)).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var reportingApp = await fixture.CreateAppAsync(UserPermission.ViewReporting);
        (await reportingApp.GetTestClient().GetAsync(fixture.PacketRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reportingApp.GetTestClient().GetAsync(fixture.PacketRoute.Replace("/packet?", "/graph?", StringComparison.Ordinal)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reportingApp.GetTestClient().GetAsync(source.Route)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LedgerOnlyCannotReadReportingPacketGraphOrRetainedManifests()
    {
        using var fixture = new Fixture();
        var report = await fixture.Artifacts.WriteIntakeArtifactAsync(new EvidenceVaultIntakeRequestDto(
            "report-pack", "current", "upload", "report.txt", Convert.ToBase64String("report evidence"u8.ToArray()))
        {
            TenantId = fixture.Scope.TenantId,
            Scope = fixture.Scope.CompanyId,
            Actor = "preparer"
        });
        await using var app = await fixture.CreateAppAsync(UserPermission.ViewLedgerReports);
        var client = app.GetTestClient();

        (await client.GetAsync("/api/workstation/evidence/subjects/report-pack/current/packet"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/workstation/evidence/subjects/report-pack/current/graph"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync(report.VaultIdentity.ManifestRoute)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync($"/workstation/evidence/vault/{report.VaultIdentity.VaultId}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("_vault")]
    [InlineData("_vault ")]
    [InlineData(" _vault")]
    [InlineData("_VAULT")]
    [InlineData("_VaUlT")]
    [InlineData(" _VaUlT ")]
    public async Task LegacyVaultAliasesAuthorizeTheRetainedSubjectBeforeOpeningItsManifest(string alias)
    {
        using var fixture = new Fixture();
        var reference = await fixture.RetainAsync(fixture.SubjectId, "selected-source");
        var identity = await fixture.Artifacts.TryGetVaultIdentityAsync(
            reference.Uri["vault:".Length..], fixture.Scope.TenantId, fixture.Scope.CompanyId);
        var route = identity!.ManifestRoute.Replace("/evidence/_vault/",
            $"/evidence/{Uri.EscapeDataString(alias)}/", StringComparison.Ordinal);
        await using var reportingApp = await fixture.CreateAppAsync(UserPermission.ViewReporting);

        var denied = await reportingApp.GetTestClient().GetAsync(route);

        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.Content.ReadAsStringAsync()).Should().NotContain("selected-source");
        await using var ledgerApp = await fixture.CreateAppAsync(UserPermission.ViewLedgerReports);
        var allowed = await ledgerApp.GetTestClient().GetAsync(route);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await allowed.Content.ReadAsStringAsync()).Should().Contain("selected-source")
            .And.Contain(reference.SubjectId);
    }

    [Theory]
    [InlineData("_vault.", "")]
    [InlineData("_vault. .", "")]
    [InlineData("_vault", ".")]
    [InlineData("_vault", ". ")]
    [InlineData(" _VAULT ", " .")]
    public async Task LegacyVaultPathAliasesCannotOpenAFileWithoutItsRetainedIdentity(string alias, string vaultSuffix)
    {
        using var fixture = new Fixture();
        var reference = await fixture.RetainAsync(fixture.SubjectId, "selected-source");
        var vaultId = reference.Uri["vault:".Length..];
        var identity = await fixture.Artifacts.TryGetVaultIdentityAsync(vaultId, fixture.Scope.TenantId, fixture.Scope.CompanyId);
        var route = identity!.ManifestRoute.Replace($"/evidence/_vault/{vaultId}/",
            $"/evidence/{Uri.EscapeDataString(alias)}/{Uri.EscapeDataString(vaultId + vaultSuffix)}/", StringComparison.Ordinal);

        foreach (var permission in new[] { UserPermission.ViewReporting, UserPermission.ViewLedgerReports })
        {
            await using var app = await fixture.CreateAppAsync(permission);
            var response = await app.GetTestClient().GetAsync(route);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await response.Content.ReadAsStringAsync()).Should().NotContain("selected-source");
        }
    }

    [Theory]
    [InlineData("changed-source")]
    [InlineData("deleted-source")]
    [InlineData("changed-review")]
    [InlineData("foreign-fund")]
    [InlineData("changed-digest")]
    public async Task ManifestOpenRevalidatesSelectedProof_AfterPacketLoad(string change)
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        await using var app = await fixture.CreateAppAsync();
        var client = app.GetTestClient();
        var packet = await client.GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute, Json);
        packet!.LedgerAmount!.Status.Should().Be(EvidenceStatusDto.Ready);
        var source = packet.LedgerAmount.Evidence.Single(item => item.EvidenceId == "selected-source");
        var route = source.Route!;
        if (change == "changed-source")
            await File.WriteAllTextAsync(fixture.LastSourcePath!, "changed source");
        if (change == "deleted-source")
            File.Delete(fixture.LastSourcePath!);
        if (change == "changed-review")
            await fixture.ReviewLastAgainAsync();
        if (change == "foreign-fund")
            route = route.Replace("fund-alpha", "fund-beta", StringComparison.Ordinal);
        if (change == "changed-digest")
            route = route.Replace(source.ContentHash!, new string('a', 64), StringComparison.Ordinal);

        var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ledger-amount-proof-stale");
    }

    [Fact]
    public async Task GuardedManifestRequiresCompleteUnambiguousQuery()
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        await using var app = await fixture.CreateAppAsync();
        var client = app.GetTestClient();
        var packet = await client.GetFromJsonAsync<EvidencePacketDto>(fixture.PacketRoute, Json);
        var route = packet!.LedgerAmount!.Evidence.Single(item => item.EvidenceId == "selected-source").Route!;
        var incomplete = route[..route.IndexOf("&expectedContentHash=", StringComparison.Ordinal)];

        (await client.GetAsync(incomplete)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(route + "&periodId=" + fixture.Scope.PeriodId)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeAccountingAttestation_RemainsSeparateFromSourceReadiness(bool sourceReady)
    {
        using var fixture = new Fixture();
        if (sourceReady)
            fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        fixture.Records[0] = AccountingPreparerAttestationTestData.Attach(fixture.Records[0], fixture.Scope);
        var native = fixture.Records[0].Entry.Metadata.PreparerAttestation!;

        var packet = await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope);

        var amount = packet!.LedgerAmount!;
        amount.Status.Should().Be(sourceReady ? EvidenceStatusDto.Ready : EvidenceStatusDto.ReviewRequired);
        var disclosure = amount.AccountingPreparerAttestations.Should().ContainSingle().Which;
        disclosure.Classification.Should().Be(LedgerAmountApprovalClassification.PreparerAttestation);
        disclosure.AttestationId.Should().Be(native.Receipt.AttestationId);
        disclosure.SourceScope.Should().Be(fixture.Scope);
        disclosure.JournalEntryIds.Should().Equal(fixture.Records[0].Entry.JournalEntryId);
        disclosure.Actor.Should().Be("preparer");
        disclosure.Disclosure.Should().Be(native.Receipt.Disclosure);
        disclosure.ValidationIssues.Should().BeEmpty();
        amount.OrdinaryRecordedApprovalSatisfied.Should().BeFalse();
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, true).Should().BeFalse();
        JsonSerializer.Serialize(packet, Json).Should().NotContain("private-retained-operands")
            .And.NotContain("entitlementSnapshotJson");
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("book")]
    [InlineData("period")]
    [InlineData("event")]
    [InlineData("actor")]
    [InlineData("amount")]
    [InlineData("policy")]
    [InlineData("fingerprint")]
    [InlineData("roles")]
    [InlineData("ordinary-approval")]
    [InlineData("empty-attestation-id")]
    public async Task InvalidNativeAccountingContext_IsVisibleUnknownWithoutForeignReceiptDetails(string condition)
    {
        using var fixture = new Fixture();
        fixture.SetReferences(await fixture.RetainAsync(fixture.SubjectId, "selected-source"));
        var record = AccountingPreparerAttestationTestData.Attach(fixture.Records[0], fixture.Scope);
        var binding = record.Entry.Metadata.PreparerAttestation!;
        var receipt = binding.Receipt;
        binding = condition switch
        {
            "tenant" => binding with { TenantId = "foreign-private-tenant" },
            "company" => binding with { CompanyId = "foreign-private-company" },
            "book" => binding with { LedgerBookId = Guid.NewGuid() },
            "period" => binding with { PeriodId = Guid.NewGuid() },
            "event" => binding with { EventId = Guid.NewGuid() },
            "actor" => binding with { Receipt = receipt with { AttestedBy = "foreign-private-actor" } },
            "amount" => binding with { Receipt = receipt with { GrossImpactUsd = 126m } },
            "policy" => binding with { Receipt = receipt with { PolicyVersion = "future-unknown-policy" } },
            "fingerprint" => binding with { DraftedCandidateFingerprint = new string('f', 64) },
            "roles" => binding with { Receipt = receipt with { AccountRoleBinding = receipt.AccountRoleBinding! with { DividendIncomeAccountName = "Other" } } },
            "empty-attestation-id" => binding with { Receipt = receipt with { AttestationId = Guid.Empty } },
            _ => binding
        };
        var tags = new Dictionary<string, string>(record.Entry.Metadata.Tags!);
        if (condition == "ordinary-approval")
            tags["approvalId"] = Guid.NewGuid().ToString("D");
        fixture.Records[0] = AccountingPreparerAttestationTestData.WithMetadata(record,
            record.Entry.Metadata with { PreparerAttestation = binding, Tags = tags });

        var amount = (await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope))!.LedgerAmount!;

        // Source proof retains its existing meaning; an invalid decision cannot upgrade it or ordinary approval.
        amount.Status.Should().Be(EvidenceStatusDto.Ready);
        var disclosure = amount.AccountingPreparerAttestations.Should().ContainSingle().Which;
        disclosure.Classification.Should().Be(LedgerAmountApprovalClassification.Unknown);
        disclosure.ValidationIssues.Should().NotBeEmpty();
        disclosure.AttestationId.Should().BeNull();
        disclosure.Actor.Should().BeNull();
        amount.OrdinaryRecordedApprovalSatisfied.Should().BeFalse();
        JsonSerializer.Serialize(amount, Json).Should().NotContain("foreign-private");
    }

    [Fact]
    public async Task TagOnlyPreparerClaim_CannotBecomeNativeAttestationOrOrdinaryApproval()
    {
        using var fixture = new Fixture();
        var record = fixture.Records[0];
        fixture.Records[0] = AccountingPreparerAttestationTestData.WithMetadata(record,
            record.Entry.Metadata with { Tags = new Dictionary<string, string> { ["decisionKind"] = "PreparerAttestation" } });

        var amount = (await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope))!.LedgerAmount!;

        amount.AccountingPreparerAttestations.Should().ContainSingle().Which.Classification
            .Should().Be(LedgerAmountApprovalClassification.Unknown);
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, true).Should().BeFalse();
    }

    [Fact]
    public async Task LegacyAmount_DoesNotInventApprovalOrChangeSerializedShape()
    {
        using var fixture = new Fixture();
        var amount = (await fixture.Service.GetPacketAsync(fixture.SubjectId, fixture.Scope))!.LedgerAmount!;

        amount.AccountingPreparerAttestations.Should().BeNull();
        amount.OrdinaryRecordedApprovalSatisfied.Should().BeNull();
        JsonSerializer.Serialize(amount, Json).Should().NotContain("accountingPreparerAttestations")
            .And.NotContain("ordinaryRecordedApprovalSatisfied");
        LedgerAmountApprovalClassification.MayCountAsOrdinaryApproval(amount, false).Should().BeFalse();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ledger-amount-proof-" + Guid.NewGuid().ToString("N"));
        private readonly Guid _journalId = Guid.NewGuid();
        private readonly Guid _debitId = Guid.NewGuid();
        private readonly Guid _creditId = Guid.NewGuid();
        private readonly Guid _aggregateId = Guid.NewGuid();
        private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore>();
        private readonly ILedgerBookService _books = Substitute.For<ILedgerBookService>();
        private readonly IFundProfileTenancyRegistry _tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        public LedgerAmountScopeDto Scope { get; } = new("tenant-alpha", "company-alpha", "fund-alpha", Guid.NewGuid(), Guid.NewGuid());
        public List<LedgerJournalEntryRecord> Records { get; } = [];
        public string SubjectId => $"{_journalId:D}:{_debitId:D}:debit";
        public string CreditSubjectId => $"{_journalId:D}:{_creditId:D}:credit";
        public string PacketRoute => $"/api/workstation/evidence/subjects/ledger-amount/{SubjectId}/packet?fundProfileId={Scope.FundProfileId}&ledgerBookId={Scope.LedgerBookId:D}&periodId={Scope.PeriodId:D}";
        public AmountPassportIdentityDto PassportIdentity => new("ledger-amount", SubjectId,
            new(Scope.TenantId, Scope.CompanyId, "Primary", Scope.FundProfileId, Scope.LedgerBookId, Scope.PeriodId),
            Records[0].Entry.Timestamp.ToUniversalTime().ToString("O"), "1");
        public FileEvidenceArtifactStore Artifacts { get; }
        public PostedLedgerAmountProvenanceService Service { get; }
        public string? LastManifestPath { get; private set; }
        public string? LastSourcePath { get; private set; }
        private string? _lastVaultId;
        private string? _lastDocumentId;

        public Fixture()
        {
            Directory.CreateDirectory(_root);
            Artifacts = new FileEvidenceArtifactStore(_root, NullLogger<FileEvidenceArtifactStore>.Instance);
            var now = DateTimeOffset.UtcNow;
            _tenancy.ResolveAsync(Scope.FundProfileId, Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership(Scope.FundProfileId, Scope.TenantId, Scope.CompanyId));
            _books.GetBookAsync(Scope.LedgerBookId, Arg.Any<CancellationToken>())
                .Returns(new LedgerBookDto(Scope.LedgerBookId, Scope.FundProfileId, _aggregateId,
                    FundStructureNodeKindDto.Fund, "Same fund name", "USD", now, now));
            _journals.GetPeriodAsync(Scope.PeriodId, Arg.Any<CancellationToken>())
                .Returns(new LedgerAccountingPeriod(Scope.PeriodId, Scope.LedgerBookId, 2026, 10, "October",
                    new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), "Open", now, null, 1));
            _journals.QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query =>
                    query.LedgerBookId == Scope.LedgerBookId && query.PeriodId == Scope.PeriodId), Arg.Any<CancellationToken>())
                .Returns(_ => Records);
            _journals.QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query =>
                    query.LedgerBookId == Scope.LedgerBookId && query.SourceJournalEntryId == _journalId), Arg.Any<CancellationToken>())
                .Returns([]);
            Service = new PostedLedgerAmountProvenanceService(_journals, _books, _tenancy, Artifacts);
            SetReferences();
        }

        public async Task<JournalEvidenceReference> RetainAsync(string subjectId, string evidenceId,
            LedgerAmountScopeDto? scope = null, DateTimeOffset? expiresAt = null)
        {
            scope ??= Scope;
            var retainedId = PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(subjectId, scope);
            var intake = await Artifacts.WriteIntakeArtifactAsync(new EvidenceVaultIntakeRequestDto(
                "ledger-amount", retainedId, "upload", evidenceId + ".txt",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(evidenceId)), "text/plain", "bank",
                Lifecycle: new EvidenceLifecycleMetadataDto(null, false, expiresAt, []))
            {
                TenantId = scope.TenantId,
                Scope = scope.CompanyId,
                Actor = "preparer"
            });
            var review = await Artifacts.ReviewDocumentAsync(intake.VaultIdentity.VaultId, intake.Document!.DocumentId,
                scope.TenantId, scope.CompanyId, new EvidenceVaultDocumentReviewRequestDto(
                    EvidenceDocumentReviewStatusDto.Accepted, "reviewer", ExtractionStatus: EvidenceExtractionStatusDto.Accepted)
                {
                    ConfirmedFields = [new EvidenceDocumentConfirmedFieldDto("amount", "125", "reviewer", DateTimeOffset.UtcNow)]
                });
            review.Should().NotBeNull();
            var identity = await Artifacts.TryGetVaultIdentityAsync(intake.VaultIdentity.VaultId, scope.TenantId, scope.CompanyId);
            LastManifestPath = Path.Combine(_root, identity!.ManifestPath);
            LastSourcePath = Path.Combine(_root, identity.Artifacts[0].RelativePath);
            _lastVaultId = identity.VaultId;
            _lastDocumentId = intake.Document.DocumentId;
            return new JournalEvidenceReference(evidenceId, "vault:" + identity.VaultId, "source-document", "bank",
                identity.RetainedAt, "preparer", retainedId, identity.ContentHashSha256, evidenceId,
                ReviewStatus: "Accepted", ReviewedBy: "reviewer", ReviewedAtUtc: review!.AuditEvent.RecordedAt,
                SubjectType: "ledger-amount");
        }

        public Task<EvidenceVaultDocumentReviewResponseDto?> ReviewLastAgainAsync()
            => Artifacts.ReviewDocumentAsync(_lastVaultId!, _lastDocumentId!, Scope.TenantId, Scope.CompanyId,
                new EvidenceVaultDocumentReviewRequestDto(EvidenceDocumentReviewStatusDto.NeedsReview, "other-reviewer"));

        public void SetReferences(params JournalEvidenceReference[] references)
        {
            var now = DateTimeOffset.UtcNow;
            var account = new LedgerAccount("Cash", LedgerAccountType.Asset, "XYZ");
            var entry = new JournalEntry(_journalId, now, "Same name and symbol",
                [new LedgerEntry(_debitId, _journalId, now, account, 125m, 0m, "Same name and symbol"),
                 new LedgerEntry(_creditId, _journalId, now, account, 0m, 125m, "Same name and symbol")],
                new JournalEntryMetadata(EvidenceReferences: references));
            Records.Clear();
            Records.Add(new LedgerJournalEntryRecord(entry, _aggregateId, Scope.PeriodId, null, null, 1, now));
        }

        public async Task<WebApplication> CreateAppAsync(UserPermission? permissions = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(_journals);
            builder.Services.AddSingleton(_books);
            builder.Services.AddSingleton(_tenancy);
            builder.Services.AddSingleton<IEvidenceArtifactStore>(Artifacts);
            builder.Services.AddSingleton<IEvidenceContributor>(new UnrelatedContributor());
            builder.Services.AddEvidenceWorkflowFabric();
            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                context.Items[LoginSessionMiddleware.CurrentUserKey] = "controller";
                context.Items[LoginSessionMiddleware.CurrentUserRoleKey] = UserRole.Controller;
                if (permissions.HasValue)
                    context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions.Value;
                context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Scope.TenantId;
                context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Scope.CompanyId;
                await next();
            });
            app.MapEvidenceEndpoints(Json);
            await app.StartAsync();
            return app;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class UnrelatedContributor : IEvidenceContributor
    {
        public string ContributorId => "unrelated-cases";
        public bool Supports(EvidenceSubjectDto subject) => true;
        public Task<EvidenceContribution> ContributeAsync(EvidenceContributionContext context)
            => Task.FromResult(new EvidenceContribution(
                [new EvidenceNodeDto("unrelated-case", context.Subject, "reconciliation-case", EvidenceStatusDto.Ready,
                    new EvidenceFreshnessDto(null, false, null), "casework", "Unrelated case", [], [])], [], [], [], []));
    }
}

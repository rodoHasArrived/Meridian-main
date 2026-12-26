using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// The real canonical amend seam (<see cref="SecurityMasterService"/>) over a mocked projection store,
/// so an approved field-edit merge runs the Write-mode mapping a deployed node runs. With no events and
/// no snapshot the rebuilder falls back to the stored projection; appended events and upserted
/// projections are recorded.
/// </summary>
internal sealed class CanonicalAmendHarness
{
    public CanonicalAmendHarness(
        ISecurityMasterStore projectionStore,
        ISecurityAssetProfileCatalog? assetProfileCatalog = null,
        IGovernedTermAmendmentPolicy? governedTermAmendmentPolicy = null,
        ISecurityMasterRevisionStore? revisionStore = null,
        ISecurityMasterGovernanceRequirements? governanceRequirements = null)
    {
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => Retained.ToArray());
        eventStore.AppendAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<IReadOnlyList<SecurityMasterEventEnvelope>>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var events = callInfo.ArgAt<IReadOnlyList<SecurityMasterEventEnvelope>>(2); Appended.AddRange(events); });
        projectionStore.UpsertProjectionAsync(Arg.Any<SecurityProjectionRecord>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var projection = callInfo.ArgAt<SecurityProjectionRecord>(0); Upserted.Add(projection); });

        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        Service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            projectionStore,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            new SecurityMasterOptions
            {
                SnapshotIntervalVersions = 50
            },
            NullLogger<SecurityMasterService>.Instance,
            assetProfileCatalog: assetProfileCatalog,
            governedTermAmendmentPolicy: governedTermAmendmentPolicy,
            revisionStore: revisionStore,
            governanceRequirements: governanceRequirements);
    }

    public SecurityMasterService Service { get; }

    public List<SecurityMasterEventEnvelope> Retained { get; } = [];

    public List<SecurityMasterEventEnvelope> Appended { get; } = [];

    public List<SecurityProjectionRecord> Upserted { get; } = [];
}

/// <summary>
/// Forwards to the real canonical amend seam and records what it throws. A publish fan-out logs a
/// handler's exception and surfaces only the handler's name, so this is how a publish-level test sees
/// WHY the merge's amendment was refused.
/// </summary>
internal sealed class RecordingAmender(IGovernedPublicationAmender inner) : IGovernedPublicationAmender
{
    public List<Exception> Failures { get; } = [];

    public async Task<SecurityDetailDto> AmendApprovedRevisionAsync(AmendSecurityTermsRequest request, CancellationToken ct = default)
    {
        try
        {
            return await inner.AmendApprovedRevisionAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Failures.Add(ex);
            throw;
        }
    }

    public Task<SecurityDetailDto> CreateApprovedRevisionAsync(CreateSecurityRequest request, CancellationToken ct = default)
        => inner.CreateApprovedRevisionAsync(request, ct);
}

/// <summary>
/// Stored terms and refusal texts shared by the workbench and merge tests of the readable-before-
/// writable expansion. The reasons are spelled out here rather than built by the code under test.
/// </summary>
internal static class AheadOfWriteFixtures
{
    public const string LegsPath = "assetSpecificTerms.legs";

    // A two-leg fixed/float swap as the version-1 writer persists it.
    public const string SwapAtWriteVersion =
        """{"effectiveDate":"2026-01-15","legs":[{"currency":"USD","currentIndexRate":null,"dayCount":"30/360","direction":"Pay","exchangesPrincipal":false,"fixedRate":4.25,"index":null,"legId":"fixed","legType":"Fixed","notional":10000000,"notionalSchedule":[],"paymentFrequency":"SemiAnnual","resetSchedule":[],"spreadBps":null},{"currency":"USD","currentIndexRate":null,"dayCount":"ACT/360","direction":"Receive","exchangesPrincipal":false,"fixedRate":null,"index":"SOFR","legId":"float","legType":"Floating","notional":10000000,"notionalSchedule":[],"paymentFrequency":"Quarterly","resetSchedule":[],"spreadBps":15}],"maturityDate":"2031-01-15","schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":1}""";

    // A plain fixed-rate bond as the version-1 writer persists it.
    public const string BondAtWriteVersion =
        """{"callDate":null,"capRate":null,"couponRate":4.25,"couponType":"Fixed","dayCount":"30/360","floatingIndex":null,"floorRate":null,"inflationBaseIndexValue":null,"inflationIndex":null,"inflationIndexRatio":null,"isCallable":false,"issueDate":"2024-01-01","issuerName":"ACME Corp","legalFinalMaturity":null,"mandatoryPutDate":null,"maturity":"2030-01-01","par":1000,"paymentFrequency":"SemiAnnual","preRefundDate":null,"principalSchedule":[],"schemaVersion":1,"termsFormat":"flat","assetClassTermsVersion":1,"seniority":"Senior","spreadBps":null,"stepSchedule":[],"subclass":"Corporate"}""";

    public const string PopulatedLegBlock =
        """{"businessDayConvention":"ModifiedFollowing","paymentCalendars":["USNY"],"paymentLagBusinessDays":2}""";

    // The frozen canonical block a version-2 writer emits: all twelve members, alphabetical.
    public const string PopulatedBondBlock =
        """{"accrualAdjusted":true,"businessDayConvention":"ModifiedFollowing","couponCashBasis":null,"couponRateUnit":null,"direction":"Backward","endOfMonthRule":false,"firstRegularDate":"2024-07-01","lastRegularDate":null,"paymentCalendars":["USNY","GBLO"],"paymentLagBusinessDays":2,"rollConvention":"EndOfMonth","stubPolicy":"Short"}""";

    public const string BondWriteVersionReason =
        "assetClassTermsVersion '2' for asset class 'Bond' is readable but not writable on this node: it reads versions " +
        "1 through 3 and writes version 1. Submit the terms at version 1, or apply the change from a node that writes version 2.";

    public const string BondStampThreeWriteVersionReason =
        "assetClassTermsVersion '3' for asset class 'Bond' is readable but not writable on this node: it reads versions " +
        "1 through 3 and writes version 1. Submit the terms at version 1, or apply the change from a node that writes version 3.";

    public const string StructuredCreditWriteVersionReason =
        "assetClassTermsVersion '3' for asset class 'StructuredCredit' is readable but not writable on this node: it reads " +
        "versions 1 through 4 and writes version 2. Submit the terms at version 2, or apply the change from a node that writes version 3.";

    public const string CertificateOfDepositStampThreeWriteVersionReason =
        "assetClassTermsVersion '3' for asset class 'CertificateOfDeposit' is readable but not writable on this node: it " +
        "reads versions 1 through 3 and writes version 1. Submit the terms at version 1, or apply the change from a node that writes version 3.";

    public const string StructuredCreditStampFourWriteVersionReason =
        "assetClassTermsVersion '4' for asset class 'StructuredCredit' is readable but not writable on this node: it reads " +
        "versions 1 through 4 and writes version 2. Submit the terms at version 2, or apply the change from a node that writes version 4.";

    // Declared call and put schedules for a row stamped 3 by hand: no node writes version 3 yet, and
    // the entries are sparse ADR-025 entry shapes rather than the canonical written form, which
    // carries every member. Two fixed calls at a percent of par and one holder put, all before the
    // bond's 2030 maturity.
    public const string PopulatedCallSchedule =
        """[{"callDate":"2027-01-01","callPrice":102,"priceBasis":"PercentOfPar","priceType":"Fixed"},{"callDate":"2028-01-01","callPrice":100,"priceBasis":"PercentOfPar","priceType":"Fixed"}]""";

    public const string PopulatedPutSchedule =
        """[{"putDate":"2028-07-01","putPrice":100,"priceBasis":"PercentOfPar"}]""";

    // A populated callSchedule on a row stamped below its version: no writer emits it, so only a
    // hand-edited or imported row carries it.
    public const string StrayCallSchedule = """[{"callDate":"2028-01-01","callPrice":101}]""";

    public static string NotYetWritableReason(string assetClass, string path, int sinceVersion, int writes)
        => assetClass == "Swap"
            ? $"'{path}' is readable but authoring is not enabled on this node; a rate-unit declaration does not activate calculation-only terms."
            : $"'{path}' is an asset-class terms version {sinceVersion} term of '{assetClass}'. This node reads it but writes " +
           $"assetClassTermsVersion {writes}, so a create, amend, import or field edit cannot set it yet. Leave it absent, " +
           "null or empty (ADR-024).";

    /// <summary>
    /// The version-1 bond stamped <paramref name="stamp"/> (or unstamped when null), carrying the
    /// populated block when <paramref name="withBlock"/> is set, and the given raw
    /// <c>callSchedule</c> and <c>putSchedule</c> arrays when they are not null.
    /// </summary>
    public static JsonElement BondTerms(int? stamp, bool withBlock, string? callSchedule = null, string? putSchedule = null)
    {
        var terms = JsonNode.Parse(BondAtWriteVersion)!.AsObject();
        if (stamp is int version)
        {
            terms[SecurityTermsEnvelope.AssetClassTermsVersionKey] = version;
        }
        else
        {
            terms.Remove(SecurityTermsEnvelope.AssetClassTermsVersionKey);
        }

        if (withBlock)
        {
            terms["scheduleConventions"] = JsonNode.Parse(PopulatedBondBlock);
        }

        if (callSchedule is not null)
        {
            terms["callSchedule"] = JsonNode.Parse(callSchedule);
        }

        if (putSchedule is not null)
        {
            terms["putSchedule"] = JsonNode.Parse(putSchedule);
        }

        return Parse(terms.ToJsonString());
    }

    /// <summary>The stored swap's legs, with leg 1's spread changed and <paramref name="block"/> set on one leg.</summary>
    public static string SwapLegsWith(int legIndex, string block)
    {
        var legs = JsonNode.Parse(SwapAtWriteVersion)!["legs"]!.AsArray();
        legs[1]!["spreadBps"] = 20;
        legs[legIndex]!["scheduleConventions"] = JsonNode.Parse(block);
        return legs.ToJsonString();
    }

    public static string StrayContainerReason(string key, int since)
        => $"Invalid declared schedule terms: Retained undeclared '{key}' cannot be promoted by an unrelated amendment; explicitly clear it or submit a fully validated replacement stamped at version {since} or later.";

    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

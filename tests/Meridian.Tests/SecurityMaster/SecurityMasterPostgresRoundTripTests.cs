using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityMasterPostgresRoundTripTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterPostgresRoundTripTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task CreateAmendDeactivate_RoundTripsAgainstPostgres()
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            rebuilder,
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance);
        var securityId = Guid.NewGuid();

        var created = await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = "Acme Common",
                currency = "USD",
                countryOfRisk = "US",
                issuerName = "Acme Corp",
                exchange = "XNYS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(new
            {
                shareClass = "Common"
            }),
            new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.UtcNow.AddDays(-1), null, null),
                new SecurityIdentifierDto(SecurityIdentifierKind.Isin, "US0000000001", false, DateTimeOffset.UtcNow.AddDays(-1), null, null)
            },
            DateTimeOffset.UtcNow.AddMinutes(-2),
            "test",
            "codex",
            null,
            "initial create"));

        created.Version.Should().Be(1);
        created.Status.Should().Be(SecurityStatusDto.Active);

        var amended = await service.AmendTermsAsync(new AmendSecurityTermsRequest(
            securityId,
            1,
            JsonSerializer.SerializeToElement(new
            {
                displayName = "Acme Common Updated",
                currency = "USD",
                countryOfRisk = "US",
                issuerName = "Acme Corp",
                exchange = "XNAS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            null,
            Array.Empty<SecurityIdentifierDto>(),
            Array.Empty<SecurityIdentifierDto>(),
            DateTimeOffset.UtcNow.AddMinutes(-1),
            "test",
            "codex",
            null,
            "rename"));

        amended.Version.Should().Be(2);
        amended.DisplayName.Should().Be("Acme Common Updated");

        var future = new DeactivateSecurityRequest(
            securityId,
            2,
            DateTimeOffset.UtcNow.AddMinutes(2),
            "test",
            "codex",
            null,
            "deactivate");
        var premature = () => service.DeactivateAsync(future);
        await premature.Should().ThrowAsync<SecurityMasterWriteRefusedException>().WithMessage("*Future*");
        (await store.GetDetailAsync(securityId))!.Status.Should().Be(SecurityStatusDto.Active);
        await service.DeactivateAsync(future with { EffectiveTo = DateTimeOffset.UtcNow });

        var detail = await store.GetDetailAsync(securityId);
        detail.Should().NotBeNull();
        detail!.Status.Should().Be(SecurityStatusDto.Inactive);
        detail.Version.Should().Be(3);

        var history = await eventStore.LoadAsync(securityId);
        history.Select(evt => evt.EventType).Should().ContainInOrder("SecurityCreated", "TermsAmended", "SecurityDeactivated");

        var resolved = await store.GetByIdentifierAsync(
            SecurityIdentifierKind.Ticker,
            "ACME",
            null,
            DateTimeOffset.UtcNow,
            includeInactive: true);

        resolved.Should().NotBeNull();
        resolved!.SecurityId.Should().Be(securityId);
    }

    [SecurityMasterDatabaseFact]
    public async Task GetByIdentifierAsync_ResolvesNormalizedIdentifierAndProviderValues()
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            rebuilder,
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance);
        var securityId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);

        await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = "Apple Inc.",
                currency = "USD",
                countryOfRisk = "US",
                issuerName = "Apple Inc.",
                exchange = "XNAS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(new
            {
                shareClass = "Common"
            }),
            new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Isin, "us-0378331005", true, effectiveFrom, null, "xnas")
            },
            effectiveFrom,
            "test",
            "codex",
            null,
            "create with raw vendor identifier"));

        await store.UpsertAliasAsync(new SecurityAliasDto(
            Guid.NewGuid(),
            securityId,
            SecurityIdentifierKind.Ric.ToString(),
            " aapl.o ",
            "refinitiv",
            SecurityAliasScope.Collector,
            "vendor alias",
            "codex",
            DateTimeOffset.UtcNow,
            effectiveFrom,
            null,
            true));

        var resolvedByIdentifier = await store.GetByIdentifierAsync(
            SecurityIdentifierKind.Isin,
            "US0378331005",
            "XNAS",
            DateTimeOffset.UtcNow,
            includeInactive: false);
        var resolvedByAlias = await store.GetByIdentifierAsync(
            SecurityIdentifierKind.Ric,
            "AAPL.O",
            "REFINITIV",
            DateTimeOffset.UtcNow,
            includeInactive: false);
        var resolvedWithoutProvider = await store.GetByIdentifierAsync(
            SecurityIdentifierKind.Isin,
            "US0378331005",
            null,
            DateTimeOffset.UtcNow,
            includeInactive: false);
        var resolvedWithWrongProvider = await store.GetByIdentifierAsync(
            SecurityIdentifierKind.Isin,
            "US0378331005",
            "BLOOMBERG",
            DateTimeOffset.UtcNow,
            includeInactive: false);

        resolvedByIdentifier.Should().NotBeNull();
        resolvedByIdentifier!.SecurityId.Should().Be(securityId);
        resolvedByIdentifier.Identifiers.Should().ContainSingle(identifier =>
            identifier.NormalizedValue == "US0378331005" &&
            identifier.NormalizedProvider == "XNAS");

        resolvedByAlias.Should().NotBeNull();
        resolvedByAlias!.SecurityId.Should().Be(securityId);

        resolvedWithoutProvider.Should().BeNull();
        resolvedWithWrongProvider.Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task EquityProjection_CustomClassification_ShouldPreserveRawOtherLabel()
    {
        var securityId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        await store.UpsertProjectionAsync(new SecurityProjectionRecord(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: "Acme Tracking Stock",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "ACMTS",
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                currency = "USD",
                exchange = "XNAS",
                countryOfRisk = "US",
                issuerName = "Acme Corp"
            }),
            AssetSpecificTerms: SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new
            {
                schemaVersion = 1,
                shareClass = "Class T",
                classification = "Other",
                otherClassification = "TrackingStock"
            })),
            Provenance: JsonSerializer.SerializeToElement(new { sourceSystem = "test" }),
            Version: 1,
            EffectiveFrom: effectiveFrom,
            EffectiveTo: null,
            Identifiers:
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.Ticker,
                    "ACMTS",
                    true,
                    effectiveFrom)
            ],
            Aliases: []));

        var equityStore = new PostgresEquityReferenceProjectionStore(_fixture.Options);
        var projected = await equityStore.GetEquityAsync(securityId);

        projected.Should().NotBeNull();
        projected!.Classification.Should().Be("TrackingStock");
    }

    [SecurityMasterDatabaseFact]
    public async Task UpsertProjection_PersistsTheDeclaredTermsFormatColumn_AndTheDatabaseRefusesAnUntaggedPayload()
    {
        // Migration 042 promotes the payload family to `terms_format`; a tagged payload stores its
        // declared family. Migration 068 backfilled the tag on every stored row and added
        // ck_securities_terms_format_declared, so a payload that does not declare its family is
        // refused instead of being classified by shape. Since ADR-024 amendment 2026-11-13 step 5 the
        // store refuses it first, naming the security, and the constraint stays the backstop for any
        // write that bypasses the store. The store still never adds the tag itself: writers own stamping.
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var tagged = Guid.NewGuid();
        var untagged = Guid.NewGuid();
        await store.UpsertProjectionAsync(TermsFormatProjection(tagged, "TFT", JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            [SecurityTermsEnvelope.FormatKey] = SecurityTermsFormats.Flat,
            [SecurityTermsEnvelope.AssetClassTermsVersionKey] = SecurityAssetClassCatalog.GetOrDefault("Equity").TermsVersion,
            ["classification"] = "Common"
        })));
        var upsertUntagged = () => store.UpsertProjectionAsync(TermsFormatProjection(untagged, "TFU", JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1,
            classification = "Common"
        })));

        (await ReadTermsFormatAsync(tagged)).Should().Be(SecurityTermsFormats.Flat);
        (await upsertUntagged.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{untagged}'*cannot be stored*declare no termsFormat*"))
            .WithInnerException<SecurityTermsFormatUndeclaredException>();
        (await store.GetProjectionAsync(untagged)).Should().BeNull("the refused write leaves no row behind");

        // A write that bypasses the store meets the constraint.
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var strip = connection.CreateCommand();
        strip.CommandText = $"update {_fixture.Options.Schema}.securities set asset_specific_terms = asset_specific_terms - 'termsFormat' where security_id = @security_id;";
        strip.Parameters.AddWithValue("security_id", tagged);
        var bypass = () => strip.ExecuteNonQueryAsync();
        (await bypass.Should().ThrowAsync<PostgresException>().WithMessage("*ck_securities_terms_format_declared*"))
            .Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [SecurityMasterDatabaseFact]
    public async Task UpsertProjection_OfAnOlderTermsVersion_StoresTheBlobAndItsColumnsUnchanged_AndProjectsItAtTheCurrentVersion()
    {
        // ADR-024 decision 3: a StructuredCredit row stamped version 1 is read through the class's
        // identity step. The store derives schema_version and terms_format from the stored blob and
        // never rewrites it; the relational projection decodes it like a version-2 row.
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var v1 = SecurityAssetClassTermsUpgraderTests.Json(SecurityAssetClassTermsUpgraderTests.V1Text);
        await store.UpsertProjectionAsync(SecurityAssetTermsSchemaRoundTripTests.LegacyProjection("StructuredCredit", v1) with
        {
            SecurityId = securityId,
            PrimaryIdentifierValue = $"TV1-{securityId:N}",
            Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"TV1-{securityId:N}", true, DateTimeOffset.UtcNow.AddDays(-1))]
        });

        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"select schema_version, terms_format from {_fixture.Options.Schema}.securities where security_id = @security_id;";
            command.Parameters.AddWithValue("security_id", securityId);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue();
            reader.GetInt32(0).Should().Be(1);
            reader.GetString(1).Should().Be(SecurityTermsFormats.Flat);
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"select tranche, original_face from {_fixture.Options.Schema}.structured_credit_projection where security_id = @security_id;";
            command.Parameters.AddWithValue("security_id", securityId);
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("the version-1 row projects through the identity step");
            reader.GetString(0).Should().Be("A-1");
            reader.GetDecimal(1).Should().Be(10000000m);
        }

        var stored = await store.GetProjectionAsync(securityId);
        stored!.AssetSpecificTerms.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32()
            .Should().Be(1, "the store never restamps a stored payload");
        JsonElement.DeepEquals(stored.AssetSpecificTerms, v1).Should().BeTrue();
    }

    private static SecurityProjectionRecord TermsFormatProjection(Guid securityId, string ticker, JsonElement assetSpecificTerms)
    {
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        return new SecurityProjectionRecord(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: $"Terms format {ticker}",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: ticker,
            CommonTerms: JsonSerializer.SerializeToElement(new { currency = "USD", exchange = "XNAS" }),
            AssetSpecificTerms: assetSpecificTerms,
            Provenance: JsonSerializer.SerializeToElement(new { sourceSystem = "test" }),
            Version: 1,
            EffectiveFrom: effectiveFrom,
            EffectiveTo: null,
            Identifiers: [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, effectiveFrom)],
            Aliases: []);
    }

    private async Task<string?> ReadTermsFormatAsync(Guid securityId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"select terms_format from {_fixture.Options.Schema}.securities where security_id = @security_id;";
        command.Parameters.AddWithValue("security_id", securityId);
        return await command.ExecuteScalarAsync() as string;
    }

    [SecurityMasterDatabaseFact]
    public async Task AppendCorporateActionAsync_PersistsEconomicFingerprintAgainstPostgres()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var action = Dividend(securityId, Guid.NewGuid());
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);

        await eventStore.AppendCorporateActionAsync(action);

        var fingerprint = await ReadFingerprintAsync(action.CorpActId);
        fingerprint.Should().Be(CorporateActionEconomicFingerprint.Compute(action));
    }

    [SecurityMasterDatabaseFact]
    public async Task AppendCorporateActionAsync_MatchingLegacyNullFingerprint_ReusesAndBackfillsCanonicalAction()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var legacyAction = Dividend(securityId, Guid.NewGuid());
        var duplicateAction = legacyAction with { CorpActId = Guid.NewGuid() };
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        await eventStore.AppendCorporateActionAsync(legacyAction);
        await MakeFingerprintLegacyNullAsync(legacyAction.CorpActId);

        await eventStore.AppendCorporateActionAsync(duplicateAction);

        (await CountCorporateActionsAsync(securityId)).Should().Be(1);
        (await ReadFingerprintAsync(legacyAction.CorpActId))
            .Should().Be(CorporateActionEconomicFingerprint.Compute(duplicateAction));
    }

    [SecurityMasterDatabaseFact]
    public async Task AppendCorporateActionAsync_AmbiguousLegacyNullFingerprints_FailsClosed()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var firstLegacyAction = Dividend(securityId, Guid.NewGuid());
        var secondLegacyAction = firstLegacyAction with { CorpActId = Guid.NewGuid() };
        var candidate = firstLegacyAction with { CorpActId = Guid.NewGuid() };
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        await eventStore.AppendCorporateActionAsync(firstLegacyAction);
        await CreateLegacyNullFingerprintPairAsync(
            firstLegacyAction.CorpActId,
            secondLegacyAction.CorpActId);

        var act = () => eventStore.AppendCorporateActionAsync(candidate);

        var exception = await act.Should().ThrowAsync<CorporateActionSourceConflictException>();
        exception.Which.Code.Should().Be(CorporateActionProblemCodes.SourceConflict);
        exception.Which.Message.Should().Contain("legacy duplicates");
        (await CountCorporateActionsAsync(securityId)).Should().Be(2);
        (await CountNullFingerprintsAsync(securityId)).Should().Be(2);
    }

    [SecurityMasterDatabaseFact]
    public async Task AppendCorporateActionAsync_ConcurrentEconomicDuplicates_ConvergeOnOneCanonicalAction()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var firstAction = Dividend(securityId, Guid.NewGuid());
        var secondAction = firstAction with { CorpActId = Guid.NewGuid() };
        var firstStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var secondStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);

        await Task.WhenAll(
            firstStore.AppendCorporateActionAsync(firstAction),
            secondStore.AppendCorporateActionAsync(secondAction));

        (await CountCorporateActionsAsync(securityId)).Should().Be(1);
        var stored = await firstStore.LoadCorporateActionsAsync(securityId);
        var canonical = stored.Should().ContainSingle().Subject;
        new[] { firstAction.CorpActId, secondAction.CorpActId }
            .Should().Contain(canonical.CorpActId);

        // The ordinary load keeps the established representation; record time is attached only
        // for record-time cut-off revision queries.
        canonical.RecordedAtUtc.Should().BeNull();
        JsonSerializer.Serialize(canonical).Should().NotContain(nameof(CorporateActionDto.RecordedAtUtc));
        var revision = (await firstStore.LoadCorporateActionRevisionsAsync(securityId)).Should().ContainSingle().Subject;
        revision.RecordedAtUtc.Should().NotBeNull();
        revision.RecordedAtUtc!.Value.Offset.Should().Be(TimeSpan.Zero);
        JsonSerializer.Serialize(revision with { RecordedAtUtc = null }).Should().Be(JsonSerializer.Serialize(canonical));
        (await ReadFingerprintAsync(canonical.CorpActId))
            .Should().Be(CorporateActionEconomicFingerprint.Compute(firstAction));
    }

    [SecurityMasterDatabaseFact]
    public async Task AppendCorporateActionAsync_SuccessorOfCancelledParent_FailsClosed()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var parent = Dividend(securityId, Guid.NewGuid()) with
        {
            LifecycleState = CorporateActionLifecycleStates.Cancelled,
        };
        var successor = parent with
        {
            CorpActId = Guid.NewGuid(),
            SupersedesCorpActId = parent.CorpActId,
        };
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        await eventStore.AppendCorporateActionAsync(parent);

        var act = () => eventStore.AppendCorporateActionAsync(successor);

        var exception = await act.Should().ThrowAsync<CorporateActionStateConflictException>();
        exception.Which.Code.Should().Be(CorporateActionProblemCodes.StateConflict);
        exception.Which.Message.Should().Contain("terminal");
        (await CountCorporateActionsAsync(securityId)).Should().Be(1);
    }

    [SecurityMasterDatabaseFact]
    public async Task AcceptSourceProposalAsync_CorrectionOfCancelledCanonicalParent_FailsClosed()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var parentAction = Dividend(securityId, Guid.NewGuid()) with
        {
            LifecycleState = CorporateActionLifecycleStates.Cancelled,
        };
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        await eventStore.AppendCorporateActionAsync(parentAction);

        var operations = new PostgresCorporateActionOperationsStore(_fixture.Options);
        var rootProposal = Proposal(parentAction) with
        {
            State = CorporateActionSourceProposalStates.Accepted,
            AcceptedCorporateActionId = parentAction.CorpActId,
            DecisionBy = "test-operator",
            DecisionAtUtc = DateTimeOffset.UtcNow,
        };
        await operations.RecordSourceProposalAsync(rootProposal);
        var correctionAction = parentAction with
        {
            CorpActId = Guid.NewGuid(),
            SupersedesCorpActId = parentAction.CorpActId,
        };
        var correctionProposal = Proposal(correctionAction) with
        {
            ProviderIdentity = rootProposal.ProviderIdentity with
            {
                SourceEventVersion = "v2",
                ObservedAtUtc = rootProposal.ProviderIdentity.ObservedAtUtc.AddMinutes(1),
            },
            SupersedesProposalId = rootProposal.ProposalId,
        };
        correctionProposal = await operations.RecordSourceProposalAsync(correctionProposal);

        var act = () => operations.AcceptSourceProposalAsync(
            AcceptRequest(correctionProposal),
            corporateActionId: Guid.NewGuid(),
            caseId: Guid.NewGuid(),
            transitionId: Guid.NewGuid(),
            restatement: null,
            requestFingerprint: new string('d', 64));

        var exception = await act.Should().ThrowAsync<CorporateActionStateConflictException>();
        exception.Which.Code.Should().Be(CorporateActionProblemCodes.StateConflict);
        exception.Which.Message.Should().Contain("terminal");
        (await CountCorporateActionsAsync(securityId)).Should().Be(1);
        var unchangedProposal = await operations.GetSourceProposalAsync(correctionProposal.ProposalId);
        unchangedProposal.Should().NotBeNull();
        unchangedProposal!.State.Should().Be(CorporateActionSourceProposalStates.Observed);
        unchangedProposal.AcceptedCorporateActionId.Should().BeNull();
    }

    [SecurityMasterDatabaseFact]
    public async Task AcceptSourceProposalAsync_OneMatchingLegacyNullFingerprint_ReusesAndBackfillsCanonicalAction()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var legacyAction = Dividend(securityId, Guid.NewGuid());
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        await eventStore.AppendCorporateActionAsync(legacyAction);
        await MakeFingerprintLegacyNullAsync(legacyAction.CorpActId);

        var proposedAction = legacyAction with { CorpActId = Guid.NewGuid() };
        var proposal = Proposal(proposedAction);
        var operations = new PostgresCorporateActionOperationsStore(_fixture.Options);
        await operations.RecordSourceProposalAsync(proposal);

        var result = await operations.AcceptSourceProposalAsync(
            AcceptRequest(proposal),
            corporateActionId: Guid.NewGuid(),
            caseId: Guid.NewGuid(),
            transitionId: Guid.NewGuid(),
            restatement: null,
            requestFingerprint: new string('b', 64));

        result.CorporateAction.CorpActId.Should().Be(legacyAction.CorpActId);
        result.Proposal.AcceptedCorporateActionId.Should().Be(legacyAction.CorpActId);
        (await ReadFingerprintAsync(legacyAction.CorpActId))
            .Should().Be(proposal.EconomicFingerprint);
        (await CountCorporateActionsAsync(securityId)).Should().Be(1);
        (await ReadCanonicalSourceActionIdAsync(proposal.ProposalId))
            .Should().Be(legacyAction.CorpActId);
    }

    [SecurityMasterDatabaseFact]
    public async Task AcceptSourceProposalAsync_AmbiguousLegacyNullFingerprints_FailsClosed()
    {
        var securityId = Guid.NewGuid();
        await SeedSecurityAsync(securityId);
        var eventStore = new PostgresSecurityMasterEventStore(
            _fixture.Options,
            NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var firstLegacyAction = Dividend(securityId, Guid.NewGuid());
        await eventStore.AppendCorporateActionAsync(firstLegacyAction);
        var secondLegacyAction = firstLegacyAction with { CorpActId = Guid.NewGuid() };
        await CreateLegacyNullFingerprintPairAsync(
            firstLegacyAction.CorpActId,
            secondLegacyAction.CorpActId);

        var proposal = Proposal(firstLegacyAction with { CorpActId = Guid.NewGuid() });
        var operations = new PostgresCorporateActionOperationsStore(_fixture.Options);
        await operations.RecordSourceProposalAsync(proposal);

        var act = () => operations.AcceptSourceProposalAsync(
            AcceptRequest(proposal),
            corporateActionId: Guid.NewGuid(),
            caseId: Guid.NewGuid(),
            transitionId: Guid.NewGuid(),
            restatement: null,
            requestFingerprint: new string('c', 64));

        var exception = await act.Should().ThrowAsync<CorporateActionSourceConflictException>();
        exception.Which.Code.Should().Be(CorporateActionProblemCodes.SourceConflict);
        exception.Which.Message.Should().Contain("legacy duplicates");
        (await CountNullFingerprintsAsync(securityId)).Should().Be(2);
        (await CountCanonicalSourceLinksAsync(proposal.ProposalId)).Should().Be(0);
        (await CountCasesAsync(proposal.ProposalId)).Should().Be(0);
        var unchangedProposal = await operations.GetSourceProposalAsync(proposal.ProposalId);
        unchangedProposal.Should().NotBeNull();
        unchangedProposal!.State.Should().Be(CorporateActionSourceProposalStates.Observed);
        unchangedProposal.Version.Should().Be(1);
        unchangedProposal.AcceptedCorporateActionId.Should().BeNull();
    }

    private async Task SeedSecurityAsync(Guid securityId)
    {
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        await store.UpsertProjectionAsync(new SecurityProjectionRecord(
            SecurityId: securityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: $"Corporate action test {securityId:N}",
            Currency: "USD",
            PrimaryIdentifierKind: SecurityIdentifierKind.Ticker.ToString(),
            PrimaryIdentifierValue: $"CA{securityId:N}",
            CommonTerms: JsonSerializer.SerializeToElement(new { currency = "USD" }),
            AssetSpecificTerms: SecurityTermsEnvelope.StampDeclaredFormat(JsonSerializer.SerializeToElement(new { schemaVersion = 1 })),
            Provenance: JsonSerializer.SerializeToElement(new { sourceSystem = "test" }),
            Version: 1,
            EffectiveFrom: effectiveFrom,
            EffectiveTo: null,
            Identifiers:
            [
                new SecurityIdentifierDto(
                    SecurityIdentifierKind.Ticker,
                    $"CA{securityId:N}",
                    true,
                    effectiveFrom),
            ],
            Aliases: []));
    }

    private static CorporateActionDto Dividend(Guid securityId, Guid corporateActionId) =>
        new(
            corporateActionId,
            securityId,
            CorporateActionEventTypes.Dividend,
            new DateOnly(2026, 8, 14),
            new DateOnly(2026, 8, 28),
            DividendPerShare: 0.24m,
            Currency: "USD",
            SplitRatio: null,
            NewSecurityId: null,
            DistributionRatio: null,
            AcquirerSecurityId: null,
            ExchangeRatio: null,
            SubscriptionPricePerShare: null,
            RightsPerShare: null,
            RecordDate: new DateOnly(2026, 8, 15),
            LifecycleState: CorporateActionLifecycleStates.Confirmed);

    private static CorporateActionSourceProposalDto Proposal(CorporateActionDto action)
    {
        var proposalId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        return new CorporateActionSourceProposalDto(
            proposalId,
            action.SecurityId,
            new CorporateActionProviderEventIdentityDto(
                "test-provider",
                $"event-{proposalId:N}",
                "v1",
                now,
                EvidenceHash: new string('a', 64),
                EvidenceReference: $"provider-event://corporate-actions/test/{proposalId:N}/v1",
                ReleaseStatus: CorporateActionProviderReleaseStatusDto.AcceptanceEligible),
            action,
            action.PayloadSchemaVersion,
            CorporateActionEconomicFingerprint.Compute(action),
            CorporateActionSourceProposalStates.Observed,
            Version: 1,
            SupersedesProposalId: null,
            AcceptedCorporateActionId: null,
            InitialCaseId: null,
            RecordedBy: "test-ingest",
            RecordedAtUtc: now,
            UpdatedAtUtc: now);
    }

    private static AcceptCorporateActionSourceProposalRequestDto AcceptRequest(
        CorporateActionSourceProposalDto proposal) =>
        new(
            proposal.ProposalId,
            ExpectedVersion: 1,
            IdempotencyKey: $"accept-{proposal.ProposalId:N}",
            Scope: new CorporateActionCaseScopeDto("tenant-test", "company-test"),
            Actor: "test-operator",
            MethodologyProfileId: "test-methodology-v1",
            Reason: "Accept matching corporate-action evidence.");

    private async Task MakeFingerprintLegacyNullAsync(Guid corporateActionId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        // Migration 074: corporate_actions is append-only; the maintenance switch is the one path that
        // may rewrite a fingerprint, which is how this test simulates a legacy row.
        await using (var enable = connection.CreateCommand())
        {
            enable.CommandText = "select set_config('meridian.corporate_action_normalization', 'on', false);";
            await enable.ExecuteScalarAsync();
        }

        await using var clearFingerprint = connection.CreateCommand();
        clearFingerprint.CommandText =
            $"""
            update {_fixture.Options.Schema}.corporate_actions
            set economic_fingerprint = null
            where corp_act_id = @corp_act_id;
            """;
        clearFingerprint.Parameters.AddWithValue("corp_act_id", corporateActionId);
        (await clearFingerprint.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task CreateLegacyNullFingerprintPairAsync(
        Guid firstCorporateActionId,
        Guid secondCorporateActionId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var enable = connection.CreateCommand())
        {
            enable.Transaction = transaction;
            enable.CommandText = "set local meridian.corporate_action_normalization = 'on';";
            await enable.ExecuteNonQueryAsync();
        }

        await using (var clearFingerprint = connection.CreateCommand())
        {
            clearFingerprint.Transaction = transaction;
            clearFingerprint.CommandText =
                $"""
                update {_fixture.Options.Schema}.corporate_actions
                set economic_fingerprint = null
                where corp_act_id = @corp_act_id;
                """;
            clearFingerprint.Parameters.AddWithValue("corp_act_id", firstCorporateActionId);
            (await clearFingerprint.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await using (var insertDuplicate = connection.CreateCommand())
        {
            insertDuplicate.Transaction = transaction;
            insertDuplicate.CommandText =
                $"""
                insert into {_fixture.Options.Schema}.corporate_actions (
                    corp_act_id, security_id, event_type, ex_date, pay_date, dividend_per_share,
                    currency, split_ratio, new_security_id, distribution_ratio, acquirer_security_id,
                    exchange_ratio, subscription_price_per_share, rights_per_share, record_date,
                    lifecycle_state, supersedes_corp_act_id, redemption_price_percent_of_par, payload,
                    payload_schema_version, economic_fingerprint)
                select @second_corp_act_id, security_id, event_type, ex_date, pay_date, dividend_per_share,
                       currency, split_ratio, new_security_id, distribution_ratio, acquirer_security_id,
                       exchange_ratio, subscription_price_per_share, rights_per_share, record_date,
                       lifecycle_state, supersedes_corp_act_id, redemption_price_percent_of_par, payload,
                       payload_schema_version, null
                from {_fixture.Options.Schema}.corporate_actions
                where corp_act_id = @first_corp_act_id;
                """;
            insertDuplicate.Parameters.AddWithValue("second_corp_act_id", secondCorporateActionId);
            insertDuplicate.Parameters.AddWithValue("first_corp_act_id", firstCorporateActionId);
            (await insertDuplicate.ExecuteNonQueryAsync()).Should().Be(1);
        }

        await transaction.CommitAsync();
    }

    private async Task<string?> ReadFingerprintAsync(Guid corporateActionId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select economic_fingerprint
            from {_fixture.Options.Schema}.corporate_actions
            where corp_act_id = @corp_act_id;
            """;
        command.Parameters.AddWithValue("corp_act_id", corporateActionId);
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<Guid?> ReadCanonicalSourceActionIdAsync(Guid proposalId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select corp_act_id
            from {_fixture.Options.Schema}.corporate_action_canonical_sources
            where proposal_id = @proposal_id;
            """;
        command.Parameters.AddWithValue("proposal_id", proposalId);
        return await command.ExecuteScalarAsync() as Guid?;
    }

    private async Task<long> CountCorporateActionsAsync(Guid securityId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select count(*)
            from {_fixture.Options.Schema}.corporate_actions
            where security_id = @security_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<long> CountNullFingerprintsAsync(Guid securityId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select count(*)
            from {_fixture.Options.Schema}.corporate_actions
            where security_id = @security_id
              and economic_fingerprint is null;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<long> CountCanonicalSourceLinksAsync(Guid proposalId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select count(*)
            from {_fixture.Options.Schema}.corporate_action_canonical_sources
            where proposal_id = @proposal_id;
            """;
        command.Parameters.AddWithValue("proposal_id", proposalId);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private async Task<long> CountCasesAsync(Guid proposalId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select count(*)
            from {_fixture.Options.Schema}.corporate_action_processing_cases
            where proposal_id = @proposal_id;
            """;
        command.Parameters.AddWithValue("proposal_id", proposalId);
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>
    /// A material correction appends an alias revision and updates the current row, while creation
    /// facts stay frozen and a recorded-as-of read before the correction still reports the original.
    /// </summary>
    [SecurityMasterDatabaseFact]
    public async Task UpsertAliasAsync_MaterialCorrection_AppendsRevisionAndPreservesRecordedAsOf()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var recordedAt = new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var effectiveFrom = recordedAt.AddDays(-1);

        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);

        var original = new SecurityAliasDto(
            aliasId,
            securityId,
            SecurityIdentifierKind.Ric.ToString(),
            "ACME.O",
            "refinitiv",
            SecurityAliasScope.Collector,
            "recorded in January",
            "january.operator",
            recordedAt,
            effectiveFrom,
            null,
            true);

        var inserted = await store.UpsertAliasAsync(original);
        inserted.Should().NotBeNull();
        inserted!.CreatedAt.Should().Be(recordedAt);

        var replayed = await store.UpsertAliasAsync(original with
        {
            CreatedBy = "retry.operator",
            CreatedAt = recordedAt.AddDays(1)
        });
        replayed.Should().NotBeNull();
        replayed!.CreatedBy.Should().Be("january.operator");
        replayed.CreatedAt.Should().Be(recordedAt);
        (await ReadAliasRevisionsAsync(aliasId)).Should().ContainSingle("an idempotent replay records no revision");

        // The correction supplies a new value AND a new creation stamp, as the service does.
        var corrected = original with
        {
            AliasValue = "ACME.OQ",
            Reason = "corrected later",
            CreatedBy = "correcting.operator",
            CreatedAt = new DateTimeOffset(2026, 6, 20, 0, 0, 0, TimeSpan.Zero)
        };

        var persisted = await store.UpsertAliasAsync(corrected);

        persisted.Should().NotBeNull();
        persisted!.AliasValue.Should().Be("ACME.OQ");
        persisted.Reason.Should().Be("corrected later");
        persisted.CreatedBy.Should().Be("january.operator", "creation facts are frozen across corrections");
        persisted.CreatedAt.Should().Be(recordedAt);

        (await ReadAliasColumnAsync(aliasId, "alias_value")).Should().Be("ACME.OQ");
        (await ReadAliasColumnAsync(aliasId, "reason")).Should().Be("corrected later");
        var storedCreatedAt = await ReadAliasColumnAsync(aliasId, "created_at");
        Convert.ToDateTime(storedCreatedAt, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(recordedAt.UtcDateTime, "the durable creation column must be unchanged");

        var revisions = await ReadAliasRevisionsAsync(aliasId);
        revisions.Select(static r => r.Revision).Should().Equal(1, 2);
        revisions[0].AliasValue.Should().Be("ACME.O");
        revisions[0].RecordedBy.Should().Be("january.operator");
        revisions[0].RecordedAt.Should().Be(recordedAt);
        revisions[1].AliasValue.Should().Be("ACME.OQ");
        revisions[1].RecordedBy.Should().Be("correcting.operator", "the revision records the correcting actor");
        revisions[1].RecordedAt.Should().BeAfter(revisions[0].RecordedAt);

        // An older recorded-as-of view keeps reporting the alias as it was recorded then.
        var beforeCorrection = await store.GetAliasesRecordedAsOfAsync(securityId, recordedAt.AddMonths(1));
        beforeCorrection.Should().ContainSingle();
        beforeCorrection[0].AliasValue.Should().Be("ACME.O");
        beforeCorrection[0].Reason.Should().Be("recorded in January");
        beforeCorrection[0].CreatedBy.Should().Be("january.operator");
        beforeCorrection[0].CreatedAt.Should().Be(recordedAt);

        var afterCorrection = await store.GetAliasesRecordedAsOfAsync(securityId, DateTimeOffset.UtcNow.AddMinutes(1));
        afterCorrection.Should().ContainSingle();
        afterCorrection[0].AliasValue.Should().Be("ACME.OQ");
        afterCorrection[0].CreatedAt.Should().Be(recordedAt);

        (await store.GetAliasesRecordedAsOfAsync(securityId, recordedAt.AddDays(-1)))
            .Should().BeEmpty("the alias was not recorded before its creation");

        // Replaying the corrected content is idempotent and appends nothing further.
        await store.UpsertAliasAsync(corrected with { CreatedBy = "retry.operator" });
        (await ReadAliasRevisionsAsync(aliasId)).Should().HaveCount(2);

        // Current-state reads report the corrected alias.
        var current = await store.GetProjectionAsync(securityId);
        current!.Aliases.Single(a => a.AliasId == aliasId).AliasValue.Should().Be("ACME.OQ");
    }

    [SecurityMasterDatabaseFact]
    public async Task GetRecordedByIdAsOfAsync_ReportsAliasAsRecordedBeforeCorrection()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var queryService = new SecurityMasterQueryService(
            eventStore, store, new SecurityMasterAggregateRebuilder(eventStore, snapshotStore));
        var securityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-30);

        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var original = new SecurityAliasDto(
            aliasId, securityId, SecurityIdentifierKind.Ric.ToString(), "MRDN.O", "refinitiv",
            SecurityAliasScope.Collector, "original", "first.operator", DateTimeOffset.UtcNow,
            effectiveFrom, null, true);
        await store.UpsertAliasAsync(original);
        var betweenRecordings = DateTimeOffset.UtcNow;

        await store.UpsertAliasAsync(original with
        {
            AliasValue = "MRDN.OQ",
            Reason = "corrected",
            CreatedBy = "second.operator",
            CreatedAt = DateTimeOffset.UtcNow
        });

        var historical = await queryService.GetRecordedByIdAsOfAsync(securityId, betweenRecordings);
        historical.Should().NotBeNull();
        historical!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("MRDN.O");

        var latest = await queryService.GetRecordedByIdAsOfAsync(securityId, DateTimeOffset.UtcNow.AddMinutes(1));
        latest!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("MRDN.OQ");
    }

    [SecurityMasterDatabaseFact]
    public async Task ProjectionReplacement_ReadBeforeAnAliasCorrection_DoesNotUndoIt()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var original = new SecurityAliasDto(
            Guid.NewGuid(), securityId, "Ticker", "STALE", null, SecurityAliasScope.Operations, "original",
            "creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(original);

        // A rebuild or amendment reads the projection, an operator corrects and adds aliases, then
        // the writer persists the projection it read.
        var readBeforeCorrection = (await store.GetProjectionAsync(securityId))!;
        await store.UpsertAliasAsync(original with { AliasValue = "FRESH", Reason = "corrected", CreatedBy = "operator" });
        var added = original with { AliasId = Guid.NewGuid(), AliasValue = "ADDED", CreatedBy = "operator" };
        await store.UpsertAliasAsync(added);
        await store.PersistProjectionBatchAsync("alias-race-test", 1, [readBeforeCorrection with { Version = 2 }]);

        var persisted = (await store.GetProjectionAsync(securityId))!;
        persisted.Version.Should().Be(2, "the projection's own terms still persist");
        persisted.Aliases.Select(static alias => alias.AliasValue).Should().BeEquivalentTo(["ADDED", "FRESH"]);
        (await ReadAliasRevisionsAsync(original.AliasId)).Should().HaveCount(2, "the stale snapshot records no revision");
        (await ReadAliasRevisionsAsync(added.AliasId)).Should().ContainSingle("the alias added after the read is not retired");

        // A projection read after the correction is current and still replaces aliases as given.
        var current = (await store.GetProjectionAsync(securityId))!;
        await store.UpsertProjectionAsync(current with { Aliases = current.Aliases.Where(static alias => alias.AliasValue == "FRESH").ToArray() });
        (await store.GetProjectionAsync(securityId))!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be("FRESH");
    }

    [SecurityMasterDatabaseFact]
    public async Task UpsertAliasAsync_ConcurrentCorrections_AppendContiguousOrderedRevisions()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var original = new SecurityAliasDto(
            aliasId, securityId, "Ticker", "CONC", null, SecurityAliasScope.Operations, "original",
            "creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(original);

        const int writers = 8;
        await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(() =>
            new PostgresSecurityMasterStore(_fixture.Options).UpsertAliasAsync(
                original with { Reason = $"correction {i}", CreatedBy = $"writer.{i}" }))));

        var revisions = await ReadAliasRevisionsAsync(aliasId);
        revisions.Select(static r => r.Revision).Should().Equal(Enumerable.Range(1, writers + 1));
        revisions.Select(static r => r.RecordedAt).Should().BeInAscendingOrder();
        revisions.Select(static r => r.RecordedAt).Should().OnlyHaveUniqueItems();
        revisions.Skip(1).Select(static r => r.Reason).Should().OnlyHaveUniqueItems();
        (await ReadAliasColumnAsync(aliasId, "reason")).Should().Be(
            revisions[^1].Reason, "the current row must equal the latest revision");
    }

    [SecurityMasterDatabaseFact]
    public async Task UpsertAliasAsync_RepointingAliasToAnotherSecurity_IsRejectedAndRecordsNothing()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var otherSecurityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        await CreateMinimalSecurityAsync(store, otherSecurityId, effectiveFrom);
        var original = new SecurityAliasDto(
            aliasId, securityId, "Ticker", "BOUND", null, SecurityAliasScope.Operations, null,
            "creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(original);

        var act = () => store.UpsertAliasAsync(original with { SecurityId = otherSecurityId });

        await act.Should().ThrowAsync<SecurityAliasHistoryConflictException>()
            .WithMessage("*conflicts with its recorded history*");
        (await ReadAliasColumnAsync(aliasId, "security_id")).Should().Be(securityId);
        (await ReadAliasRevisionsAsync(aliasId)).Should().ContainSingle();
    }

    [SecurityMasterDatabaseFact]
    public async Task UpsertProjectionAsync_AliasChangeAndRemoval_AreRecordedAsRevisions()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var alias = new SecurityAliasDto(
            aliasId, securityId, "Ticker", "PROJ", null, SecurityAliasScope.Operations, "original",
            "creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(alias);
        var projection = (await store.GetProjectionAsync(securityId))!;

        // Replaying the unchanged projection leaves the history untouched.
        await store.UpsertProjectionAsync(projection);
        (await ReadAliasRevisionsAsync(aliasId)).Should().ContainSingle();

        await store.UpsertProjectionAsync(projection with { Aliases = [alias with { Reason = "projection change" }] });
        var afterChange = DateTimeOffset.UtcNow;
        await store.UpsertProjectionAsync(projection with { Aliases = [] });

        var revisions = await ReadAliasRevisionsAsync(aliasId);
        revisions.Select(static r => (r.Revision, r.Reason, r.IsRetired)).Should().Equal(
            (1, "original", false),
            (2, "projection change", false),
            (3, "projection change", true));
        revisions[1].RecordedBy.Should().Be(PostgresSecurityMasterStore.ProjectionReplacementAliasActor);

        (await store.GetAliasesRecordedAsOfAsync(securityId, effectiveFrom.AddMinutes(1)))
            .Should().ContainSingle().Which.Reason.Should().Be("original");
        (await store.GetAliasesRecordedAsOfAsync(securityId, afterChange))
            .Should().ContainSingle().Which.Reason.Should().Be("projection change");
        (await store.GetAliasesRecordedAsOfAsync(securityId, DateTimeOffset.UtcNow.AddMinutes(1)))
            .Should().BeEmpty("a retired alias is absent from later recorded-as-of views");
    }

    [SecurityMasterDatabaseFact]
    public async Task RetiredAliasId_CannotContinueItsHistoryUnderAnotherSecurity()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var otherSecurityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        await CreateMinimalSecurityAsync(store, otherSecurityId, effectiveFrom);
        var alias = new SecurityAliasDto(
            aliasId, securityId, "Ticker", "RETIRED", null, SecurityAliasScope.Operations, null,
            "creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(alias);
        var projection = (await store.GetProjectionAsync(securityId))!;
        await store.UpsertProjectionAsync(projection with { Aliases = [] });
        (await ReadAliasRevisionsAsync(aliasId)).Last().IsRetired.Should().BeTrue();

        // The retired ID has no current row, but its history still belongs to the first security:
        // neither write path may append to it under the other security.
        var other = (await store.GetProjectionAsync(otherSecurityId))!;
        var viaProjection = () => store.UpsertProjectionAsync(other with { Aliases = [alias with { SecurityId = otherSecurityId }] });
        var viaUpsert = () => store.UpsertAliasAsync(alias with { SecurityId = otherSecurityId });

        await viaProjection.Should().ThrowAsync<SecurityAliasHistoryConflictException>();
        await viaUpsert.Should().ThrowAsync<SecurityAliasHistoryConflictException>();
        (await ReadAliasRevisionsAsync(aliasId)).Should().HaveCount(2, "the rejected writes record nothing");
        (await store.GetProjectionAsync(otherSecurityId))!.Aliases.Should().BeEmpty("the rejected replacement rolls back");
    }

    [SecurityMasterDatabaseFact]
    public async Task ReinstatingARetiredAlias_KeepsItsRecordedCreationFacts()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-2);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var alias = new SecurityAliasDto(
            Guid.NewGuid(), securityId, "Ticker", "BACK", null, SecurityAliasScope.Operations, null,
            "original-creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(alias);
        var projection = (await store.GetProjectionAsync(securityId))!;
        await store.UpsertProjectionAsync(projection with { Aliases = [] });

        var reinstated = await store.UpsertAliasAsync(alias with { CreatedBy = "reinstater", CreatedAt = DateTimeOffset.UtcNow });

        reinstated!.CreatedBy.Should().Be("original-creator");
        reinstated.CreatedAt.Should().BeCloseTo(effectiveFrom, TimeSpan.FromMilliseconds(1));
        (await store.GetProjectionAsync(securityId))!.Aliases.Should().ContainSingle()
            .Which.CreatedBy.Should().Be("original-creator");
        var revisions = await ReadAliasRevisionsAsync(alias.AliasId);
        revisions.Select(static r => (r.Revision, r.IsRetired)).Should().Equal((1, false), (2, true), (3, false));
        revisions[2].RecordedBy.Should().Be("reinstater");
    }

    [SecurityMasterDatabaseFact]
    public async Task ProjectionReplacement_KeepsRecordedAliasCreationFacts()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-2);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        var alias = new SecurityAliasDto(
            Guid.NewGuid(), securityId, "Ticker", "KEEP", null, SecurityAliasScope.Operations, null,
            "original-creator", effectiveFrom, effectiveFrom, null, true);
        await store.UpsertAliasAsync(alias);
        var projection = (await store.GetProjectionAsync(securityId))!;

        await store.UpsertProjectionAsync(projection with
        {
            Aliases = [alias with { CreatedBy = "rewriter", CreatedAt = DateTimeOffset.UtcNow }]
        });

        var current = (await store.GetProjectionAsync(securityId))!.Aliases.Should().ContainSingle().Subject;
        current.CreatedBy.Should().Be("original-creator");
        current.CreatedAt.Should().BeCloseTo(effectiveFrom, TimeSpan.FromMilliseconds(1));
        (await ReadAliasRevisionsAsync(alias.AliasId)).Should().ContainSingle("creation facts are not material alias content");
    }

    [SecurityMasterDatabaseFact]
    public async Task AliasRevisions_RejectUpdateDeleteAndTruncate()
    {
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var securityId = Guid.NewGuid();
        var aliasId = Guid.NewGuid();
        var effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1);
        await CreateMinimalSecurityAsync(store, securityId, effectiveFrom);
        await store.UpsertAliasAsync(new SecurityAliasDto(
            aliasId, securityId, "Ticker", "AUDITED", null, SecurityAliasScope.Operations, null,
            "creator", effectiveFrom, effectiveFrom, null, true));

        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
                 {
                     $"update {_fixture.Options.Schema}.security_alias_revisions set reason = 'x' where alias_id = @id",
                     $"delete from {_fixture.Options.Schema}.security_alias_revisions where alias_id = @id",
                     $"truncate {_fixture.Options.Schema}.security_alias_revisions"
                 })
        {
            await using var mutation = connection.CreateCommand();
            mutation.CommandText = sql;
            mutation.Parameters.AddWithValue("id", aliasId);
            await mutation.Invoking(c => c.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        }

        (await ReadAliasRevisionsAsync(aliasId)).Should().ContainSingle();
    }

    private sealed record AliasRevisionRow(
        int Revision,
        string AliasValue,
        string? Reason,
        bool IsRetired,
        string RecordedBy,
        DateTimeOffset RecordedAt);

    private async Task<IReadOnlyList<AliasRevisionRow>> ReadAliasRevisionsAsync(Guid aliasId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select revision, alias_value, reason, is_retired, recorded_by, recorded_at
            from {_fixture.Options.Schema}.security_alias_revisions
            where alias_id = @alias_id
            order by revision;
            """;
        command.Parameters.AddWithValue("alias_id", aliasId);
        var rows = new List<AliasRevisionRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new AliasRevisionRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetString(4),
                new DateTimeOffset(reader.GetDateTime(5), TimeSpan.Zero)));
        }

        return rows;
    }

    [SecurityMasterDatabaseFact]
    public async Task ShutdownDuringSnapshot_InsideCanonicalMutation_RollsBackProjectionAndEvents()
    {
        var id = Guid.NewGuid();
        var events = new PostgresSecurityMasterEventStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var snapshots = Substitute.For<ISecurityMasterSnapshotStore>();
        var cache = new SecurityMasterProjectionCache();
        using var service = new SecurityMasterService(
            events, snapshots, store, new SecurityMasterAggregateRebuilder(events, snapshots),
            _fixture.Options, NullLogger<SecurityMasterService>.Instance, projectionCache: cache);
        snapshots.SaveAsync(Arg.Any<SecuritySnapshotRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                service.Dispose();
                return Task.FromCanceled(call.Arg<CancellationToken>());
            });

        var create = () => PostgresSecurityMasterMutation.ExecuteCanonicalAsync(_fixture.Options, id,
            () => service.CreateAsync(MinimalSecurityRequest(id, DateTimeOffset.UtcNow)));

        await create.Should().ThrowAsync<OperationCanceledException>();
        await snapshots.Received(1).SaveAsync(Arg.Any<SecuritySnapshotRecord>(), Arg.Any<CancellationToken>());
        (await store.GetProjectionAsync(id)).Should().BeNull();
        (await events.LoadAsync(id)).Should().BeEmpty();
        cache.Get(id).Should().BeNull("an uncommitted projection cannot be published to the host");
    }

    [SecurityMasterDatabaseFact]
    public async Task OuterMutation_PublishesTheProjectionOnlyAfterCommit()
    {
        var id = Guid.NewGuid();
        var events = new PostgresSecurityMasterEventStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var snapshots = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var cache = new SecurityMasterProjectionCache();
        using var service = new SecurityMasterService(
            events, snapshots, store, new SecurityMasterAggregateRebuilder(events, snapshots),
            _fixture.Options, NullLogger<SecurityMasterService>.Instance, projectionCache: cache);

        await PostgresSecurityMasterMutation.ExecuteCanonicalAsync(_fixture.Options, id, async () =>
        {
            var created = await service.CreateAsync(MinimalSecurityRequest(id, DateTimeOffset.UtcNow));
            (await store.GetProjectionAsync(id)).Should().NotBeNull();
            cache.Get(id).Should().BeNull("only the transaction can see the new security");
            return created;
        });

        cache.Get(id)!.SecurityId.Should().Be(id);
    }

    private Task<SecurityDetailDto> CreateMinimalSecurityAsync(
        PostgresSecurityMasterStore store,
        Guid securityId,
        DateTimeOffset effectiveFrom)
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            new SecurityMasterAggregateRebuilder(eventStore, snapshotStore),
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance);

        return service.CreateAsync(MinimalSecurityRequest(securityId, effectiveFrom));
    }

    private static CreateSecurityRequest MinimalSecurityRequest(Guid securityId, DateTimeOffset effectiveFrom)
        => new(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = "Alias History Fixture",
                currency = "USD",
                countryOfRisk = "US",
                issuerName = "Acme Corp",
                exchange = "XNYS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, $"AH{securityId:N}"[..8], true, effectiveFrom, null, null)
            },
            effectiveFrom,
            "test",
            "codex",
            null,
            "alias history fixture");

    private async Task<object?> ReadAliasColumnAsync(Guid aliasId, string column)
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"select {column} from {_fixture.Options.Schema}.security_aliases where alias_id = @alias_id;";
        command.Parameters.AddWithValue("alias_id", aliasId);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>
    /// Two securities claiming one non-primary ticker over overlapping windows resolve by a total
    /// order: the claim that became valid most recently wins, and equal claims fall back to the
    /// security id, so the lookup never depends on physical row order.
    /// </summary>
    [SecurityMasterDatabaseFact]
    public async Task GetByIdentifierAsync_ResolvesCompetingClaimsDeterministically()
    {
        var eventStore = new PostgresSecurityMasterEventStore(_fixture.Options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var snapshotStore = new PostgresSecurityMasterSnapshotStore(_fixture.Options);
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var service = new SecurityMasterService(
            eventStore,
            snapshotStore,
            store,
            rebuilder,
            _fixture.Options,
            NullLogger<SecurityMasterService>.Instance);

        var sharedTicker = "RCY" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        var now = DateTimeOffset.UtcNow;
        var lowId = Guid.Parse("00000000-0000-0000-0000-00000000aaaa");
        var highId = Guid.Parse("00000000-0000-0000-0000-00000000bbbb");
        var tieBreakerLow = Guid.Parse("00000000-0000-0000-0000-00000000cccc");
        var tieBreakerHigh = Guid.Parse("00000000-0000-0000-0000-00000000dddd");
        var tieTicker = "TIE" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        // The older claim (valid from -10d) belongs to the HIGHER id; the newer claim (valid from -1d)
        // to the LOWER id, so neither "lowest id" nor "insertion order" alone explains the result.
        await CreateWithTickersAsync(service, highId, $"{sharedTicker}-OLD", (sharedTicker, now.AddDays(-10)));
        await CreateWithTickersAsync(service, lowId, $"{sharedTicker}-NEW", (sharedTicker, now.AddDays(-1)));
        await CreateWithTickersAsync(service, tieBreakerHigh, $"{tieTicker}-H", (tieTicker, now.AddDays(-5)));
        await CreateWithTickersAsync(service, tieBreakerLow, $"{tieTicker}-L", (tieTicker, now.AddDays(-5)));

        var current = await store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, sharedTicker, null, now, includeInactive: false);
        current.Should().NotBeNull();
        current!.SecurityId.Should().Be(lowId, "the claim that became valid most recently wins while both are valid");

        var beforeNewClaim = await store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, sharedTicker, null, now.AddDays(-3), includeInactive: false);
        beforeNewClaim.Should().NotBeNull();
        beforeNewClaim!.SecurityId.Should().Be(highId, "only the older claim was valid then");

        var tied = await store.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, tieTicker, null, now, includeInactive: false);
        tied.Should().NotBeNull();
        tied!.SecurityId.Should().Be(tieBreakerLow, "equal claims fall back to the lowest security id");

        // A ranked projection alone cannot establish ownership for a public lookup or trade.
        var query = new SecurityMasterQueryService(eventStore, store, rebuilder);
        var resolver = new SecurityResolver(store);
        var request = new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, sharedTicker, null, now, ActiveOnly: true);
        (await resolver.ResolveCanonicalAsync(request)).Status.Should().Be(SecurityResolutionStatus.Ambiguous);
        (await resolver.ResolveAsync(request)).Should().BeNull();
        (await query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, sharedTicker, null)).Should().BeNull();
        (await query.GetByIdentifierAsync(SecurityIdentifierKind.Ticker, tieTicker, null, asOfUtc: now)).Should().BeNull();
    }

    private static async Task CreateWithTickersAsync(
        SecurityMasterService service,
        Guid securityId,
        string primaryTicker,
        params (string Ticker, DateTimeOffset ValidFrom)[] sharedTickers)
    {
        var validFrom = DateTimeOffset.UtcNow.AddDays(-30);
        var identifiers = new List<SecurityIdentifierDto>
        {
            new(SecurityIdentifierKind.Ticker, primaryTicker, true, validFrom, null, null)
        };
        identifiers.AddRange(sharedTickers.Select(claim =>
            new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, claim.Ticker, false, claim.ValidFrom, null, null)));

        await service.CreateAsync(new CreateSecurityRequest(
            securityId,
            "Equity",
            JsonSerializer.SerializeToElement(new
            {
                displayName = primaryTicker,
                currency = "USD",
                countryOfRisk = "US",
                issuerName = primaryTicker,
                exchange = "XNAS",
                lotSize = 1,
                tickSize = 0.01m
            }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            identifiers,
            validFrom,
            "test",
            "codex",
            null,
            "create competing ticker claims"));
    }

    /// <summary>
    /// Pins the store's single-aggregate retirement-gate count (ADR-024 decision 5, remediation
    /// slice 9) to the C# declared-format verdict over every stored row. Since migration 068 a
    /// payload with no <c>termsFormat</c> or a non-string tag, active or inactive, is refused by
    /// <c>ck_securities_terms_format_declared</c>, so only stamped rows are stored and the count
    /// stays at zero, exactly as <c>SecurityTermsEnvelope.GetDeclaredFormat</c> says. The row-by-row
    /// parity of the count SQL on real untagged rows (absent, null and numeric tags, active and
    /// inactive) is pinned on a pre-068 schema by
    /// <c>SecurityMasterTermsFormatBackfillMigrationTests.UntaggedCount_OnAPre068Schema_MatchesTheDeclaredFormatVerdict_RowByRow</c>.
    /// </summary>
    [SecurityMasterDatabaseFact]
    public async Task CountUntaggedAssetSpecificTerms_MatchesTheDeclaredFormatVerdict_RowByRow()
    {
        // Since migration 068 the database refuses an untagged row, so the decision-5 count stays at
        // zero: the stamped row is stored, and the untagged active, untagged inactive and
        // non-string-tag rows are refused rather than counted (by the store since ADR-024 amendment
        // 2026-11-13 step 5, ahead of the constraint).
        var store = new PostgresSecurityMasterStore(_fixture.Options);
        (await store.CountUntaggedAssetSpecificTermsAsync()).Should().Be(0);

        var stamped = JsonDocument.Parse(SecurityTermsEnvelope.StampFlat(
            """{"maturity":"2031-03-31"}""", "Bond")).RootElement.Clone();
        await store.UpsertProjectionAsync(GateCountRow("Bond", stamped, SecurityStatusDto.Active));
        foreach (var (terms, status) in new[]
                 {
                     (JsonSerializer.SerializeToElement(new { maturity = "2030-01-01" }), SecurityStatusDto.Active),
                     (JsonSerializer.SerializeToElement(new { maturity = "2029-06-30" }), SecurityStatusDto.Inactive),
                     (JsonSerializer.SerializeToElement(new { termsFormat = 123, maturity = "2028-12-31" }), SecurityStatusDto.Active)
                 })
        {
            var upsert = () => store.UpsertProjectionAsync(GateCountRow("Bond", terms, status));
            (await upsert.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be stored*declare no termsFormat*"))
                .WithInnerException<SecurityTermsFormatUndeclaredException>();
        }

        var count = await store.CountUntaggedAssetSpecificTermsAsync();
        count.Should().Be(0, "only the stamped row was stored");

        var rows = await store.LoadAllAsync();
        count.Should().Be(
            rows.Count(static row => SecurityTermsEnvelope.GetDeclaredFormat(row.AssetSpecificTerms) is null),
            "the SQL aggregate and the C# declared-format verdict must agree over every stored row");
    }

    private static SecurityProjectionRecord GateCountRow(string assetClass, JsonElement terms, SecurityStatusDto status)
    {
        var securityId = Guid.NewGuid();
        return new SecurityProjectionRecord(
            SecurityId: securityId,
            AssetClass: assetClass,
            Status: status,
            DisplayName: $"Gate count {securityId:N}",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: $"GC{securityId.ToString("N")[..8].ToUpperInvariant()}",
            CommonTerms: JsonSerializer.SerializeToElement(new { currency = "USD" }),
            AssetSpecificTerms: terms,
            Provenance: JsonSerializer.SerializeToElement(new { }),
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow.AddDays(-1),
            EffectiveTo: null,
            Identifiers: Array.Empty<SecurityIdentifierDto>(),
            Aliases: Array.Empty<SecurityAliasDto>());
    }
}
